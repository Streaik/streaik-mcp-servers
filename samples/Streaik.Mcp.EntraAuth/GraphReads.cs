using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Streaik.Mcp.Servers;
using Streaik.Mcp.Servers.MicrosoftGraph;

namespace Streaik.Mcp.EntraAuth;

internal sealed class GraphReads(IHttpClientFactory clients, IMcpOnBehalfOf obo)
{
    internal const string Target = "graph.microsoft.com";
    internal const string Origin = "https://graph.microsoft.com";
    internal const string HttpClientName = "StreaikMcpGraph";
    internal const string RegistrationPath = "/beta/reports/authenticationMethods/userRegistrationDetails";

    internal static void Add(IServiceCollection services)
    {
        services.AddScoped<GraphReads>();
        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).RemoveAllLoggers() // Directory filters and user principal names are private user data.
          .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    // The caller must match its validated URI against the current resource-bound server's catalog.
    internal async Task<ResourceContents> ReadAsync(Uri uri, string input, string? mimeType, CancellationToken ct,
        bool allowReportDownload = false, bool scopeRegistrationToMe = false)
    {
        string token;
        try { token = await obo.GetAccessTokenAsync(Target, ct); }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException)
        { throw Failure("Microsoft Graph delegated access was not granted. Check the configured Graph scopes and consent."); }

        try
        {
            using var client = clients.CreateClient(HttpClientName);
            if (scopeRegistrationToMe)
                return await ReadMyRegistrationAsync(client, token, uri, input, mimeType, ct);
            var query = QueryHelpers.ParseQuery(uri.Query);
            var needsLicenseFilter = uri.AbsolutePath == "/beta/users" && query.TryGetValue("$filter", out var filter) &&
                filter.ToString() is "assignedLicenses/any()" or "assignedLicenses/any() eq false";
            if (needsLicenseFilter) uri = new Uri(QueryHelpers.AddQueryString(uri.AbsoluteUri, "$count", "true"));
            using var request = GraphGet(uri, token);
            if (needsLicenseFilter || uri.AbsolutePath is "/beta/groups" or "/beta/users" && query.ContainsKey("$search"))
                request.Headers.TryAddWithoutValidation("ConsistencyLevel", "eventual");
            using var response = await client.SendAsync(request, ct);
            if (allowReportDownload && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect)
                return await DownloadReportAsync(client, response.Headers.Location, input, ct);
            if (!response.IsSuccessStatusCode)
            {
                var message = await GraphErrors.DescribeReadFailureAsync(response, token, ct);
                throw new McpProtocolException(message, response.StatusCode == HttpStatusCode.NotFound
                    ? McpErrorCode.ResourceNotFound : McpErrorCode.InternalError);
            }
            if (mimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                var responseMimeType = response.Content.Headers.ContentType?.MediaType;
                if (responseMimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) mimeType = responseMimeType;
                return BlobResourceContents.FromBytes(await response.Content.ReadAsByteArrayAsync(ct), input, mimeType);
            }
            if (mimeType == "application/octet-stream")
                return BlobResourceContents.FromBytes(await response.Content.ReadAsByteArrayAsync(ct), input, mimeType);
            if (allowReportDownload && response.Content.Headers.ContentType?.MediaType == "text/csv") mimeType = "text/csv";
            return new TextResourceContents { Uri = input, MimeType = mimeType, Text = await response.Content.ReadAsStringAsync(ct) };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw Failure("Microsoft Graph did not respond before the resource read timed out."); }
        catch (HttpRequestException error) when (!ct.IsCancellationRequested)
        { throw Failure($"Microsoft Graph could not read this resource ({error.HttpRequestError})."); }
        catch (Exception error) when (error is FormatException or JsonException)
        { throw Failure("Microsoft Graph returned an invalid resource response."); }
    }

    // The catalog URI is stable; the upstream request must never return the first arbitrary tenant user.
    private static async Task<TextResourceContents> ReadMyRegistrationAsync(HttpClient client, string token, Uri catalogUri,
        string input, string? mimeType, CancellationToken ct)
    {
        using var me = GraphGet(new Uri(Origin + "/beta/me?$select=id"), token);
        using var identity = await client.SendAsync(me, ct);
        if (!identity.IsSuccessStatusCode) throw Failure(await GraphErrors.DescribeReadFailureAsync(identity, token, ct));
        var meData = await identity.Content.ReadFromJsonAsync<JsonObject>(ct);
        if (meData?["id"] is not JsonValue meId || !meId.TryGetValue<string>(out var id) || !Guid.TryParse(id, out var userId))
            throw Failure("Microsoft Graph did not return the signed-in user's ID.");

        using var request = GraphGet(new Uri($"{Origin}{RegistrationPath}/{userId:D}"), token);
        using var response = await client.SendAsync(request, ct);
        JsonObject? record = null;
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            if (!response.IsSuccessStatusCode) throw Failure(await GraphErrors.DescribeReadFailureAsync(response, token, ct));
            record = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
            if (record?["id"] is not JsonValue recordId || !recordId.TryGetValue<string>(out var candidate) ||
                !Guid.TryParse(candidate, out var found) || found != userId)
                throw Failure("Microsoft Graph did not return the signed-in user's registration record.");
            var selected = new JsonObject { ["userId"] = id };
            foreach (var field in QueryHelpers.ParseQuery(catalogUri.Query)["$select"].ToString().Split(','))
                if (record.TryGetPropertyValue(field, out var value)) selected[field] = value?.DeepClone();
            record = selected;
        }

        var result = new JsonObject { ["value"] = record is null ? new JsonArray() : new JsonArray(record) };
        return new() { Uri = input, MimeType = mimeType, Text = result.ToJsonString() };
    }

    private static HttpRequestMessage GraphGet(Uri uri, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<TextResourceContents> DownloadReportAsync(HttpClient client, Uri? location, string input, CancellationToken ct)
    {
        // The Reports API returns a short-lived, preauthenticated CSV link. Never forward the Graph bearer token.
        if (location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } ||
            location.IdnHost != "reports.office.com" || !location.AbsolutePath.StartsWith("/data/download/", StringComparison.Ordinal))
            throw Failure("Microsoft Graph returned an unsupported report download URL.");
        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw Failure($"The Microsoft report download failed (HTTP {(int)response.StatusCode}).");
        return new TextResourceContents
        {
            Uri = input,
            MimeType = response.Content.Headers.ContentType?.MediaType == "application/json" ? "application/json" : "text/csv",
            Text = await response.Content.ReadAsStringAsync(ct),
        };
    }

    private static McpProtocolException Failure(string message) => new(message, McpErrorCode.InternalError);
}

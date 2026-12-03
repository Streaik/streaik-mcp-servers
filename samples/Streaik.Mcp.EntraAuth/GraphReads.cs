using System.Net;
using System.Net.Http.Headers;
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
        bool allowReportDownload = false)
    {
        string token;
        try { token = await obo.GetAccessTokenAsync(Target, ct); }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException)
        { throw Failure("Microsoft Graph delegated access was not granted. Check the configured Graph scopes and consent."); }

        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (uri.AbsolutePath is "/beta/groups" or "/beta/users" && QueryHelpers.ParseQuery(uri.Query).ContainsKey("$search"))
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
            if (mimeType == "application/octet-stream")
                return BlobResourceContents.FromBytes(await response.Content.ReadAsByteArrayAsync(ct), input, mimeType);
            if (allowReportDownload && response.Content.Headers.ContentType?.MediaType == "text/csv") mimeType = "text/csv";
            return new TextResourceContents { Uri = input, MimeType = mimeType, Text = await response.Content.ReadAsStringAsync(ct) };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw Failure("Microsoft Graph did not respond before the resource read timed out."); }
        catch (HttpRequestException error) when (!ct.IsCancellationRequested)
        { throw Failure($"Microsoft Graph could not read this resource ({error.HttpRequestError})."); }
        catch (FormatException)
        { throw Failure("Microsoft Graph returned an invalid resource response."); }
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

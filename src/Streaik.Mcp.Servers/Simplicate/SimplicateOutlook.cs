using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace Streaik.Mcp.Servers.Simplicate;

internal sealed class SimplicateOutlook(HttpClient client, string token)
{
    internal const string HttpClientName = "simplicate-outlook-graph";
    internal const string Host = "graph.microsoft.com";
    private const string Origin = "https://" + Host;
    internal const string Folders = "/v1.0/me/contactFolders";

    internal async Task<List<JsonObject>> ListAsync(string path, string select, CancellationToken ct)
    {
        var next = new Uri($"{Origin}{path}?$select={select}&$top=100");
        var seen = new HashSet<Uri>();
        var items = new List<JsonObject>();
        while (seen.Count < 200)
        {
            if (next.Scheme != "https" || next.IdnHost != Host || !next.IsDefaultPort ||
                next.UserInfo.Length != 0 || next.Fragment.Length != 0 || next.AbsolutePath != path || !seen.Add(next))
                throw new McpException("Microsoft Graph returned an invalid Outlook pagination link.");
            var page = await SendAsync(HttpMethod.Get, next, null, ct);
            if (page?["value"] is not JsonArray values || values.Any(value => value is not JsonObject))
                throw new McpException("Microsoft Graph did not return an Outlook list.");
            items.AddRange(values.OfType<JsonObject>());
            if (page["@odata.nextLink"] is null) return items;
            if (!Uri.TryCreate(Text(page, "@odata.nextLink"), UriKind.Absolute, out next))
                throw new McpException("Microsoft Graph returned an invalid Outlook pagination link.");
        }
        throw new McpException("The Outlook list exceeded the sync pagination limit. No contacts were changed.");
    }

    internal Task<JsonObject?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct) =>
        SendAsync(method, new Uri(Origin + path), body, ct);

    internal static string Segment(string? id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") && !id.Any(char.IsControl)
        ? Uri.EscapeDataString(id) : throw new McpException("Microsoft Graph returned an invalid Outlook ID.");

    internal static string? Text(JsonObject? row, string field) => row?[field] is JsonValue value && value.TryGetValue<string>(out var text)
        && !string.IsNullOrWhiteSpace(text) ? text : null;

    private async Task<JsonObject?> SendAsync(HttpMethod method, Uri uri, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new McpException($"Microsoft Graph returned HTTP {(int)response.StatusCode}.");
            // Contact writes only need HTTP success; folder creation needs the returned id.
            return method == HttpMethod.Get || (method == HttpMethod.Post && uri.AbsolutePath == Folders)
                ? await response.Content.ReadFromJsonAsync<JsonObject>(ct) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new McpException("Microsoft Graph timed out."); }
        catch (HttpRequestException) { throw new McpException("Microsoft Graph could not be reached."); }
        catch (JsonException) { throw new McpException("Microsoft Graph returned an invalid Outlook response."); }
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Streaik.Decoders;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

// Resolves web links through delegated Graph; it never sends requests or credentials to the input host.
internal sealed class GraphWorkspaceContent(GraphToolSession session, DelegatedFiles files)
{
    private const string Graph = MicrosoftGraphTools.Origin;
    private const int Limit = ResourceContentDecoding.MaxBlobBytes;

    internal async Task<ReadResourceResult> ReadAsync(string input, bool sharePoint, CancellationToken ct)
    {
        if (input.Length > 8192 || input.Contains('\\') || input.Any(char.IsControl) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 })
            throw NotFound();
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var host = uri.IdnHost;

        if (host == MicrosoftGraphTools.Target && parts.Length >= 2 && parts[0] is "beta" or "v1.0")
        {
            // The legacy content-types template takes a library name, while Graph's list endpoint takes an ID.
            if (sharePoint && parts is ["v1.0", "sites", var tenant, "sites", var site, "lists", var library, "contentTypes"] &&
                tenant.EndsWith(".sharepoint.com:", StringComparison.OrdinalIgnoreCase) && site.EndsWith(':') && uri.Query.Length == 0)
            {
                var siteId = await ResolveSiteAsync(tenant[..^1], "sites", site[..^1], ct);
                var listId = Guid.TryParse(library, out _) ? library : Required(Value((await GetJsonAsync($"/v1.0/sites/{Segment(siteId)}/lists?$filter=" +
                    Uri.EscapeDataString($"displayName eq '{library.Replace("'", "''")}'"), ct)).GetProperty("value").EnumerateArray().FirstOrDefault(), "id"));
                return await ReadGraphAsync($"/v1.0/sites/{Segment(siteId)}/lists/{Segment(listId)}/contentTypes", input, ct);
            }

            if (!(parts[1] is "drives" or "sites" or "shares" || parts[1] == "me" && parts.Length > 2 &&
                  (parts[2] is "drive" or "drives" || sharePoint && parts[2] is "followedSites" or "messages" or "chats" or "people" or "events" ||
                   sharePoint && parts[2] == "mailFolders") || sharePoint && parts[1] is "teams" or "chats")) throw NotFound();
            return await ReadGraphAsync(uri.PathAndQuery, input, ct);
        }

        if (host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
        {
            if (parts is ["sites", var site, "Shared Documents"] && uri.Query.Length == 0)
            {
                var siteId = await ResolveSiteAsync(host, "sites", site, ct);
                return await ReadFolderAsync($"/v1.0/sites/{Segment(siteId)}/drive/root/children", input, ct);
            }
            if (parts is [var family, var pageSite, "SitePages", var pageName] && family is "sites" or "teams" &&
                pageName.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase))
                return await ReadPageAsync(host, family, pageSite, pageName, input, ct);
            if (uri.AbsolutePath.EndsWith("/_layouts/15/news.aspx", StringComparison.OrdinalIgnoreCase) &&
                QueryHelpers.ParseQuery(uri.Query).TryGetValue("serverRelativeUrl", out var relative) && relative.Count == 1 &&
                relative.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries) is [var newsFamily, var newsSite, "SitePages", var newsPage] &&
                newsFamily is "sites" or "teams")
                return await ReadPageAsync(host, newsFamily, newsSite, newsPage, input, ct);
            return await ReadSharedItemAsync(uri, input, ct);
        }

        if (host is "1drv.ms" or "onedrive.live.com") return await ReadSharedItemAsync(uri, input, ct);
        if (sharePoint && host == "teams.microsoft.com" && parts is ["l", "message", var thread, var message])
        {
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (Guid.TryParse(query["groupId"].ToString(), out var team))
            {
                var path = $"/v1.0/teams/{team:D}/channels/{Segment(thread)}/messages/";
                var parent = query["parentMessageId"].ToString();
                return await ReadGraphAsync(path + (parent.Length == 0 || message == parent ? Segment(message) : $"{Segment(parent)}/replies/{Segment(message)}"), input, ct);
            }
            return await ReadGraphAsync($"/v1.0/chats/{Segment(thread)}/messages/{Segment(message)}", input, ct);
        }
        if (sharePoint && host is "outlook.office.com" or "outlook.office365.com")
        {
            var id = parts.Length >= 3 && parts[^2] is "id" or "read" ? parts[^1] : QueryHelpers.ParseQuery(uri.Query)["ItemID"].ToString();
            if (id.Length != 0) return await ReadGraphAsync($"/v1.0/me/messages/{Segment(id)}", input, ct);
        }
        throw NotFound();
    }

    private async Task<ReadResourceResult> ReadSharedItemAsync(Uri uri, string input, CancellationToken ct)
    {
        var key = "u!" + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(uri.AbsoluteUri));
        var item = await GetJsonAsync($"/v1.0/shares/{key}/driveItem", ct);
        var itemId = Required(Value(item, "id"));
        var drive = Required(Value(Property(item, "parentReference"), "driveId"));
        if (Property(item, "folder").ValueKind == JsonValueKind.Object)
            return await ReadFolderAsync($"/v1.0/drives/{Segment(drive)}/items/{Segment(itemId)}/children", input, ct);
        if (Property(item, "file").ValueKind != JsonValueKind.Object) throw NotFound();
        var mime = DriveMediaType(item);
        return Blob(input, mime, await files.DownloadDriveFileAsync(drive, itemId, await session.GetTokenAsync(ct), ct, Limit));
    }

    private async Task<ReadResourceResult> ReadFolderAsync(string path, string input, CancellationToken ct)
    {
        var result = await GetJsonAsync(path, ct);
        var items = result.GetProperty("value").EnumerateArray().Where(item => Value(item, "webUrl") is not null).Select(item => new
        {
            name = Value(item, "name"), uri = Value(item, "webUrl"), size = Property(item, "size").TryGetInt64Safe(),
            description = Value(item, "description"), mimeType = Value(Property(item, "file"), "mimeType") ??
                (Property(item, "folder").ValueKind == JsonValueKind.Object ? "application/json" : null),
            annotations = new { lastModified = Value(item, "lastModifiedDateTime") },
        }).ToArray();
        return new() { Contents = [new TextResourceContents { Uri = input, MimeType = "application/json", Text = JsonSerializer.Serialize(items, GraphToolSupport.OutputJson) }] };
    }

    private async Task<ReadResourceResult> ReadPageAsync(string host, string family, string site, string name, string input, CancellationToken ct)
    {
        var siteId = Segment(await ResolveSiteAsync(host, family, site, ct));
        var pages = await GetJsonAsync($"/v1.0/sites/{siteId}/pages/microsoft.graph.sitePage?$select=id,name&$filter=" +
            Uri.EscapeDataString($"name eq '{name.Replace("'", "''")}'"), ct);
        var id = Required(Value(pages.GetProperty("value").EnumerateArray().FirstOrDefault(page =>
            string.Equals(Value(page, "name"), name, StringComparison.OrdinalIgnoreCase)), "id"));
        var page = await GetJsonAsync($"/v1.0/sites/{siteId}/pages/{Segment(id)}/microsoft.graph.sitePage?$expand=canvasLayout", ct);
        var html = string.Join('\n', InnerHtml(Property(page, "canvasLayout")));
        return Blob(input, "text/html", Encoding.UTF8.GetBytes(html));
    }

    private static IEnumerable<string> InnerHtml(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("innerHtml") && property.Value.ValueKind == JsonValueKind.String) yield return property.Value.GetString()!;
                else foreach (var text in InnerHtml(property.Value)) yield return text;
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                foreach (var text in InnerHtml(item)) yield return text;
    }

    private async Task<string> ResolveSiteAsync(string host, string family, string site, CancellationToken ct)
    {
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase)) throw NotFound();
        return Required(Value(await GetJsonAsync($"/v1.0/sites/{host}:/{family}/{Segment(site)}?$select=id", ct), "id"));
    }

    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        var (_, bytes) = await GetAsync(path, ct);
        using var json = JsonDocument.Parse(bytes);
        return json.RootElement.Clone();
    }

    private async Task<ReadResourceResult> ReadGraphAsync(string path, string input, CancellationToken ct)
    {
        var (mime, bytes) = await GetAsync(path, ct);
        return Blob(input, mime, bytes);
    }

    private async Task<(string Mime, byte[] Bytes)> GetAsync(string path, CancellationToken ct)
    {
        // Graph /content can return a temporary URL; use the constrained download client instead.
        var uri = new Uri(Graph + path);
        var parts = uri.AbsolutePath.Split('/');
        if (parts is ["", "beta" or "v1.0", "me", "drive", "items", var myItem, "content"] && uri.Query.Length == 0)
        {
            var itemId = Uri.UnescapeDataString(myItem);
            if (!DelegatedFiles.IsDriveId(itemId)) throw NotFound();

            var details = await GetJsonAsync($"/{parts[1]}/me/drive/items/{Uri.EscapeDataString(itemId)}", ct);
            if (Property(details, "file").ValueKind != JsonValueKind.Object) throw NotFound();
            var driveId = Required(Value(Property(details, "parentReference"), "driveId"));
            return (DriveMediaType(details),
                await files.DownloadDriveFileAsync(driveId, itemId, await session.GetTokenAsync(ct), ct, Limit));
        }
        if (parts is ["", _, "drives", var drive, "items", var item, "content"] && uri.Query.Length == 0)
        {
            var details = await GetJsonAsync(uri.AbsolutePath[..^"/content".Length], ct);
            var mime = DriveMediaType(details);
            return (mime,
                await files.DownloadDriveFileAsync(Uri.UnescapeDataString(drive), Uri.UnescapeDataString(item), await session.GetTokenAsync(ct), ct, Limit));
        }
        using var response = await (await session.GetHttpAsync(ct)).GetAsync(uri, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) throw NotFound();
        if (!response.IsSuccessStatusCode) throw new GraphToolException(GraphToolSupport.GraphFailure((int)response.StatusCode));
        var type = PublicWebResources.DocumentMediaType(response.Content.Headers, uri) ?? response.Content.Headers.ContentType?.ToString() ?? "application/json";
        return (type, await ImageInputs.ReadBoundedAsync(response.Content, Limit, ct));
    }

    private static string DriveMediaType(JsonElement item)
    {
        var name = Value(item, "name");
        var mime = Value(Property(item, "file"), "mimeType");
        return name?.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) == true ? "text/csv"
            : DocumentMediaTypes.InferFromFileName(mime, name) ?? mime ?? "application/octet-stream";
    }

    private static ReadResourceResult Blob(string input, string mime, byte[] bytes) => new()
    {
        Contents = [new BlobResourceContents { Uri = input, MimeType = mime, Blob = Encoding.ASCII.GetBytes(Convert.ToBase64String(bytes)) }],
    };

    internal static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    internal static string? Value(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static string Required(string? value) => string.IsNullOrWhiteSpace(value) ? throw NotFound() : value;
    private static string Segment(string value) => Uri.EscapeDataString(GraphToolSupport.ValidateId(value));
    private static McpProtocolException NotFound() => new("Microsoft Graph could not resolve this resource.", McpErrorCode.ResourceNotFound);
}

internal static class GraphJsonNumbers
{
    internal static long? TryGetInt64Safe(this JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

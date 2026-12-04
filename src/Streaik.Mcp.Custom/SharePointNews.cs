using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Custom;

internal sealed record SharePointNews(string Host, string SitePath, Guid? ListId)
{
    private const string Suffix = "/_layouts/15/news.aspx";
    private const string Graph = MicrosoftResourceTarget.Graph + "/v1.0";
    private const string CursorPrefix = "news:";
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private static readonly HashSet<string> SiteLocalQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "instanceId", "webPartId", "serverRelativeUrl", "newsSource",
    };

    internal Uri SiteUri => new(SitePath.Length == 0 ? $"{Graph}/sites/{Host}?$select=id" : $"{Graph}/sites/{Host}:{SitePath}?$select=id");

    // Called only after the SharePoint tenant has been validated by the resolver.
    internal static SharePointNews? TryResolve(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (!path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var site = NormalizeSite(path[..^Suffix.Length]);
        var query = QueryHelpers.ParseQuery(uri.Query);
        var id = Single("pagesListId");
        Guid? list = id is null ? null : Guid.TryParse(id, out var guid) && guid != Guid.Empty ? guid : throw BadLink();
        if (Single("serverRelativeUrl") is { } relative)
        {
            // Older SharePoint links encode the server-relative URL twice.
            if (relative.StartsWith("%2f", StringComparison.OrdinalIgnoreCase)) relative = Uri.UnescapeDataString(relative);
            var parts = relative.Split('/');
            var pages = 1 + site.Count(character => character == '/');
            if (parts.Length <= pages || parts[0].Length != 0 || !parts[pages].Equals("SitePages", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(site, NormalizeSite(string.Join('/', parts.Take(pages))), StringComparison.OrdinalIgnoreCase)) throw BadLink();
        }
        // Without an explicit list, do not silently substitute the current site for a selected/hub source.
        if (list is null && (query.Keys.Any(key => !SiteLocalQueryKeys.Contains(key)) || Single("newsSource") is { } source &&
                !source.Equals("site", StringComparison.OrdinalIgnoreCase) && !source.Equals("thisSite", StringComparison.OrdinalIgnoreCase))) throw BadLink();
        return new(uri.IdnHost, site, list);

        string? Single(string key) => !query.TryGetValue(key, out var values) ? null :
            values.Count == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0] : throw BadLink();
    }

    internal async Task<ReadResourceResult> ReadAsync(string input, ResourceReadPage page, Func<Uri, CancellationToken, Task<JsonElement>> get, CancellationToken ct)
    {
        var siteId = Value(await get(SiteUri, ct), "id");
        if (string.IsNullOrWhiteSpace(siteId) || siteId.Length > 512 || siteId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ',')))
            throw Missing("Microsoft Graph could not resolve the SharePoint News site.");
        var lists = $"{Graph}/sites/{Uri.EscapeDataString(siteId)}/lists";
        var list = ListId ?? await FindListAsync(lists, get, ct);
        var itemsUrl = $"{lists}/{list:D}/items";
        var binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input + "\n" + itemsUrl)));
        var (limit, skip) = ReadCursor(page, binding);
        var initial = $"{itemsUrl}?$select=webUrl,lastModifiedDateTime&$expand=fields($select=Title,Description)&$orderby=lastModifiedDateTime%20desc&$top={limit}";
        var data = await get(WithSkip(initial, skip), ct);
        var items = Items(data).Select(item => new
        {
            title = Value(Property(item, "fields"), "Title"),
            description = Value(Property(item, "fields"), "Description"),
            webUrl = Value(item, "webUrl"),
            lastModifiedDateTime = Value(item, "lastModifiedDateTime"),
        }).ToArray();
        var text = new TextResourceContents { Uri = input, MimeType = "application/json", Text = JsonSerializer.Serialize(items) };
        if (NextSkip(data, itemsUrl) is { } next)
        {
            var cursor = CursorPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new Continuation(binding, limit, next)));
            if (cursor.Length > ResourceReadPage.MaxCursorLength) throw InvalidContinuation();
            text.Meta = new() { ["nextCursor"] = cursor };
        }
        return new() { Contents = [text] };
    }

    private async Task<Guid> FindListAsync(string lists, Func<Uri, CancellationToken, Task<JsonElement>> get, CancellationToken ct)
    {
        var initial = lists + "?$select=id,webUrl,list,system&$top=200";
        string? skip = null;
        var candidates = new HashSet<Guid>();
        for (var i = 0; i < 10; i++)
        {
            var data = await get(WithSkip(initial, skip), ct);
            foreach (var list in Items(data))
                if (Guid.TryParse(Value(list, "id"), out var id) && id != Guid.Empty &&
                    Uri.TryCreate(Value(list, "webUrl"), UriKind.Absolute, out var web) && web.Scheme == "https" && web.IsDefaultPort &&
                    web.IdnHost == Host && web.AbsolutePath.TrimEnd('/').Equals(SitePath + "/SitePages", StringComparison.OrdinalIgnoreCase) &&
                    Value(Property(list, "list"), "template") is null or "webPageLibrary") candidates.Add(id);
            if (candidates.Count > 1) break;
            if (NextSkip(data, lists) is not { } next)
                return candidates.Count == 1 ? candidates.Single() : throw Missing("No unique Site Pages list was found. Use a SharePoint News link with an explicit pagesListId.");
            if (skip == next) break;
            skip = next;
        }
        throw Missing("No unique Site Pages list could be determined. Use a SharePoint News link with an explicit pagesListId.");
    }

    private static string NormalizeSite(string path)
    {
        if (path.Length == 0) return "";
        var parts = path.Split('/');
        if (parts.Length < 3 || parts[0] != "" || !(parts[1].Equals("sites", StringComparison.OrdinalIgnoreCase) ||
            parts[1].Equals("teams", StringComparison.OrdinalIgnoreCase))) throw BadLink();
        return "/" + string.Join('/', parts.Skip(1).Select(part =>
        {
            var decoded = Uri.UnescapeDataString(part);
            if (string.IsNullOrWhiteSpace(decoded) || decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '?', '#', ':', '%']) >= 0 ||
                decoded.Any(char.IsControl)) throw BadLink();
            return Uri.EscapeDataString(decoded);
        }));
    }

    private static (int Limit, string? Skip) ReadCursor(ResourceReadPage page, string binding)
    {
        if (page.Cursor is null) return (Math.Min(page.Limit ?? DefaultPageSize, MaxPageSize), null);
        if (page.Cursor.StartsWith(CursorPrefix, StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<Continuation>(WebEncoders.Base64UrlDecode(page.Cursor[CursorPrefix.Length..])) is
                    { Limit: > 0 and <= MaxPageSize, Skip: { Length: > 0 and <= 2500 } skip } cursor && cursor.Binding == binding && !skip.Any(char.IsControl))
                    return (cursor.Limit, skip);
            }
            catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { }
        }
        throw new McpProtocolException("Use a continuation cursor returned by this SharePoint News resource.", McpErrorCode.InvalidParams);
    }

    private static Uri WithSkip(string initial, string? skip) => new(skip is null ? initial : initial + "&$skiptoken=" + Uri.EscapeDataString(skip));

    private static string? NextSkip(JsonElement data, string endpoint)
    {
        if (Value(data, "@odata.nextLink") is not { } link) return null;
        // Never follow a supplied URL with the delegated bearer. Rebuild only this operation with the skip token.
        if (!Uri.TryCreate(link, UriKind.Absolute, out var next) || next.Scheme != "https" || !next.IsDefaultPort ||
            next.IdnHost != MicrosoftResourceTarget.GraphHost || next.UserInfo.Length != 0 || next.Fragment.Length != 0 ||
            !Uri.UnescapeDataString(next.AbsolutePath).Equals(Uri.UnescapeDataString(new Uri(endpoint).AbsolutePath), StringComparison.OrdinalIgnoreCase) ||
            !QueryHelpers.ParseQuery(next.Query).TryGetValue("$skiptoken", out var skip) || skip.Count != 1 ||
            skip[0] is not { Length: > 0 and <= 2500 } token || token.Any(char.IsControl)) throw InvalidContinuation();
        return token;
    }

    private static JsonElement.ArrayEnumerator Items(JsonElement data) => Property(data, "value") is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray() : throw CustomWebResources.Failure("Microsoft Graph did not return a SharePoint list.");
    private static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string? Value(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static McpProtocolException BadLink() => new("The SharePoint News link is ambiguous or invalid. Use a site-local News link or include its pagesListId.", McpErrorCode.InvalidParams);
    private static McpProtocolException Missing(string message) => new(message, McpErrorCode.ResourceNotFound);
    private static McpProtocolException InvalidContinuation() => CustomWebResources.Failure("Microsoft Graph returned an unsupported SharePoint continuation.");
    private sealed record Continuation(string Binding, int Limit, string Skip);
}

using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Servers;

internal static class AdvertisedPublicResources
{
    internal static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> CreateReader(McpCatalog.Entry entry)
    {
        var resources = entry.Capabilities.GetProperty("resources").EnumerateArray()
            .Select(resource => resource.GetProperty("uri").GetString()!).ToHashSet(StringComparer.Ordinal);
        var templates = entry.Capabilities.GetProperty("resourceTemplates").EnumerateArray()
            .Select(template => MatchSimpleTemplate(template.GetProperty("uriTemplate").GetString()!)).ToArray();

        return PublicWebResources.CreateScopedReader(uri =>
        {
            var url = uri.AbsoluteUri;
            if ((!resources.Contains(url) && !templates.Any(template => template.IsMatch(url))) ||
                uri.Segments.Any(HasUnsafePathSegment))
                return null;
            return ResolveUpstream(entry.Id, uri);
        });
    }

    private static Regex MatchSimpleTemplate(string template)
    {
        // These templates use only simple expansions within a single path segment or query value.
        var literals = Regex.Split(template, @"\{[A-Za-z]+\}").Select(Regex.Escape);
        return new Regex(@"\A" + string.Join(@"[^/?#&=]+", literals) + @"\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    }

    private static bool HasUnsafePathSegment(string segment)
    {
        var decoded = Uri.UnescapeDataString(segment.TrimEnd('/'));
        return decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '%']) >= 0 || decoded.Any(char.IsControl);
    }

    private static Uri ResolveUpstream(string serverId, Uri uri) => (serverId, uri.AbsoluteUri) switch
    {
        // Keep legacy resource URIs on the wire; these two official sources have moved.
        ("modelcontext-documentation", "https://spec.modelcontextprotocol.io/sitemap.xml") =>
            new("https://modelcontextprotocol.io/sitemap.xml"),
        ("modelcontext-documentation", "https://raw.githubusercontent.com/modelcontextprotocol/typescript-sdk/refs/heads/main/src/types.ts") =>
            new("https://raw.githubusercontent.com/modelcontextprotocol/typescript-sdk/refs/heads/v1.x/src/types.ts"),
        // Some legacy templates spell the first query delimiter as '&'. Keep the template intact for clients.
        ("nederlandwereldwijd", var url) when uri.Query.Length == 0 && url.EndsWith("&output=json", StringComparison.Ordinal) =>
            new(url[..^"&output=json".Length] + "?output=json"),
        _ => uri,
    };
}

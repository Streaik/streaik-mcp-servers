using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Streaik.Mcp.EntraAuth;

/// <summary>Matches only the literal paths and query keys in a server's bundled catalog.</summary>
internal sealed partial class GraphResource
{
    private readonly string[] _segments;
    private readonly Dictionary<string, StringValues> _query;
    internal string? MimeType { get; }

    internal GraphResource(string template, string? mimeType)
    {
        // Split before URI escaping so the catalog's simple {variables} remain intact.
        if (!HasGraphPrefix(template))
            throw new InvalidOperationException("An imported Graph resource must target Microsoft Graph.");
        var parts = template[GraphReads.Origin.Length..].Split('?', 2);
        _segments = parts[0].Split('/');
        _query = parts.Length == 2 ? QueryHelpers.ParseQuery(parts[1]) : new();
        MimeType = mimeType;
    }

    internal static bool TryGraphUri(string input, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        return input.Length <= 8192 && HasGraphPrefix(input) &&
            !input.Contains('\\') && !input.Any(char.IsControl) && Uri.TryCreate(input, UriKind.Absolute, out uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.Host == "graph.microsoft.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
    }

    internal static bool HasGraphPrefix(string input) => input.StartsWith(GraphReads.Origin + "/beta/", StringComparison.Ordinal) ||
        input.StartsWith(GraphReads.Origin + "/v1.0/", StringComparison.Ordinal);

    internal bool Matches(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/');
        var folder = Array.IndexOf(_segments, "{folderPath}:");
        if (folder >= 0 && segments.Length > _segments.Length)
        {
            var end = folder + segments.Length - _segments.Length + 1;
            segments = [.. segments[..folder], string.Join('/', segments[folder..end]), .. segments[end..]];
        }
        if (segments.Length != _segments.Length) return false;
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = Uri.UnescapeDataString(segments[i]);
            if (!MatchValue(Uri.UnescapeDataString(_segments[i]), segment, path: true)) return false;
        }

        var query = QueryHelpers.ParseQuery(uri.Query);
        return query.Count == _query.Count && _query.All(pair => pair.Value.Count == 1 &&
            query.TryGetValue(pair.Key, out var value) && value.Count == 1 && MatchValue(pair.Value[0]!, value[0]!));
    }

    private static bool MatchValue(string expected, string actual, bool path = false)
    {
        var slots = Variable().Matches(expected);
        if (slots.Count == 0) return expected == actual;
        var pattern = new System.Text.StringBuilder("\\A");
        var end = 0;
        foreach (Match slot in slots)
        {
            pattern.Append(Regex.Escape(expected[end..slot.Index])).Append("([^{}\\x00-\\x1F\\x7F]+?)");
            end = slot.Index + slot.Length;
        }
        pattern.Append(Regex.Escape(expected[end..])).Append("\\z");
        var match = Regex.Match(actual, pattern.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (!match.Success) return false;
        for (var i = 0; i < slots.Count; i++)
        {
            var value = match.Groups[i + 1].Value;
            var name = slots[i].Value;
            if (value.Length > 2048) return false;
            if (path && (value.IndexOfAny(['\\', '?', '#', '%']) >= 0 ||
                (name == "{folderPath}" ? value.Split('/').Any(part => part is "" or "." or "..") : value.Contains('/') || value is "." or ".."))) return false;
            if (name is "{top}" or "{maxResults}" && (!int.TryParse(value, System.Globalization.NumberStyles.None, null, out var top) || top <= 0)) return false;
            if (name == "{principalId}" && !Guid.TryParseExact(value, "D", out _)) return false;
        }
        return true;
    }

    [GeneratedRegex("\\{[A-Za-z0-9_-]+\\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();
}

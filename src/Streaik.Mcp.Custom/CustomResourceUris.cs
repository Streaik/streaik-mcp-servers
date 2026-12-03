using System.Text.RegularExpressions;

namespace Streaik.Mcp.Custom;

public static partial class CustomResourceUris
{
    [GeneratedRegex(@"\{([A-Za-z0-9_][A-Za-z0-9_.-]*|[?&][A-Za-z0-9_][A-Za-z0-9_.,-]*)\}")]
    private static partial Regex Variables();

    public static bool TryHttps(string? text, out Uri uri)
    {
        uri = null!;
        if (text is not { Length: > 0 and <= 8192 } || text.Any(ch => ch is '\\' or '#' || char.IsControl(ch) || char.IsWhiteSpace(ch)) ||
            !Uri.TryCreate(text, UriKind.Absolute, out var candidate) || !candidate.IsWellFormedOriginalString() || candidate.Scheme != "https" ||
            !candidate.IsDefaultPort || candidate.UserInfo.Length != 0 || candidate.HostNameType != UriHostNameType.Dns ||
            candidate.IdnHost.EndsWith('.') || !candidate.IdnHost.Contains('.')) return false;
        uri = candidate;
        return true;
    }

    public static bool IsSupported(string? value, bool template)
    {
        if (!template) return TryHttps(value, out _);
        return TryPattern(value, out _, out _);
    }

    public static bool Matches(string template, Uri candidate)
    {
        if (!TryPattern(template, out var canonical, out var pattern) || canonical.IdnHost != candidate.IdnHost) return false;
        try
        {
            return Regex.IsMatch(candidate.AbsoluteUri, pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(100));
        }
        catch (Exception error) when (error is RegexMatchTimeoutException or NotSupportedException) { return false; }
    }

    private static bool TryPattern(string? text, out Uri uri, out string pattern)
    {
        pattern = "";
        uri = null!;
        if (text is not { Length: > 0 and <= 2048 } || !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        var authorityEnd = text.IndexOfAny(['/', '?'], 8);
        if (authorityEnd < 0 || text[..authorityEnd].Contains('{')) return false;
        var variables = Variables().Matches(text);
        if (variables.Count > 12 || Variables().Replace(text, "").IndexOfAny(['{', '}']) >= 0 ||
            !TryHttps(Variables().Replace(text, "placeholder"), out uri)) return false;
        var position = 0;
        pattern = "\\A";
        foreach (Match variable in variables)
        {
            pattern += Regex.Escape(text[position..variable.Index]);
            var name = variable.Groups[1].Value;
            if (name[0] == '?')
            {
                // RFC 6570 optional query variables are emitted in declared order. The first present name starts the query.
                var keys = name[1..].Split(',');
                if (keys.Length > 8) return false;
                pattern += "(?:" + string.Join('|', keys.Select((key, i) => $"\\?{Regex.Escape(key)}=[^&#]*" +
                    string.Concat(keys.Skip(i + 1).Select(next => $"(?:&{Regex.Escape(next)}=[^&#]*)?")))) + ")?";
            }
            else if (name[0] == '&')
                pattern += string.Concat(name[1..].Split(',').Select(key => $"(?:&{Regex.Escape(key)}=[^&#]*)?"));
            else
                pattern += "[^/?&#]+";
            position = variable.Index + variable.Length;
        }
        pattern += Regex.Escape(text[position..]) + "\\z";
        return true;
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace Streaik.Mcp.EntraAuth;

// Match the decoded OData path against the catalog without turning placeholders into arbitrary API paths.
internal sealed class SharePointResource
{
    private const string Prefix = "https://{tenantName}.sharepoint.com";
    private readonly Regex path;
    private readonly string query;
    internal string? MimeType { get; }

    internal SharePointResource(string template, string? mimeType)
    {
        if (!template.StartsWith(Prefix + "/", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid classic SharePoint resource template.");
        var parts = template[Prefix.Length..].Split('?', 2);
        query = parts.Length == 2 ? parts[1] : "";
        var pattern = new StringBuilder("\\A");
        var last = 0;
        var firstSite = true;
        foreach (Match slot in Regex.Matches(parts[0], @"\{[a-zA-Z]+\}"))
        {
            pattern.Append(Regex.Escape(parts[0][last..slot.Index]));
            pattern.Append(slot.Value switch
            {
                "{siteUrl}" when firstSite => "(?<site>[^/'%{}]+)",
                "{siteUrl}" => "\\k<site>",
                "{listTitle}" => "(?:[^/'%{}]|'')+",
                "{listId}" => "[0-9a-fA-F-]{36}",
                "{listItemId}" => "[0-9]+",
                "{folderRelativeUrl}" or "{fileRelativeUrl}" => "(?:[^'%{}]|'')+",
                _ => throw new InvalidOperationException("Unknown classic SharePoint template variable."),
            });
            if (slot.Value == "{siteUrl}") firstSite = false;
            last = slot.Index + slot.Length;
        }
        pattern.Append(Regex.Escape(parts[0][last..])).Append("\\z");
        path = new Regex(pattern.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        MimeType = mimeType;
    }

    internal bool Matches(Uri uri)
    {
        var decoded = Uri.UnescapeDataString(uri.AbsolutePath);
        if (decoded.Contains('\\') || decoded.Any(char.IsControl) ||
            Uri.UnescapeDataString(uri.Query.TrimStart('?')) != query) return false;
        try { return path.IsMatch(decoded); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

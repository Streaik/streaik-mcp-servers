using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

// Preserve the namespace used by existing MCP server hosts.
namespace Streaik.Mcp.Hosting;

/// <summary>Optional resources/read metadata. Providers can interpret the opaque cursor and page structured output themselves.</summary>
public readonly record struct ResourceReadPage(string? Cursor, int? Limit)
{
    public const int MaxLimit = 1000;
    public const int MaxCursorLength = 4096;
    public const int MaxTextPageCharacters = 64 * 1024;

    public bool IsRequested => Cursor is not null || Limit is not null;

    public static bool IsCsv(string? mime) => MediaTypeHeaderValue.TryParse(mime, out var type) &&
        type.MediaType?.ToLowerInvariant() is { } mediaType &&
        (mediaType is "text/csv" or "application/csv" || mediaType.EndsWith("+csv", StringComparison.Ordinal));

    public static ResourceReadPage FromMetadata(JsonObject? metadata)
    {
        string? cursor = null;
        int? limit = null;
        if (metadata?["cursor"] is { } cursorNode)
        {
            if (cursorNode is not JsonValue value || !value.TryGetValue(out cursor) ||
                string.IsNullOrWhiteSpace(cursor) || cursor.Length > MaxCursorLength || cursor.Any(char.IsControl))
                throw Invalid("The resource cursor is invalid.");
        }
        if (metadata?["limit"] is { } limitNode)
        {
            if (limitNode is not JsonValue value || !value.TryGetValue<int>(out var count) || count is < 1 or > MaxLimit)
                throw Invalid("The resource limit must be an integer from 1 to 1000.");
            limit = count;
        }
        return new(cursor, limit);
    }

    /// <summary>Page line-oriented text. Leave structural formats, binary data and MCP Apps intact.</summary>
    public ReadResourceResult ApplyToText(ReadResourceResult result, bool force = false)
    {
        if ((!IsRequested && !force) || result.Contents is not [TextResourceContents text] || !IsLineText(text.MimeType) ||
            result.Meta?["nextCursor"] is not null || text.Meta?["nextCursor"] is not null) return result;

        var (line, offset) = ParseLineCursor(Cursor);
        var source = text.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var start = 0;
        for (var i = 0; i < line && start < source.Length; i++)
        {
            var newline = source.IndexOf('\n', start);
            start = newline < 0 ? source.Length : newline + 1;
        }

        var output = new StringBuilder();
        var remaining = Limit ?? 100;
        for (; remaining > 0 && start < source.Length; remaining--)
        {
            var newline = source.IndexOf('\n', start);
            var end = newline < 0 ? source.Length : newline;
            if (offset > end - start) throw Invalid("The resource cursor no longer matches the text.");
            var separator = remaining != (Limit ?? 100) ? 1 : 0;
            var space = MaxTextPageCharacters - output.Length - separator;
            var count = end - start - offset;
            if (count > space)
            {
                // Start a long line on a clean page. Split only if a single line exceeds the whole page budget.
                if (separator != 0) break;
                if (char.IsHighSurrogate(source[start + offset + space - 1])) space--;
                output.Append(source, start + offset, space);
                offset += space;
                break;
            }
            if (separator != 0) output.Append('\n');
            output.Append(source, start + offset, count);
            offset = 0;
            line++;
            start = newline < 0 ? source.Length : newline + 1;
        }

        var metadata = text.Meta?.DeepClone().AsObject();
        if (start < source.Length)
        {
            metadata ??= new();
            metadata["nextCursor"] = offset == 0 ? FormattableString.Invariant($"line:{line}") : FormattableString.Invariant($"line:{line}:{offset}");
        }
        return new()
        {
            Contents = [new TextResourceContents { Uri = text.Uri, MimeType = text.MimeType, Text = output.ToString(), Meta = metadata }],
            Meta = result.Meta?.DeepClone().AsObject(), CacheScope = result.CacheScope, TimeToLive = result.TimeToLive,
        };
    }

    private static bool IsLineText(string? mime) => MediaTypeHeaderValue.TryParse(mime, out var type) &&
        type.MediaType?.ToLowerInvariant() is "text/plain" or "text/markdown" or "text/x-markdown";

    private static (int Line, int Offset) ParseLineCursor(string? cursor)
    {
        if (cursor is null) return (0, 0);
        var parts = cursor.Split(':');
        if (parts.Length is 2 or 3 && parts[0] == "line" &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var line))
        {
            if (parts.Length == 2) return (line, 0);
            if (int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)) return (line, offset);
        }
        throw Invalid("The resource cursor is not a valid line cursor.");
    }

    private static McpProtocolException Invalid(string message) => new(message, McpErrorCode.InvalidParams);
}

/// <summary>Extracts bounded PDF text without first serializing the document as an MCP blob.</summary>
public interface IPdfResourceTextExtractor
{
    string? Extract(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
}

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using CsvHelper;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Streaik.Decoders;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Servers.Content;

internal static class CsvResourcePaging
{
    private const int MaxBytes = ResourceContentDecoding.MaxBlobBytes;
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly CsvReaderOptions Options = new()
    {
        HasHeader = false, SkipEmptyLines = false, IncludeValuesInExceptions = false,
    };

    internal static async ValueTask<ReadResourceResult?> TryApplyAsync(ReadResourceResult result, ResourceReadPage page, CancellationToken ct)
    {
        if (!page.IsRequested || result.Contents is not [var content] || !ResourceReadPage.IsCsv(content.MimeType) ||
            result.Meta?["nextCursor"] is not null || content.Meta?["nextCursor"] is not null) return null;

        var offset = 0;
        if (page.Cursor is { } cursor && (!cursor.StartsWith("csv:", StringComparison.Ordinal) ||
            !int.TryParse(cursor.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out offset)))
            throw Invalid("The resource cursor is not a valid CSV cursor.");

        var contentType = MediaTypeHeaderValue.Parse(content.MimeType!);
        try
        {
            var source = content switch
            {
                TextResourceContents text => text.Text,
                BlobResourceContents blob when blob.Blob.Length <= ((MaxBytes + 2) / 3) * 4 && blob.DecodedData is { Length: <= MaxBytes } bytes =>
                    await DocumentText.ReadAsync(bytes, contentType.CharSet, MaxBytes, ct),
                _ => null,
            };
            if (source is null || source.Length > MaxBytes || Utf8.GetByteCount(source) > MaxBytes)
                throw Invalid("The CSV exceeds the supported resource size.");

            return Slice(result, content, contentType.MediaType!, Utf8.GetBytes(source), offset, page.Limit ?? 100, ct);
        }
        catch (CsvFormatException) { throw Invalid("The CSV resource could not be parsed."); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        { throw Invalid("The CSV resource could not be decoded."); }
    }

    private static ReadResourceResult Slice(ReadResourceResult result, ResourceContents content, string mime, byte[] source,
        int offset, int limit, CancellationToken ct)
    {
        using var csv = CsvReader.Create(source, Options);
        var row = 0;
        var start = 0;
        var end = 0;
        var characters = 0;
        var more = false;
        while (csv.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (row < offset) { row++; continue; }
            if (row - offset == limit) { more = true; break; }

            var recordStart = checked((int)csv.ByteOffset);
            var recordEnd = recordStart + csv.RawRecord.Length;
            // Retain original record separators as well as quoting, embedded line breaks, and whitespace.
            if (recordEnd < source.Length && source[recordEnd] == '\r') recordEnd++;
            if (recordEnd < source.Length && source[recordEnd] == '\n') recordEnd++;
            if (row == offset) start = end = recordStart;
            var size = Utf8.GetCharCount(source.AsSpan(end, recordEnd - end));
            if (size > ResourceReadPage.MaxTextPageCharacters - characters)
            {
                if (row == offset) throw Invalid("A CSV record exceeds the supported page size.");
                more = true;
                break;
            }
            end = recordEnd;
            characters += size;
            row++;
        }
        if (row < offset) throw Invalid("The resource cursor no longer matches the CSV.");

        var metadata = content.Meta?.DeepClone().AsObject();
        if (more)
        {
            metadata ??= new();
            metadata["nextCursor"] = FormattableString.Invariant($"csv:{row}");
        }
        return new()
        {
            Contents = [new TextResourceContents { Uri = content.Uri, MimeType = mime, Text = Utf8.GetString(source.AsSpan(start, end - start)), Meta = metadata }],
            Meta = result.Meta?.DeepClone().AsObject(), CacheScope = result.CacheScope, TimeToLive = result.TimeToLive,
        };
    }

    private static McpProtocolException Invalid(string message) => new(message, McpErrorCode.InvalidParams);
}

using System.ComponentModel.DataAnnotations;
using System.Text;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal sealed class GraphToolFiles(DelegatedFiles files, GraphToolSession session)
{
    internal const int MaxAttachmentBytes = 3 * 1024 * 1024;
    internal const int MaxSignatureBytes = 1024 * 1024;

    internal async Task<ToolFile> ReadAsync(string url, int limit, CancellationToken ct)
    {
        var http = await session.GetHttpAsync(ct);
        var token = http.DefaultRequestHeaders.Authorization!.Parameter!;
        var (name, mime, bytes) = await files.ReadOutlookFileAsync(url, limit, token, ct);
        return new(name, mime, bytes);
    }

    internal sealed record ToolFile(string Filename, string MimeType, byte[] Bytes)
    {
        internal string ReadHtml()
        {
            if (!MimeType.Equals("text/html", StringComparison.OrdinalIgnoreCase) &&
                !Filename.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
                !Filename.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("emailSignatureUrl must point to an HTML file.");
            using var stream = new MemoryStream(Bytes, writable: false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }
}

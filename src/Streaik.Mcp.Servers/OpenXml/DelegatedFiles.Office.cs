using System.Net.Http.Headers;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Servers;

internal sealed partial class DelegatedFiles
{
    internal const int OfficeFileLimit = 64 * 1024 * 1024;

    internal async Task<OfficeWriteTarget> ResolveOfficeTargetAsync(string url, string toolToken, CancellationToken ct)
    {
        if (!TryOutlookDriveUrl(url, out var uri))
            throw new ArgumentException("Supply an HTTPS OneDrive or SharePoint document link.");
        var item = await ResolveAsync(uri, ct, toolToken);
        if (!IsObject(item, "file") || !EntityTagHeaderValue.TryParse(Value(item, "eTag"), out var etag) || etag.Tag == "*")
            throw new DelegatedFileException("Office editing requires a drive item identity and ETag for a safe conditional write.");
        return new(Drive(item), Id(item), etag, Value(item, "name"), FileMime(item)!);
    }

    internal Task<byte[]> ReadOfficeContentAsync(OfficeWriteTarget target, string toolToken, CancellationToken ct) =>
        DownloadAsync(target.DriveId, target.ItemId, OfficeFileLimit, ct, toolToken);

    internal async Task<ResourceLinkBlock> UpdateOfficeFileAsync(OfficeWriteTarget target, BinaryData data,
        string toolToken, CancellationToken ct)
    {
        using var content = OfficeContent(data, target.Mime);
        // Never resolve the link again or refresh the ETag after Graph rejects the write.
        var item = await JsonAsync(HttpMethod.Put, new Uri(Graph, $"v1.0/drives/{target.DriveId}/items/{target.ItemId}/content"),
            ct, content, toolToken, target.ETag);
        return OfficeLink(item, target.Name ?? target.ItemId, target.Mime);
    }

    internal async Task<ResourceLinkBlock> SaveOfficeFileAsync(string name, string mime, BinaryData data, string toolToken, CancellationToken ct)
    {
        // Retain the original OneDrive-root filename behavior, but never accept a path as a filename.
        if (name.Length > 255 || name.Any(c => char.IsControl(c) || "/\\:\"<>|?*".Contains(c)))
            throw new ArgumentException("Use a simple Office output filename without path separators or special characters.");
        using var content = OfficeContent(data, mime);
        var drive = Id(await JsonAsync(HttpMethod.Get, new Uri(Graph, "v1.0/me/drive?$select=id"), ct, toolToken: toolToken));
        var uploaded = await JsonAsync(HttpMethod.Put, new Uri(Graph, $"v1.0/drives/{drive}/root:/{Uri.EscapeDataString(name)}:/content"),
            ct, content, toolToken);
        var item = await JsonAsync(HttpMethod.Get, new Uri(Graph, $"v1.0/drives/{drive}/items/{Id(uploaded)}"), ct, toolToken: toolToken);
        return OfficeLink(item, name, mime);
    }

    private static ByteArrayContent OfficeContent(BinaryData data, string mime)
    {
        if (data.ToMemory().Length > OfficeFileLimit) throw new ArgumentException("The Office file exceeds the 64 MiB size limit.");
        var content = new ByteArrayContent(data.ToArray());
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(mime, out var type) ? type : new("application/octet-stream");
        return content;
    }

    private static ResourceLinkBlock OfficeLink(JsonElement item, string name, string mime)
    {
        var url = Value(item, "webUrl");
        if (!TryOutlookDriveUrl(url, out _))
            throw new DelegatedFileException("Microsoft Graph did not return a usable link for the uploaded file.");
        return new()
        {
            Uri = url!, Name = Value(item, "name") ?? name, MimeType = FileMime(item) ?? mime,
            Description = Value(item, "description"),
            Size = item.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var length)
                ? length : null,
        };
    }
}

internal sealed record OfficeWriteTarget(string DriveId, string ItemId, EntityTagHeaderValue ETag, string? Name, string Mime)
{
    internal string VersionedId => $"{DriveId}/{ItemId}/{ETag}";
}

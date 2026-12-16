using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal sealed class OneDriveCanvasFiles(GraphToolSession session, DelegatedFiles files)
{
    private GraphServiceClient? graph;

    internal static OneDriveCanvasFiles For(RequestContext<CallToolRequestParams> context) =>
        context.Services!.GetRequiredService<OneDriveCanvasFiles>();

    private async Task<GraphServiceClient> GraphAsync(CancellationToken ct) => graph ??= await session.GetGraphAsync(ct);

    internal async Task<Drive> GetDriveAsync(string? driveId, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        var drive = driveId is null
            ? await client.Me.Drive.GetAsync(cancellationToken: ct)
            : await client.Drives[ValidateId(driveId)].GetAsync(cancellationToken: ct);
        _ = ValidateId(drive?.Id ?? throw new GraphToolException(driveId is null ? "Could not resolve default OneDrive." : $"Drive not found: {driveId}"));
        return drive!;
    }

    internal static string NormalizePath(string path, string? extension = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ValidationException("Path is required.");
        var normalized = path.Replace('\\', '/').Trim();
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        if (normalized.Split('/').Any(segment => segment is "." or "..") ||
            normalized.Any(c => char.IsControl(c) || ":*?\"<>|%".Contains(c)))
            throw new ValidationException("Invalid OneDrive path.");
        return extension is null || normalized.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? normalized : normalized + extension;
    }

    internal async Task<string[]> ListAsync(string drive, string directory, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        var driveRequest = client.Drives[drive];
        var path = directory.Trim('/');
        var children = path.Length == 0
            ? driveRequest.Items["root"].Children.WithUrl($"{MicrosoftGraphTools.Origin}/beta/drives/{Uri.EscapeDataString(drive)}/root/children")
            : driveRequest.Root.ItemWithPath(path).Children;
        try
        {
            var page = await children.GetAsync(cancellationToken: ct);
            return (page?.Value ?? []).Select(item => item.Name).OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        }
        catch (ApiException ex) when (ex.ResponseStatusCode == 404) { return []; }
    }

    internal async Task<string> ReadTextAsync(string drive, string path, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        var item = await client.Drives[drive].Root.ItemWithPath(path.Trim('/')).GetAsync(cancellationToken: ct);
        if (item?.File is null || item.Id is null) throw new GraphToolException("File not found");
        return Encoding.UTF8.GetString(await DownloadAsync(drive, item.Id, ct));
    }

    internal async Task<DriveItem?> WriteTextAsync(string drive, string path, string text, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
        return await client.Drives[drive].Root.ItemWithPath(path.Trim('/')).Content.PutAsync(stream, cancellationToken: ct);
    }

    internal async Task<DriveItem> ResolveSharedFileAsync(string link, CancellationToken ct)
    {
        if (!PublicWebResources.TryHttps(link, out var uri) || !DelegatedFiles.IsMicrosoftHost(uri))
            throw new ValidationException("Supply an HTTPS SharePoint or OneDrive file link.");
        var client = await GraphAsync(ct);
        var key = "u!" + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(link));
        var item = await client.Shares[key].DriveItem.GetAsync(cancellationToken: ct);
        if (item?.File is null || !DelegatedFiles.IsDriveId(item.Id) || !DelegatedFiles.IsDriveId(item.ParentReference?.DriveId))
            throw new GraphToolException("The link did not resolve to a OneDrive or SharePoint file.");
        return item;
    }

    internal Task<byte[]> DownloadAsync(DriveItem item, CancellationToken ct) => DownloadAsync(item.ParentReference!.DriveId!, item.Id!, ct);

    private async Task<byte[]> DownloadAsync(string drive, string item, CancellationToken ct) =>
        await files.DownloadDriveFileAsync(drive, item, await session.GetTokenAsync(ct), ct);

    internal async Task<DriveItem?> WriteSharedTextAsync(DriveItem item, string text, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
        return await client.Drives[item.ParentReference!.DriveId!].Items[item.Id!].Content.PutAsync(stream, cancellationToken: ct);
    }
}

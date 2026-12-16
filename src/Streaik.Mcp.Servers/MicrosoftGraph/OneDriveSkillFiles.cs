using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal sealed class OneDriveSkillFiles(GraphToolSession session, DelegatedFiles files)
{
    internal const string RootFolderName = "skills";
    internal const string SkillManifestName = "SKILL.md";
    internal const int TextLimit = 2 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private GraphServiceClient? graph;

    private async Task<GraphServiceClient> GraphAsync(CancellationToken ct) => graph ??= await session.GetGraphAsync(ct);

    internal async Task<string> GetDefaultDriveAsync(CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        return (await client.Me.Drive.GetAsync(config => config.QueryParameters.Select = ["id"], cancellationToken: ct))?.Id
            is { } id ? ValidateId(id) : throw new GraphToolException("Could not resolve the signed-in user's default OneDrive.");
    }

    private async Task<DriveItem?> FindAsync(string drive, string path, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        try { return await client.Drives[drive].Root.ItemWithPath(path.Trim('/')).GetAsync(cancellationToken: ct); }
        catch (ApiException ex) when (ex.ResponseStatusCode == 404) { return null; }
    }

    internal async Task<string?> ReadTextFileAsync(string drive, string path, CancellationToken ct)
    {
        var item = await FindAsync(drive, path, ct);
        if (item is null) return null;
        if (item.File is null || item.RemoteItem is not null || item.Id is null)
            throw new ValidationException("The skill path must point to a local OneDrive file.");
        return Decode(await files.DownloadDriveFileAsync(drive, item.Id, await session.GetTokenAsync(ct), ct, TextLimit));
    }

    internal async Task<bool> ExistsAsync(string drive, string path, CancellationToken ct) => await FindAsync(drive, path, ct) is not null;

    internal async Task<string[]> ListSkillFoldersAsync(string drive, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        try
        {
            var result = await client.Drives[drive].Root.ItemWithPath(RootFolderName).Children.GetAsync(cancellationToken: ct);
            return (result?.Value ?? []).Where(item => item.Folder is not null && item.RemoteItem is null && item.Package is null)
                .Select(item => item.Name).OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        }
        catch (ApiException ex) when (ex.ResponseStatusCode == 404) { return []; }
    }

    internal async Task EnsureFolderExistsAsync(string drive, string path, CancellationToken ct)
    {
        var client = await GraphAsync(ct);
        string? parentId = null;
        var currentPath = "";
        foreach (var name in path.Trim('/').Split('/'))
        {
            currentPath += "/" + name;
            var existing = await FindAsync(drive, currentPath, ct);
            if (existing is null)
            {
                var folder = new DriveItem { Name = name, Folder = new Folder(),
                    AdditionalData = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "fail" } };
                try
                {
                    var children = client.Drives[drive].Items[parentId ?? "root"].Children;
                    if (parentId is null)
                        children = children.WithUrl($"{MicrosoftGraphTools.Origin}/beta/drives/{Uri.EscapeDataString(drive)}/root/children");
                    existing = await children.PostAsync(folder, cancellationToken: ct);
                }
                catch (ApiException ex) when (ex.ResponseStatusCode == 409) { existing = await FindAsync(drive, currentPath, ct); }
            }
            if (existing?.Folder is null || existing.RemoteItem is not null || existing.Package is not null || existing.Id is null)
                throw new ValidationException("A skill folder path conflicts with a file or a shortcut.");
            parentId = ValidateId(existing.Id);
        }
    }

    internal async Task WriteTextFileAsync(string drive, string path, string content, CancellationToken ct, bool createOnly = false)
    {
        if (Utf8.GetByteCount(content) > TextLimit) throw new ValidationException("The skill file exceeds the 2 MB text limit.");
        var client = await GraphAsync(ct);
        using var bytes = new MemoryStream(Utf8.GetBytes(content), writable: false);
        await client.Drives[drive].Root.ItemWithPath(path.Trim('/')).Content.PutAsync(bytes, config =>
        {
            if (createOnly) config.Headers.Add("If-None-Match", "*");
        }, ct);
    }

    internal async Task DeleteAsync(RequestContext<CallToolRequestParams> context, string drive, string path, string expected,
        bool folder, CancellationToken ct)
    {
        var item = await FindAsync(drive, path, ct);
        if (item is not null && (item.Id is null || item.RemoteItem is not null || item.Package is not null ||
            (folder ? item.Folder is null : item.File is null)))
            throw new ValidationException(folder ? "The skill path does not point to a skill folder." : "The skill path does not point to a file.");

        var confirmation = context.Elicit(new SkillDeleteConfirmation(), ct, expected,
            noFormFallback: new SkillDeleteConfirmation { Name = expected }, targetId: $"{drive}:{item?.Id}");
        if (!string.Equals(confirmation.Name, expected, StringComparison.Ordinal))
            throw new ToolElicitationException("Confirmation did not match the name or path. Nothing was deleted.");
        if (item?.Id is not { } id)
        {
            if (folder) return; // Deleting a missing skill is idempotent.
            throw new ValidationException("The skill file does not exist.");
        }

        var client = await GraphAsync(ct);
        try { await client.Drives[drive].Items[ValidateId(id)].DeleteAsync(cancellationToken: ct); }
        catch (ApiException ex) when (folder && ex.ResponseStatusCode == 404) { }
    }

    internal async Task<List<string>> ListFilesRecursivelyIfExistsAsync(string drive, string path, CancellationToken ct)
    {
        var root = await FindAsync(drive, path, ct);
        if (root is null) return [];
        if (root.Id is null || root.Folder is null || root.RemoteItem is not null)
            throw new ValidationException("The skill path does not point to a local skill folder.");
        var client = await GraphAsync(ct);
        var result = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var entries = 0;
        await WalkAsync(root.Id, "", 0);
        return result.Order(StringComparer.OrdinalIgnoreCase).ToList();

        async Task WalkAsync(string id, string prefix, int depth)
        {
            if (depth > 16 || !visited.Add(id)) throw new ValidationException("The skill folder tree exceeds the supported limits.");
            var children = client.Drives[drive].Items[ValidateId(id)].Children;
            var expectedPath = children.ToGetRequestInformation().URI.AbsolutePath;
            var page = await children.GetAsync(cancellationToken: ct);
            for (var count = 0; count < 32; count++)
            {
                foreach (var child in page?.Value ?? [])
                {
                    ct.ThrowIfCancellationRequested();
                    if (++entries > 2048) throw new ValidationException("The skill folder contains too many entries.");
                    if (child.Name is not { Length: > 0 } name || child.RemoteItem is not null || child.Package is not null) continue;
                    if (child.Folder is not null && child.Id is { } childId) await WalkAsync(childId, prefix + name + "/", depth + 1);
                    else if (child.File is not null) result.Add(prefix + name);
                }
                if (page?.OdataNextLink is not { } next) return;
                page = await children.WithUrl(GraphContinuation.Validate(next, expectedPath)).GetAsync(cancellationToken: ct);
            }
            throw new ValidationException("The skill folder tree exceeds the supported pagination limit.");
        }
    }

    internal static string NormalizeSkillName(string name)
    {
        var normalized = NormalizeRelativePath(name);
        return !normalized.Contains('/') ? normalized : throw new ValidationException("Skill name must be a single folder name.");
    }

    internal static string NormalizeRelativePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/').Trim('/');
        if (normalized.Length is 0 or > 400 || normalized.Contains("..", StringComparison.Ordinal) ||
            normalized.Split('/').Any(part => part.Length == 0 || part != part.Trim() || part.EndsWith('.') ||
                part.Any(ch => char.IsControl(ch) || ":*?\"<>|%".Contains(ch))))
            throw new ValidationException("Invalid relative path inside the skills folder.");
        return normalized;
    }

    internal static string Decode(byte[] bytes)
    {
        try
        {
            var text = Utf8.GetString(bytes).TrimStart('\uFEFF');
            return !text.Contains('\0') ? text : throw new ValidationException("The skill file must contain UTF-8 text.");
        }
        catch (DecoderFallbackException) { throw new ValidationException("The skill file must contain UTF-8 text."); }
    }

    [Description("Type the exact skill name or relative file path to confirm deletion: {0}")]
    private sealed class SkillDeleteConfirmation : IHasName
    {
        [System.Text.Json.Serialization.JsonPropertyName("name"), Required]
        public string Name { get; set; } = "";
    }
}

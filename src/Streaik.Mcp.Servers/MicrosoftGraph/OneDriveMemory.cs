using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class OneDriveMemory
{
    private const string Root = "/memories";
    private const int TextLimit = 2 * 1024 * 1024;

    [Description("View file or directory contents in OneDrive memory.")]
    [McpServerTool(Name = "onedrive_memory_view", Title = "View OneDrive memory", ReadOnly = true, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> OneDriveMemory_View(
        [Description("Path inside /memories. Path should always start with '/memories'")] string path,
        RequestContext<CallToolRequestParams> context,
        [Description("Optional: [startLine, endLine]")] int[]? view_range = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async ct =>
    {
        path = Normalize(path);
        var store = await OpenAsync(context, ct);
        var item = IsRoot(path) ? await store.FolderAsync(path, create: true, ct) : await store.FindAsync(path, ct);
        if (item is null && !path.Contains('.')) return Listing(path, []);
        if (item is null) throw new ValidationException("File not found");
        if (item.Folder is not null) return Listing(path, await store.ListAsync(item, ct));

        var content = await store.ReadAsync(item, ct);
        if (view_range is { Length: 2 })
        {
            var lines = content.Split('\n');
            var start = Math.Max(1, view_range[0]);
            var end = Math.Min(lines.Length, view_range[1]);
            if (start <= end) content = string.Join('\n', lines.Skip(start - 1).Take(end - start + 1));
        }
        return Text(content);
    });

    [Description("Create or overwrite a memory file in OneDrive.")]
    [McpServerTool(Name = "onedrive_memory_create", Title = "Create OneDrive memory", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> OneDriveMemory_Create(string path, string file_text,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) => Run(cancellationToken, async ct =>
    {
        path = Normalize(path, writable: true);
        var input = context.Elicit(new OneDriveCreateMemory { Text = file_text }, ct, path);
        using var content = Encode(input.Text);
        var store = await OpenAsync(context, ct);
        await store.FolderAsync(Parent(path), create: true, ct);
        await store.WriteAsync(path, content, ct);
        return Text("OK");
    });

    [Description("Replace text inside a memory file in OneDrive.")]
    [McpServerTool(Name = "onedrive_memory_str_replace", Title = "Replace OneDrive memory", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> OneDriveMemory_Str_Replace(string path, string old_str, string new_str,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) => Run(cancellationToken, async ct =>
    {
        path = Normalize(path, writable: true);
        var input = context.Elicit(new OneDriveReplaceMemory { TextToReplace = old_str, NewText = new_str }, ct, path);
        ArgumentException.ThrowIfNullOrEmpty(input.TextToReplace);
        var store = await OpenAsync(context, ct);
        var item = await store.GetFileAsync(path, ct);
        var text = await store.ReadAsync(item, ct);
        using var content = Encode(text.Replace(input.TextToReplace, input.NewText, StringComparison.Ordinal));
        await store.UpdateAsync(item, content, ct);
        return Text("OK");
    });

    [Description("Insert a line into a memory file in OneDrive.")]
    [McpServerTool(Name = "onedrive_memory_insert", Title = "Insert OneDrive memory line", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> OneDriveMemory_Insert(string path, int insert_line, string insert_text,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) => Run(cancellationToken, async ct =>
    {
        path = Normalize(path, writable: true);
        var input = context.Elicit(new OneDriveInsertMemory { Text = insert_text, Line = insert_line }, ct, path);
        var store = await OpenAsync(context, ct);
        var item = await store.GetFileAsync(path, ct);
        var lines = (await store.ReadAsync(item, ct)).Split('\n').ToList();
        lines.Insert(Math.Clamp(input.Line, 1, lines.Count + 1) - 1, input.Text);
        using var content = Encode(string.Join('\n', lines));
        await store.UpdateAsync(item, content, ct);
        return Text("OK");
    });

    [Description("Delete a memory file in OneDrive.")]
    [McpServerTool(Name = "onedrive_memory_delete", Title = "Delete OneDrive memory", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> OneDriveMemory_Delete(
        [Description("The full path of the memory to delete.")] string path,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async ct =>
    {
        path = Normalize(path, writable: true);
        var store = await OpenAsync(context, ct);
        var item = await store.FindAsync(path, ct);
        var result = await context.ConfirmAndDeleteAsync<OneDriveDeleteMemory>(path,
            token => item is null ? Task.CompletedTask : store.DeleteAsync(item, token),
            $"Memory '{path}' deleted successfully.", ct, targetId: $"{store.Drive}:{item?.Id}", exactMatch: true);
        return result.IsError == true ? result : new() { StructuredContent = System.Text.Json.JsonSerializer.SerializeToElement(result, OutputJson) };
    });

    [Description("Rename or move a memory file/directory in OneDrive.")]
    [McpServerTool(Name = "onedrive_memory_rename", Title = "Rename OneDrive memory", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> OneDriveMemory_Rename(string old_path, string new_path,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) => Run(cancellationToken, async ct =>
    {
        var input = context.Elicit(new OneDriveRenameMemory { OldPath = old_path, NewPath = new_path }, ct);
        var from = Normalize(input.OldPath, writable: true);
        var to = Normalize(input.NewPath, writable: true);
        if (to.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)) throw new ValidationException("Cannot move a memory folder into itself.");
        var store = await OpenAsync(context, ct);
        var item = await store.FindAsync(from, ct) ?? throw new ValidationException("File not found");
        if (from != to) await store.MoveAsync(item, to, ct);
        return Text("OK");
    });

    private static Task<CallToolResult> Run(CancellationToken ct,
        Func<CancellationToken, Task<CallToolResult>> action) => WithExceptionCheck(() => action(ct));

    private static CallToolResult Listing(string path, IEnumerable<string> names) =>
        Text($"Directory: {path}{Environment.NewLine}" + string.Join('\n', names.Select(name => $"- {name}")));

    private static string Normalize(string path, bool writable = false)
    {
        var normalized = "/" + path.Trim().Replace('\\', '/').Trim('/');
        if ((!IsRoot(normalized) && !normalized.StartsWith(Root + "/", StringComparison.OrdinalIgnoreCase)) || normalized.Length > 400 ||
            normalized[1..].Split('/').Any(part => part is "" or "." or ".." || part != part.Trim() || part.EndsWith('.') ||
                part.Any(ch => char.IsControl(ch) || ":*?\"<>|%#".Contains(ch))))
            throw new ValidationException("A valid path inside /memories is required.");
        if (writable && IsRoot(normalized)) throw new ValidationException("The /memories root cannot be modified directly.");
        return normalized;
    }

    private static bool IsRoot(string path) => string.Equals(path, Root, StringComparison.OrdinalIgnoreCase);
    private static string Parent(string path) => path[..path.LastIndexOf('/')];

    private static Stream Encode(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > TextLimit) throw new ValidationException("The memory file exceeds the 2 MB text limit.");
        return new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
    }

    private static async Task<Store> OpenAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        var services = context.Services!;
        var session = services.GetRequiredService<GraphToolSession>();
        var graph = await session.GetGraphAsync(ct);
        var drive = await graph.Me.Drive.GetAsync(config => config.QueryParameters.Select = ["id"], cancellationToken: ct);
        return new Store(session, graph, services.GetRequiredService<DelegatedFiles>(),
            drive?.Id is { } id ? ValidateId(id) : throw new GraphToolException("Could not resolve the signed-in user's default OneDrive."));
    }

    private sealed class Store(GraphToolSession session, GraphServiceClient graph, DelegatedFiles files, string drive)
    {
        internal string Drive => drive;

        private async Task<DriveItem?> FindPathAsync(string path, CancellationToken ct)
        {
            DriveItem? item;
            try { item = await graph.Drives[drive].Root.ItemWithPath(path.Trim('/')).GetAsync(cancellationToken: ct); }
            catch (ApiException ex) when (ex.ResponseStatusCode == 404) { return null; }
            if (item is not null) LocalId(item);
            return item;
        }

        internal async Task<DriveItem?> FindAsync(string path, CancellationToken ct)
        {
            if (!IsRoot(path) && await FolderAsync(Parent(path), create: false, ct) is null) return null;
            return await FindPathAsync(path, ct);
        }

        internal async Task<DriveItem?> FolderAsync(string path, bool create, CancellationToken ct)
        {
            DriveItem? parent = null;
            var current = "";
            foreach (var name in path.Trim('/').Split('/'))
            {
                current += "/" + name;
                var folder = await FindPathAsync(current, ct);
                if (folder is null && create)
                {
                    var children = graph.Drives[drive].Items[parent is null ? "root" : LocalId(parent)].Children;
                    if (parent is null)
                        children = children.WithUrl($"{MicrosoftGraphTools.Origin}/beta/drives/{Uri.EscapeDataString(drive)}/root/children");
                    try
                    {
                        folder = await children.PostAsync(new DriveItem
                        {
                            Name = name, Folder = new Folder(),
                            AdditionalData = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "fail" },
                        }, cancellationToken: ct);
                    }
                    catch (ApiException ex) when (ex.ResponseStatusCode == 409) { folder = await FindPathAsync(current, ct); }
                    if (folder is null) throw new GraphToolException("Could not create a OneDrive memory folder.");
                }
                if (folder is null) return null;
                LocalId(folder);
                if (folder.Folder is null) throw new ValidationException("A memory folder path points to a file.");
                parent = folder;
            }
            return parent;
        }

        internal async Task<List<string>> ListAsync(DriveItem folder, CancellationToken ct)
        {
            var children = graph.Drives[drive].Items[LocalId(folder)].Children;
            var expectedPath = children.ToGetRequestInformation().URI.AbsolutePath;
            var page = await children.GetAsync(cancellationToken: ct);
            var names = new List<string>();
            for (var count = 0; count < 32; count++)
            {
                foreach (var item in page?.Value ?? [])
                    if (!string.IsNullOrWhiteSpace(item.Name)) names.Add(item.Name);
                if (page?.OdataNextLink is not { } next) return names;
                page = await children.WithUrl(GraphContinuation.Validate(next, expectedPath)).GetAsync(cancellationToken: ct);
            }
            throw new ValidationException("The memory directory exceeds the supported pagination limit.");
        }

        internal async Task<DriveItem> GetFileAsync(string path, CancellationToken ct) =>
            await FindAsync(path, ct) is { File: not null } item ? item : throw new ValidationException("File not found");

        internal async Task<string> ReadAsync(DriveItem item, CancellationToken ct)
        {
            if (item.File is null) throw new ValidationException("The memory path does not point to a file.");
            return Encoding.UTF8.GetString(await files.DownloadDriveFileAsync(drive, LocalId(item), await session.GetTokenAsync(ct), ct, TextLimit));
        }

        internal async Task WriteAsync(string path, Stream content, CancellationToken ct)
        {
            var existing = await FindPathAsync(path, ct);
            if (existing is not null)
            {
                if (existing.File is null) throw new ValidationException("The memory path does not point to a file.");
                await UpdateAsync(existing, content, ct);
                return;
            }
            await graph.Drives[drive].Root.ItemWithPath(path.Trim('/')).Content.PutAsync(content,
                config => config.Headers.Add("If-None-Match", "*"), ct);
        }

        internal async Task UpdateAsync(DriveItem item, Stream content, CancellationToken ct) =>
            await graph.Drives[drive].Items[LocalId(item)].Content.PutAsync(content, config => AddETag(config.Headers, item), ct);

        internal async Task DeleteAsync(DriveItem item, CancellationToken ct)
        {
            try { await graph.Drives[drive].Items[LocalId(item)].DeleteAsync(config => AddETag(config.Headers, item), ct); }
            catch (ApiException ex) when (ex.ResponseStatusCode == 404) { }
        }

        internal async Task MoveAsync(DriveItem item, string to, CancellationToken ct)
        {
            var parent = await FolderAsync(Parent(to), create: true, ct) ?? throw new GraphToolException("Could not resolve the destination folder.");
            // Use a single Graph move, rather than copying and then deleting the source.
            await graph.Drives[drive].Items[LocalId(item)].PatchAsync(new DriveItem
            {
                Name = to[(to.LastIndexOf('/') + 1)..], ParentReference = new ItemReference { Id = LocalId(parent) },
            }, config => AddETag(config.Headers, item), ct);
        }

        private static void AddETag(RequestHeaders headers, DriveItem item)
        {
            if (item.ETag is { Length: > 0 } etag) headers.Add("If-Match", etag);
        }

        private static string LocalId(DriveItem item) => item.Id is { } id && item.RemoteItem is null && item.Package is null
            ? ValidateId(id) : throw new ValidationException("The memory path must point to a local OneDrive item.");
    }

    [Description("Review the text for the OneDrive memory file {0}.")]
    private sealed class OneDriveCreateMemory
    {
        [Required, JsonPropertyName("text"), Description("Text content to write to the file.")]
        public string Text { get; set; } = default!;
    }

    [Description("Review the line to insert into the OneDrive memory file {0}.")]
    private sealed class OneDriveInsertMemory
    {
        [Required, JsonPropertyName("line"), Description("Line number to insert at (1-based).")]
        public int Line { get; set; }
        [Required, JsonPropertyName("text"), Description("The text to insert at the specified line.")]
        public string Text { get; set; } = default!;
    }

    [Description("Review the text replacement in the OneDrive memory file {0}.")]
    private sealed class OneDriveReplaceMemory
    {
        [Required, JsonPropertyName("text_to_replace"), Description("Text to replace.")]
        public string TextToReplace { get; set; } = default!;
        [Required, JsonPropertyName("new_text"), Description("New text.")]
        public string NewText { get; set; } = default!;
    }

    [Description("Type the exact memory path to confirm deletion: {0}")]
    private sealed class OneDriveDeleteMemory : IHasName
    {
        [Required, JsonPropertyName("name"), Description("The full path of the memory to delete (must match exactly).")]
        public string Name { get; set; } = "";
    }

    [Description("Review the source and destination of the OneDrive memory move.")]
    private sealed class OneDriveRenameMemory
    {
        [Required, JsonPropertyName("old_path")]
        public string OldPath { get; set; } = default!;
        [Required, JsonPropertyName("new_path")]
        public string NewPath { get; set; } = default!;
    }
}

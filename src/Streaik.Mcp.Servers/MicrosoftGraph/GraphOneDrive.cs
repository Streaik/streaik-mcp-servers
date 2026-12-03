using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphOneDrive
{
    [Description("Copy a file between OneDrive or SharePoint document libraries. The destination file may use a different file name.")]
    [McpServerTool(Title = "Copy OneDrive/SharePoint file", Name = "graph_onedrive_copy_file", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Copy(RequestContext<CallToolRequestParams> requestContext,
        [Description("Drive ID containing the source file.")] string? sourceDriveId = null,
        [Description("Drive item ID of the source file.")] string? sourceItemId = null,
        [Description("Drive ID of the destination document library.")] string? destinationDriveId = null,
        [Description("Destination folder path relative to the document library root. Leave empty to copy to the root. Example: 'SiteAssets' or 'Documents/Logos'.")] string? destinationFolderPath = null,
        [Description("File name to use at the destination, including extension. This may differ from the source file name.")] string? destinationFileName = null,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new CopyInput { SourceDriveId = sourceDriveId, SourceItemId = sourceItemId,
                DestinationDriveId = destinationDriveId, DestinationFolderPath = destinationFolderPath, DestinationFileName = destinationFileName }, cancellationToken);
            var fromDrive = Id(input.SourceDriveId);
            var fromItem = Id(input.SourceItemId);
            var toDrive = Id(input.DestinationDriveId);
            var source = await client.Drives[fromDrive].Items[fromItem].GetAsync(options =>
                options.QueryParameters.Select = ["id", "name", "size", "file", "folder"], cancellationToken);
            if (source?.File is null || source.Folder is not null) throw new ValidationException("The source drive item must be a file.");
            var folder = FolderPath(input.DestinationFolderPath);
            var name = FileName(string.IsNullOrWhiteSpace(input.DestinationFileName) ? source.Name : input.DestinationFileName.Trim());
            var destination = Join(folder, name);
            var files = requestContext.Services!.GetRequiredService<DelegatedFiles>();
            var session = requestContext.Services!.GetRequiredService<GraphToolSession>();
            using var bytes = new MemoryStream(await files.DownloadDriveFileAsync(fromDrive, fromItem,
                await session.GetTokenAsync(cancellationToken), cancellationToken), writable: false);
            var copied = await client.Drives[toDrive].Root.ItemWithPath(destination).Content.PutAsync(bytes, cancellationToken: cancellationToken)
                ?? throw new GraphToolException("Microsoft Graph returned no destination drive item.");
            return new { SourceDriveId = fromDrive, SourceItemId = fromItem, SourceFileName = source.Name, SourceSize = source.Size,
                DestinationDriveId = toDrive, DestinationFolderPath = folder, DestinationFileName = name, DestinationPath = destination,
                DestinationItemId = copied.Id, DestinationWebUrl = copied.WebUrl, DestinationSize = copied.Size, Status = "Copied file successfully." };
        }));

    [Description("Uploads a file to the specified OneDrive location.")]
    [McpServerTool(Title = "Upload file to OneDrive", Name = "graph_onedrive_upload_file", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Upload([Description("The OneDrive Drive ID.")] string driveId,
        [Description("The file name (e.g. foo.txt).")] string filename, [Description("The folder path in OneDrive (e.g. docs).")] string path,
        [Description("The file contents as a string.")] string content, RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new UploadInput { Name = filename, Path = path, Content = content }, cancellationToken);
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(input.Content ?? string.Empty), writable: false);
            return await client.Drives[Id(driveId)].Root.ItemWithPath(Join(FolderPath(input.Path), FileName(input.Name))).Content
                .PutAsync(bytes, cancellationToken: cancellationToken);
        }));

    [Description("Create a folder in the specified OneDrive or SharePoint document library.")]
    [McpServerTool(Title = "Create OneDrive/SharePoint folder", Name = "graph_onedrive_create_folder", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> CreateFolder([Description("The OneDrive or SharePoint Drive ID.")] string driveId,
        [Description("The name of the new folder.")] string name, RequestContext<CallToolRequestParams> requestContext,
        [Description("Folder path within the document library. Leave empty for root. Use slashes for subfolders, e.g. 'Invoices/2025'.")] string? parentPath = "",
        [Description("The ID of the content type (for Document Set, optional).")] string? contentTypeId = null,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new FolderInput { Name = name, ContentTypeId = contentTypeId }, cancellationToken);
            var parent = FolderPath(parentPath);
            var type = string.IsNullOrWhiteSpace(input.ContentTypeId) ? null : Id(input.ContentTypeId);
            var drive = client.Drives[Id(driveId)];
            var folder = new DriveItem { Name = FileName(input.Name), Folder = new Folder(),
                AdditionalData = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "fail" } };
            var created = parent.Length == 0
                ? await drive.Items[Id((await drive.Root.GetAsync(cancellationToken: cancellationToken))?.Id)].Children.PostAsync(folder, cancellationToken: cancellationToken)
                : await drive.Root.ItemWithPath(parent).Children.PostAsync(folder, cancellationToken: cancellationToken);
            if (type is not null)
            {
                var item = await drive.Items[Id(created?.Id)].GetAsync(options => options.QueryParameters.Expand = ["listItem"], cancellationToken);
                var ids = item?.SharepointIds ?? created?.SharepointIds ?? created?.ParentReference?.SharepointIds;
                await client.Sites[Id(item?.ParentReference?.SiteId ?? created?.ParentReference?.SiteId ?? ids?.SiteId)]
                    .Lists[Id(ids?.ListId)].Items[Id(item?.ListItem?.Id)].PatchAsync(new ListItem { ContentType = new ContentTypeInfo { Id = type } },
                        cancellationToken: cancellationToken);
            }
            return created;
        }));

    [Description("Rename a file or folder in OneDrive or a SharePoint document library.")]
    [McpServerTool(Title = "Rename OneDrive/SharePoint item", Name = "graph_onedrive_rename_item", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Rename([Description("Drive ID containing the item.")] string driveId,
        [Description("Drive item ID to rename.")] string itemId, [Description("New file or folder name.")] string name,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(() => client.Drives[Id(driveId)].Items[Id(itemId)].PatchAsync(
            new DriveItem { Name = FileName(requestContext.Elicit(new RenameInput { Name = name }, cancellationToken).Name) }, cancellationToken: cancellationToken)));

    [Description("Move a file or folder to another folder in the same OneDrive or SharePoint drive.")]
    [McpServerTool(Title = "Move OneDrive/SharePoint item", Name = "graph_onedrive_move_item", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Move([Description("Drive ID containing the item and destination folder.")] string driveId,
        [Description("Drive item ID to move.")] string itemId, [Description("Destination folder drive item ID.")] string destinationFolderId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(() => client.Drives[Id(driveId)].Items[Id(itemId)].PatchAsync(new DriveItem
        {
            ParentReference = new ItemReference { Id = Id(requestContext.Elicit(new MoveInput { DestinationFolderId = destinationFolderId }, cancellationToken).DestinationFolderId) },
        }, cancellationToken: cancellationToken)));

    [Description("Delete a file or folder from OneDrive or a SharePoint document library.")]
    [McpServerTool(Title = "Delete OneDrive/SharePoint item", Name = "graph_onedrive_delete_item", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Delete([Description("Drive ID containing the item.")] string driveId,
        [Description("Drive item ID to delete.")] string itemId, RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<DeleteInput>(Id(itemId), ct => client.Drives[Id(driveId)].Items[itemId].DeleteAsync(cancellationToken: ct),
            "Drive item deleted.", cancellationToken));

    private static string Id(string? value) => GraphToolSupport.ValidateId(value ?? "");
    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}/{name}";
    private static string FolderPath(string? path) => string.IsNullOrWhiteSpace(path) ? "" : string.Join('/',
        path.Replace('\\', '/').Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(FileName));
    private static string FileName(string? name) => !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.Any(c => char.IsControl(c) || "/\\:\"<>|?*".Contains(c)) ? name : throw new ValidationException("Invalid OneDrive file or folder name.");

    [Description("Review the source and destination for the file copy.")]
    private sealed class CopyInput
    {
        [Required, JsonPropertyName("sourceDriveId")] public string? SourceDriveId { get; set; }
        [Required, JsonPropertyName("sourceItemId")] public string? SourceItemId { get; set; }
        [Required, JsonPropertyName("destinationDriveId")] public string? DestinationDriveId { get; set; }
        [JsonPropertyName("destinationFolderPath")] public string? DestinationFolderPath { get; set; }
        [JsonPropertyName("destinationFileName")] public string? DestinationFileName { get; set; }
    }
    [Description("Review the file to upload.")]
    private sealed class UploadInput
    {
        [Required, JsonPropertyName("filename")] public string? Name { get; set; }
        [JsonPropertyName("path")] public string? Path { get; set; }
        [JsonPropertyName("content")] public string? Content { get; set; }
    }
    [Description("Review the folder to create.")]
    private sealed class FolderInput
    {
        [Required, JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("contentTypeId")] public string? ContentTypeId { get; set; }
    }
    [Description("Review the new file or folder name.")]
    private sealed class RenameInput { [Required, JsonPropertyName("name")] public string? Name { get; set; } }
    [Description("Review the destination folder.")]
    private sealed class MoveInput { [Required, JsonPropertyName("destinationFolderId")] public string? DestinationFolderId { get; set; } }
    [Description("Please confirm the drive item ID to delete: {0}")]
    private sealed class DeleteInput : IHasName { [Required, JsonPropertyName("name")] public string Name { get; set; } = ""; }
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;
using static Streaik.Mcp.Servers.MicrosoftGraph.OneDriveCanvasFiles;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class OneDriveCanvas
{
    private static readonly JsonSerializerOptions LegacyJson = new(JsonSerializerOptions.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [Description("Read a canvas (.md) file from OneDrive, or list a directory if path points to a folder.")]
    [McpServerTool(Title = "Read Canvas", Name = "onedrive_canvas_read", ReadOnly = true, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> Read(
        [Description("Canvas path (e.g. /Projects/Notes/Todo.md or /Projects/Notes). If no .md extension is provided, a directory is assumed unless the exact file exists.")] string path,
        RequestContext<CallToolRequestParams> context,
        [Description("Optional: [startLine, endLine] (1-based)")] int[]? view_range = null,
        [Description("Optional: OneDrive Drive ID. If omitted, the user's default drive is used.")] string? driveId = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var isDirectory = !path.Contains('.') || path.EndsWith('/');
        var normalized = NormalizePath(path, isDirectory ? null : ".md");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, cancellationToken);
        if (isDirectory)
        {
            var children = await files.ListAsync(drive.Id!, normalized, cancellationToken);
            return Text($"Directory: {normalized}{Environment.NewLine}" + string.Join('\n', children.Select(name => $"- {name}")));
        }

        var content = await files.ReadTextAsync(drive.Id!, normalized, cancellationToken);
        if (view_range is [var first, var last])
        {
            var lines = content.Split('\n');
            var start = Math.Max(1, first);
            var end = Math.Min(lines.Length, last);
            if (start <= end) content = string.Join('\n', lines.Skip(start - 1).Take(end - start + 1));
        }
        return Text(content);
    });

    [Description("Create or overwrite a canvas (.md) file at the specified OneDrive path.")]
    [McpServerTool(Title = "Create Canvas", Name = "onedrive_canvas_create", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> Create(
        [Description("Canvas file path, e.g. /Projects/Notes/Todo.md ('.md' auto-appended if missing).")] string path,
        [Description("Markdown content to write.")] string file_text,
        RequestContext<CallToolRequestParams> context,
        [Description("Optional: OneDrive Drive ID. If omitted, the user's default drive is used.")] string? driveId = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var normalized = NormalizePath(path, ".md");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, cancellationToken);
        var typed = context.Elicit(new CanvasCreateInput { Text = file_text }, cancellationToken, targetId: $"{drive.Id}:{normalized}");
        var result = await files.WriteTextAsync(drive.Id!, normalized, typed.Text, cancellationToken);
        return new EmbeddedResourceBlock { Resource = new TextResourceContents
        {
            Uri = result?.WebUrl ?? throw new GraphToolException("OneDrive did not return a link to the saved canvas."),
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(result, LegacyJson),
        } }.ToCallToolResult();
    });

    [Description("Insert a line into a canvas (.md) file at the given 1-based index.")]
    [McpServerTool(Title = "Insert Canvas line", Name = "onedrive_canvas_insert", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> Insert(
        [Description("Canvas file path, e.g. /Projects/Notes/Todo.md ('.md' auto-appended if missing).")] string path,
        [Description("1-based line number to insert at. If beyond EOF, appends.")] int insert_line,
        [Description("Text to insert at the specified line.")] string insert_text,
        RequestContext<CallToolRequestParams> context,
        [Description("Optional: OneDrive Drive ID. If omitted, the user's default drive is used.")] string? driveId = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var normalized = NormalizePath(path, ".md");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, cancellationToken);
        var typed = context.Elicit(new CanvasInsertInput { Line = insert_line, Text = insert_text }, cancellationToken, targetId: $"{drive.Id}:{normalized}");
        var content = await files.ReadTextAsync(drive.Id!, normalized, cancellationToken);
        var lines = content.Split('\n').ToList();
        lines.Insert(Math.Min(Math.Max(1, typed.Line) - 1, lines.Count), typed.Text);
        await files.WriteTextAsync(drive.Id!, normalized, string.Join('\n', lines), cancellationToken);
        return Text("OK");
    });

    [Description("Replace text inside a canvas (.md) file (simple find/replace).")]
    [McpServerTool(Title = "Replace Canvas text", Name = "onedrive_canvas_replace", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> Replace(
        [Description("Canvas file path, e.g. /Projects/Notes/Todo.md ('.md' auto-appended if missing).")] string path,
        [Description("Text to find.")] string old_str,
        [Description("Replacement text.")] string new_str,
        RequestContext<CallToolRequestParams> context,
        [Description("Optional: OneDrive Drive ID. If omitted, the user's default drive is used.")] string? driveId = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var normalized = NormalizePath(path, ".md");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, cancellationToken);
        var typed = context.Elicit(new CanvasReplaceInput { TextToReplace = old_str, NewText = new_str }, cancellationToken, targetId: $"{drive.Id}:{normalized}");
        var content = await files.ReadTextAsync(drive.Id!, normalized, cancellationToken);
        await files.WriteTextAsync(drive.Id!, normalized, content.Replace(typed.TextToReplace, typed.NewText, StringComparison.Ordinal), cancellationToken);
        return Text("OK");
    });

    [Description("Please fill in the canvas content.")]
    private sealed class CanvasCreateInput
    {
        [JsonPropertyName("text"), Required, Description("Markdown content to write to the file.")] public string Text { get; set; } = "";
    }

    [Description("Please fill in the canvas insert details.")]
    private sealed class CanvasInsertInput
    {
        [JsonPropertyName("line"), Required, Description("1-based line number to insert at.")] public int Line { get; set; }
        [JsonPropertyName("text"), Required, Description("Text to insert.")] public string Text { get; set; } = "";
    }

    [Description("Please fill in the canvas replace details.")]
    private sealed class CanvasReplaceInput
    {
        [JsonPropertyName("text_to_replace"), Required, Description("Text to replace.")] public string TextToReplace { get; set; } = "";
        [JsonPropertyName("new_text"), Required, Description("Replacement text.")] public string NewText { get; set; } = "";
    }
}

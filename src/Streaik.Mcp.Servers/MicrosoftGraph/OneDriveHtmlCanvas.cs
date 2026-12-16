using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml.XPath;
using HtmlAgilityPack;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;
using static Streaik.Mcp.Servers.MicrosoftGraph.OneDriveCanvasFiles;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class OneDriveHtmlCanvas
{
    private const string Selector = "Selector to locate the target HTML element. Uses XPath (not CSS). Examples: \"//body\", \"//div[@id='main']\", \"//section[contains(@class,'content')]\". Must resolve to exactly one element.";

    [Description("Read an HTML file from OneDrive.")]
    [McpServerTool(Title = "Read HTML Canvas", Name = "onedrive_html_read", ReadOnly = true, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> Read(string path, RequestContext<CallToolRequestParams> context, string? driveId = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var normalized = NormalizePath(path, ".html");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, cancellationToken);
        return Text(await files.ReadTextAsync(drive.Id!, normalized, cancellationToken));
    });

    [Description("Create or overwrite an HTML file.")]
    [McpServerTool(Title = "Create HTML Canvas", Name = "onedrive_html_create", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> Create(string path, string html, RequestContext<CallToolRequestParams> context, string? driveId = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var normalized = NormalizePath(path, ".html");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, cancellationToken);
        var typed = context.Elicit(new HtmlInput { Html = html }, cancellationToken, targetId: $"{drive.Id}:{normalized}");
        var doc = Parse(typed.Html);
        if (doc.ParseErrors.Any()) throw new ValidationException("Invalid HTML.");
        await files.WriteTextAsync(drive.Id!, normalized, doc.DocumentNode.OuterHtml, cancellationToken);
        return Text(drive.WebUrl ?? throw new GraphToolException("OneDrive did not return a link to the drive."));
    });

    [Description("Replace inner HTML of an element selected by CSS/XPath.")]
    [McpServerTool(Title = "Set HTML element content", Name = "onedrive_html_set_inner", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> SetInner(string path, [Description(Selector)] string selector, string html,
        RequestContext<CallToolRequestParams> context, string? driveId = null, CancellationToken cancellationToken = default) =>
        EditAsync(path, driveId, selector, context, cancellationToken, (node, target) =>
        {
            var typed = context.Elicit(new HtmlInput { Html = html }, cancellationToken, targetId: target);
            node.InnerHtml = typed.Html;
        });

    [Description("Replace an entire HTML element selected by CSS/XPath.")]
    [McpServerTool(Title = "Replace HTML element", Name = "onedrive_html_replace_element", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> ReplaceElement(string path, [Description(Selector)] string selector, string replacement_html,
        RequestContext<CallToolRequestParams> context, string? driveId = null, CancellationToken cancellationToken = default) =>
        EditAsync(path, driveId, selector, context, cancellationToken, (node, target) =>
        {
            var typed = context.Elicit(new HtmlInput { Html = replacement_html }, cancellationToken, targetId: target);
            var replacement = Parse(typed.Html).DocumentNode.FirstChild ?? throw new ValidationException("Invalid replacement HTML.");
            var parent = node.ParentNode ?? throw new ValidationException("Target element has no parent.");
            parent.ReplaceChild(replacement, node);
        });

    [Description("Copy an HTML document referenced by a OneDrive sharing URL into your own OneDrive using a specified filename, and return the new relative path.")]
    [McpServerTool(Title = "Copy HTML Canvas (by URL)", Name = "onedrive_html_copy", ReadOnly = false, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> Copy(
        [Description("OneDrive or SharePoint sharing URL of the HTML file.")] string sourceLink,
        [Description("Filename for the new HTML file (e.g. file-subject.html). .html extension is enforced.")] string filename,
        [Description("Destination folder path in your OneDrive (e.g. /Canvases). Defaults to root.")] string? destinationFolder,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        WithExceptionCheck(() => context.WithStructuredContent(async () =>
        {
            if (string.IsNullOrWhiteSpace(filename)) throw new ValidationException("Filename is required.");
            var safeFilename = filename.Trim().Replace('\\', '/');
            if (safeFilename.Contains('/')) throw new ValidationException("Filename must not contain path separators.");
            if (!safeFilename.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) safeFilename += ".html";
            var folder = string.IsNullOrWhiteSpace(destinationFolder) ? "/" : destinationFolder.Replace('\\', '/').TrimEnd('/');
            var targetPath = $"{folder}/{safeFilename}";
            var normalized = NormalizePath(targetPath);
            var files = For(context);
            var shared = await files.ResolveSharedFileAsync(sourceLink, cancellationToken);
            if (shared.Name?.EndsWith(".html", StringComparison.OrdinalIgnoreCase) != true)
                throw new ValidationException("Shared file is not an HTML document.");
            var drive = await files.GetDriveAsync(null, cancellationToken);
            Confirm(context, $"Copy the shared HTML file to '{targetPath}'? This may overwrite an existing file.",
                $"{shared.ParentReference!.DriveId}:{shared.Id}:{drive.Id}:{normalized}", cancellationToken);
            var html = Encoding.UTF8.GetString(await files.DownloadAsync(shared, cancellationToken));
            var result = await files.WriteTextAsync(drive.Id!, normalized, html, cancellationToken);
            return new { path = targetPath, url = result?.WebUrl };
        }));

    [Description("Clear all inner content of an HTML element, leaving the element itself intact.")]
    [McpServerTool(Title = "Clear HTML element", Name = "onedrive_html_clear_element", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> ClearElement(string path,
        [Description("Selector to locate the target HTML element. Uses XPath (not CSS). Examples: \"//body\", \"//main[@class='content']\", \"//div[@id='main']\". Must resolve to exactly one element.")] string selector,
        RequestContext<CallToolRequestParams> context, string? driveId = null, CancellationToken cancellationToken = default) =>
        EditAsync(path, driveId, selector, context, cancellationToken, (node, target) =>
        {
            Confirm(context, "Clear the selected HTML element's contents?", target, cancellationToken);
            node.RemoveAllChildren();
        });

    [Description("Download an image from a OneDrive or SharePoint URL, convert it to base64, and inject it into an HTML file placeholder (e.g. {imageBase64}).")]
    [McpServerTool(Title = "Add image into HTML template", Name = "onedrive_html_add_image_base64", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> AddImageBase64(
        [Description("SharePoint/OneDrive URL of the image file.")] string imageFileUrl,
        [Description("SharePoint/OneDrive URL of the HTML file that contains the placeholder.")] string htmlFileUrl,
        [Description("Placeholder variable name to replace. You can pass either 'imageBase64' or '{imageBase64}'.")] string variableName,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) => WithExceptionCheck(async () =>
    {
        var files = For(context);
        var source = await files.ResolveSharedFileAsync(imageFileUrl, cancellationToken);
        var destination = await files.ResolveSharedFileAsync(htmlFileUrl, cancellationToken);
        Confirm(context, "Embed the image in the HTML file and save the result?",
            $"{source.ParentReference!.DriveId}:{source.Id}:{destination.ParentReference!.DriveId}:{destination.Id}", cancellationToken);
        var mimeType = string.IsNullOrWhiteSpace(source.File?.MimeType) ? "image/jpeg" : source.File.MimeType;
        var dataUri = $"data:{mimeType};base64,{Convert.ToBase64String(await files.DownloadAsync(source, cancellationToken))}";
        var html = Encoding.UTF8.GetString(await files.DownloadAsync(destination, cancellationToken));
        var token = variableName.Trim();
        if (token is { Length: > 2 } && token.StartsWith('{') && token.EndsWith('}')) token = token[1..^1];
        var updated = await files.WriteSharedTextAsync(destination, html.Replace($"{{{token}}}", dataUri, StringComparison.Ordinal), cancellationToken);
        return new ResourceLinkBlock
        {
            Uri = updated?.WebUrl ?? throw new GraphToolException("OneDrive did not return a link to the updated HTML file."),
            Name = updated.Name ?? destination.Name ?? "HTML Canvas",
            MimeType = updated.File?.MimeType,
            Description = updated.Description,
            Size = updated.Size,
        }.ToCallToolResult();
    });

    private static Task<CallToolResult> EditAsync(string path, string? driveId, string selector, RequestContext<CallToolRequestParams> context,
        CancellationToken ct, Action<HtmlNode, string> edit) => WithExceptionCheck(async () =>
    {
        var normalized = NormalizePath(path, ".html");
        var files = For(context);
        var drive = await files.GetDriveAsync(driveId, ct);
        var doc = Parse(await files.ReadTextAsync(drive.Id!, normalized, ct));
        HtmlNode node;
        try { node = doc.DocumentNode.SelectSingleNode(selector) ?? throw new ValidationException("Target element not found."); }
        catch (XPathException) { throw new ValidationException("Invalid XPath selector."); }
        edit(node, $"{drive.Id}:{normalized}:{selector}");
        await files.WriteTextAsync(drive.Id!, normalized, doc.DocumentNode.OuterHtml, ct);
        return Text("OK");
    });

    private static HtmlDocument Parse(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc;
    }

    private static void Confirm(RequestContext<CallToolRequestParams> context, string message, string target, CancellationToken ct)
    {
        var typed = context.Elicit(new HtmlConfirmation(), ct, message, noFormFallback: new HtmlConfirmation { Confirm = true }, targetId: target);
        if (!typed.Confirm) throw new ToolElicitationException("The HTML canvas was not changed.");
    }

    [Description("Review the HTML to save to the canvas.")]
    private sealed class HtmlInput
    {
        [JsonPropertyName("html"), Required] public string Html { get; set; } = "";
    }

    [Description("{0}")]
    private sealed class HtmlConfirmation
    {
        [JsonPropertyName("confirm"), Required, Description("Confirm the HTML canvas write.")] public bool Confirm { get; set; }
    }
}

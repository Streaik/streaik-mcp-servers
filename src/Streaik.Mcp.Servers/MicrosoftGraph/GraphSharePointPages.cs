using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphSharePointPages
{
    [Description("Create a draft modern SharePoint site page with a title and optional introductory text.")]
    [McpServerTool(Title = "Create SharePoint draft page", Name = "graph_sharepoint_pages_create",
        Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> Create(
        [Description("Microsoft Graph site ID.")] string siteId,
        [Description("Page title.")] string title,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional page file name ending in .aspx.")] string? name = null,
        [Description("Optional introductory HTML for the first text web part.")] string? introductoryHtml = null,
        [Description("Whether comments are enabled.")] bool showComments = true,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new CreatePageInput
            {
                Title = title, Name = name, IntroductoryHtml = introductoryHtml, ShowComments = showComments,
            }, cancellationToken);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Title);
            ValidatePageName(input.Name);
            return await client.Sites[siteId].Pages.PostAsync(new SitePage
            {
                Title = input.Title.Trim(),
                Name = input.Name?.Trim() ?? PageNameFromTitle(input.Title),
                PageLayout = PageLayoutType.Article,
                ShowComments = input.ShowComments,
                CanvasLayout = string.IsNullOrWhiteSpace(input.IntroductoryHtml) ? null : CreateCanvas(input.IntroductoryHtml),
            }, cancellationToken: cancellationToken);
        }));

    [Description("Update the metadata of a modern SharePoint site page.")]
    [McpServerTool(Title = "Update SharePoint page metadata", Name = "graph_sharepoint_pages_update",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Update(
        [Description("Microsoft Graph site ID.")] string siteId,
        [Description("SharePoint page ID.")] string pageId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Updated page title.")] string? title = null,
        [Description("Updated page file name ending in .aspx.")] string? name = null,
        [Description("Enable or disable comments.")] bool? showComments = null,
        [Description("Promote as a normal page or news post: page or newsPost.")] string? promotionKind = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new UpdatePageInput
            {
                Title = title, Name = name, ShowComments = showComments, PromotionKind = promotionKind,
            }, cancellationToken);
            if (input.Title is null && input.Name is null && input.ShowComments is null && input.PromotionKind is null)
                throw new ValidationException("Provide at least one SharePoint page field to update.");
            ValidatePageName(input.Name);
            return await client.Sites[siteId].Pages[pageId].PatchAsync(new SitePage
            {
                Title = string.IsNullOrWhiteSpace(input.Title) ? null : input.Title.Trim(),
                Name = input.Name?.Trim(),
                ShowComments = input.ShowComments,
                PromotionKind = ParsePromotionKind(input.PromotionKind),
            }, cancellationToken: cancellationToken);
        }));

    [Description("Append a text web part to a modern SharePoint site page.")]
    [McpServerTool(Title = "Add text to SharePoint page", Name = "graph_sharepoint_pages_add_text_web_part",
        Destructive = true, OpenWorld = false)]
    public static Task<CallToolResult> AddTextWebPart(
        [Description("Microsoft Graph site ID.")] string siteId,
        [Description("SharePoint page ID.")] string pageId,
        [Description("Text web part HTML.")] string innerHtml,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new TextWebPartInput { InnerHtml = innerHtml }, cancellationToken);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.InnerHtml);
            return await client.Sites[siteId].Pages[pageId].GraphSitePage.WebParts.PostAsync(
                new TextWebPart { InnerHtml = input.InnerHtml }, cancellationToken: cancellationToken);
        }));

    [Description("Publish the current draft of a modern SharePoint site page.")]
    [McpServerTool(Title = "Publish SharePoint page", Name = "graph_sharepoint_pages_publish",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Publish(
        [Description("Microsoft Graph site ID.")] string siteId,
        [Description("SharePoint page ID to publish.")] string pageId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(async client =>
        {
            var input = requestContext.Elicit(new PublishPageInput { Name = pageId }, cancellationToken);
            var targetPageId = GraphToolSupport.ValidateId(input.Name);
            var request = new RequestInformation
            {
                HttpMethod = Method.POST,
                URI = new Uri($"{MicrosoftGraphTools.Origin}/beta/sites/{Uri.EscapeDataString(siteId)}/pages/{Uri.EscapeDataString(targetPageId)}/microsoft.graph.sitePage/publish"),
            };
            await client.RequestAdapter.SendNoContentAsync(request, cancellationToken: cancellationToken);
            return GraphToolSupport.Text("SharePoint page published.");
        });

    [Description("Delete a modern SharePoint site page.")]
    [McpServerTool(Title = "Delete SharePoint page", Name = "graph_sharepoint_pages_delete",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Delete(
        [Description("Microsoft Graph site ID.")] string siteId,
        [Description("SharePoint page ID to delete.")] string pageId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.ConfirmAndDeleteAsync<DeletePageInput>(pageId,
            ct => client.Sites[siteId].Pages[pageId].DeleteAsync(cancellationToken: ct),
            "SharePoint page deleted.", cancellationToken, exactMatch: true));

    [Description("Please review the new SharePoint page fields.")]
    public sealed class CreatePageInput
    {
        [Required, JsonPropertyName("title")] public string Title { get; set; } = default!;
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("introductoryHtml")] public string? IntroductoryHtml { get; set; }
        [JsonPropertyName("showComments")] public bool ShowComments { get; set; } = true;
    }

    [Description("Please review the SharePoint page metadata changes.")]
    public sealed class UpdatePageInput
    {
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("showComments")] public bool? ShowComments { get; set; }
        [JsonPropertyName("promotionKind")] public string? PromotionKind { get; set; }
    }

    [Description("Please review the text web part HTML.")]
    public sealed class TextWebPartInput
    {
        [Required, JsonPropertyName("innerHtml")] public string InnerHtml { get; set; } = default!;
    }

    [Description("Please review the SharePoint page ID to publish.")]
    public sealed class PublishPageInput
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }

    [Description("Please confirm the SharePoint page ID to delete: {0}")]
    public sealed class DeletePageInput : IHasName
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }

    private static CanvasLayout CreateCanvas(string html) => new()
    {
        HorizontalSections = [new HorizontalSection
        {
            Layout = HorizontalSectionLayoutType.OneColumn,
            Columns = [new HorizontalSectionColumn { Width = 12, Webparts = [new TextWebPart { InnerHtml = html.Trim() }] }],
        }],
    };

    private static void ValidatePageName(string? name)
    {
        if (name is not null && !name.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("SharePoint page name must end in .aspx.");
    }

    private static PagePromotionType? ParsePromotionKind(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "page" => PagePromotionType.Page,
        "newspost" => PagePromotionType.NewsPost,
        _ => throw new ValidationException("Promotion kind must be page or newsPost."),
    };

    private static string PageNameFromTitle(string title)
    {
        var slug = string.Concat(title.Trim().Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
        return $"{(slug.Length == 0 ? "page" : slug)}.aspx";
    }
}

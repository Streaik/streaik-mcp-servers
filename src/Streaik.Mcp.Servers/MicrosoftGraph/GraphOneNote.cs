using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphOneNote
{
    [Description("Create a new OneNote page in a specified section.")]
    [McpServerTool(Title = "Create OneNote page",
        Name = "graph_onenote_create_page",
        UseStructuredContent = true,
        OutputSchemaType = typeof(OnenotePage),
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOneNote_CreatePage(
        [Description("The ID of the section where the page will be created.")] string sectionId,
        [Description("Title of the new page.")] string title,
        [Description("Page content.")] string content,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
         await GraphToolSupport.WithExceptionCheck(async () =>
         await requestContext.WithOboGraphClient(async client =>
         await requestContext.WithStructuredContent(async () =>
    {
        var input = requestContext.Elicit(new GraphNewOneNotePage { Title = title, Content = content }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Title);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Content);
        // OneNote's create-page API expects HTML, not a JSON OnenotePage request body.
        var html = $"<html><head><title>{WebUtility.HtmlEncode(input.Title)}</title></head><body>{input.Content}</body></html>";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(html));
        var request = new RequestInformation
        {
            HttpMethod = Method.POST,
            URI = new Uri($"{MicrosoftGraphTools.Origin}/beta/me/onenote/sections/{Uri.EscapeDataString(sectionId)}/pages"),
        };
        request.SetStreamContent(body, "text/html; charset=utf-8");
        return await client.RequestAdapter.SendAsync(request, OnenotePage.CreateFromDiscriminatorValue, cancellationToken: cancellationToken);
    })));

    [Description("Create a new OneNote section in a specified notebook.")]
    [McpServerTool(Title = "Create OneNote section",
        Name = "graph_onenote_create_section",
        UseStructuredContent = true,
        OutputSchemaType = typeof(OnenoteSection),
        Destructive = true, OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOneNote_CreateSection(
        [Description("The ID of the notebook where the section will be created.")] string notebookId,
        [Description("Displayname of the new section.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
         await GraphToolSupport.WithExceptionCheck(async () =>
         await requestContext.WithOboGraphClient(async client =>
         await requestContext.WithStructuredContent(async () =>
    {
        var (typed, notAccepted, _) = await requestContext.TryElicit(
            new GraphNewOneNoteSection()
            {
                DisplayName = displayName
            }, cancellationToken);

        // POST /me/onenote/notebooks/{notebookId}/sections
        var section = new OnenoteSection
        {
            DisplayName = typed!.DisplayName
        };

        return await client.Me
            .Onenote
            .Notebooks[notebookId]
            .Sections
            .PostAsync(section, cancellationToken: cancellationToken);
    })));

    [Description("Copy a personal Notebook to a group.")]
    [McpServerTool(Title = "Copy Notebook",
       Name = "graph_onenote_copy_notebook",
       Destructive = true,
       UseStructuredContent = true,
       OutputSchemaType = typeof(OnenoteOperation),
       OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOneNote_CopyNotebook(
       [Description("The ID of the notebook where the section will be created.")] string notebookId,
       [Description("Id of the group.")] string groupId,
       [Description("New name of the notebook")] string renameAs,
       RequestContext<CallToolRequestParams> requestContext,
       CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithStructuredContent(async () =>
   {
       var input = requestContext.Elicit(new GraphCopyNotebook { RenameAs = renameAs, GroupId = groupId }, cancellationToken);
       ArgumentException.ThrowIfNullOrWhiteSpace(input.RenameAs);
       GraphToolSupport.ValidateId(input.GroupId);
       var http = await requestContext.Services!.GetRequiredService<GraphToolSession>().GetHttpAsync(cancellationToken);
       var uri = $"{MicrosoftGraphTools.Origin}/beta/me/onenote/notebooks/{Uri.EscapeDataString(GraphToolSupport.ValidateId(notebookId))}/copyNotebook";
       using var response = await http.PostAsJsonAsync(uri, new { input.RenameAs, input.GroupId }, cancellationToken);
       if (response.StatusCode != HttpStatusCode.Accepted)
           throw new GraphToolException(GraphToolSupport.GraphFailure((int)response.StatusCode));

       // A 202 isn't completion. Graph returns the operation identifier in the header; do not follow a returned URL here.
       if (!response.Headers.TryGetValues("Operation-Location", out var headers) ||
           !Uri.TryCreate(new Uri(MicrosoftGraphTools.Origin), headers.FirstOrDefault(), out var operation) ||
           operation.Scheme != "https" || operation.IdnHost != MicrosoftGraphTools.Target || !operation.IsDefaultPort ||
           operation.UserInfo.Length != 0 || !operation.AbsolutePath.Contains("/onenote/operations/", StringComparison.OrdinalIgnoreCase) ||
           operation.Segments.LastOrDefault() is not { } operationId || operationId.EndsWith('/'))
           throw new GraphToolException("Graph accepted the notebook copy but did not return a usable operation identifier. Check OneNote before retrying.");

       return new OnenoteOperation { Id = Uri.UnescapeDataString(operationId) };
   }));

    [Description("Create a new OneNote notebook for the current user.")]
    [McpServerTool(Title = "Create OneNote notebook",
        Name = "graph_onenote_create_notebook",
        UseStructuredContent = true,
        OutputSchemaType = typeof(Notebook),
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOneNote_CreateNotebook(
        string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var (typed, notAccepted, _) = await requestContext.TryElicit(
            new GraphNewOneNoteNotebook()
            {
                DisplayName = displayName
            }, cancellationToken);

        // POST /me/onenote/notebooks
        var notebook = new Notebook
        {
            DisplayName = typed.DisplayName
        };

        return await client.Me
            .Onenote
            .Notebooks
            .PostAsync(notebook, cancellationToken: cancellationToken);
    })));

    [Description("Delete a specific OneNote page.")]
    [McpServerTool(Title = "Delete OneNote page",
            Name = "graph_onenote_delete_page",
            Destructive = true)]
    public static async Task<CallToolResult?> GraphOneNote_DeletePage(
        string pageId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async (client) =>
        await requestContext.ConfirmAndDeleteAsync<GraphDeleteOneNotePage>(
        pageId,
        async _ => await client.Me.Onenote.Pages[pageId].DeleteAsync(cancellationToken: cancellationToken),
        "Page deleted.",
        cancellationToken));

    [Description("Please fill in the entity id to confirm deletion: {0}")]
    public class GraphDeleteOneNotePage : IHasName
    {
        [JsonPropertyName("name")]
        [Required]
        [Description("The name value of the entity.")]
        public string Name { get; set; } = default!;


    }

    // ----- Elicited payloads -----
    [Description("Please provide details for the new OneNote page.")]
    public class GraphNewOneNotePage
    {
        [JsonPropertyName("title")]
        [Required]
        [Description("The title of the new OneNote page.")]
        public string Title { get; set; } = default!;

        [JsonPropertyName("content")]
        [Required]
        [MaxLength(int.MaxValue)]
        [Description("The HTML content of the new page body.")]
        public string Content { get; set; } = default!;
    }

    [Description("Please provide details for the new OneNote section.")]
    public class GraphNewOneNoteSection
    {
        [JsonPropertyName("displayName")]
        [Required]
        [Description("The name of the new section.")]
        public string DisplayName { get; set; } = default!;
    }

    [Description("Please provide details for the copy Notebook.")]
    public class GraphCopyNotebook
    {
        [JsonPropertyName("renameAs")]
        [Required]
        [Description("The new name of the notebook.")]
        public string RenameAs { get; set; } = default!;

        [JsonPropertyName("groupId")]
        [Required]
        [Description("The id of the group.")]
        public string GroupId { get; set; } = default!;
    }

    [Description("Please provide details for the new OneNote notebook.")]
    public class GraphNewOneNoteNotebook
    {
        [JsonPropertyName("displayName")]
        [Required]
        [Description("The name of the new notebook.")]
        public string DisplayName { get; set; } = default!;
    }
}

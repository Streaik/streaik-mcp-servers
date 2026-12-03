using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphToDo
{
    [Description("Add a linked resource to an existing Microsoft To Do task")]
    [McpServerTool(Title = "Add Linked Resource to To Do task",
        UseStructuredContent = true, OutputSchemaType = typeof(LinkedResource), Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_AddLinkedResource(
        [Description("To Do list id")] string listId,
        [Description("Task id")] string taskId,
        [Description("The external URL to link to the task. Must be HTTPS.")] string webUrl,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional display name for the link.")] string? displayName = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphNewLinkedResource { Url = webUrl, DisplayName = displayName }, cancellationToken);
        ValidateHttpsUrl(input.Url);
        var linkedResource = new LinkedResource { WebUrl = input.Url, DisplayName = input.DisplayName, ExternalId = Guid.NewGuid().ToString() };
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists[listId].Tasks[taskId].LinkedResources.PostAsync(linkedResource, cancellationToken: cancellationToken)));
    });

    [Description("Update a linked resource on an existing Microsoft To Do task.")]
    [McpServerTool(Title = "Update To Do linked resource", Name = "graph_todo_update_linked_resource",
        UseStructuredContent = true, OutputSchemaType = typeof(LinkedResource), Destructive = true,
        Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_UpdateLinkedResource(
        [Description("To Do list ID.")] string listId,
        [Description("To Do task ID.")] string taskId,
        [Description("Linked resource ID.")] string linkedResourceId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Replacement HTTPS URL. Leave empty to keep unchanged.")] string? webUrl = null,
        [Description("Replacement display name. Leave empty to keep unchanged.")] string? displayName = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphUpdateLinkedResource { WebUrl = webUrl, DisplayName = displayName }, cancellationToken);
        if (input.WebUrl is null && input.DisplayName is null)
            throw new ValidationException("webUrl or displayName must be provided.");
        if (input.WebUrl is not null) ValidateHttpsUrl(input.WebUrl);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists[listId].Tasks[taskId].LinkedResources[linkedResourceId].PatchAsync(
                new LinkedResource { WebUrl = input.WebUrl, DisplayName = input.DisplayName }, cancellationToken: cancellationToken)));
    });

    [Description("Delete a linked resource from an existing Microsoft To Do task.")]
    [McpServerTool(Title = "Delete To Do linked resource", Name = "graph_todo_delete_linked_resource",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_DeleteLinkedResource(
        [Description("To Do list ID.")] string listId,
        [Description("To Do task ID.")] string taskId,
        [Description("Linked resource ID to delete.")] string linkedResourceId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteLinkedResource>(GraphToolSupport.ValidateId(linkedResourceId),
            ct => client.Me.Todo.Lists[listId].Tasks[taskId].LinkedResources[linkedResourceId].DeleteAsync(cancellationToken: ct),
            "To Do linked resource deleted.", cancellationToken, exactMatch: true));

    private static void ValidateHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || parsed.Host.Length == 0)
            throw new ValidationException("webUrl must be a valid HTTPS URL.");
    }

    [Description("Please fill in the linked resource details")]
    public sealed class GraphNewLinkedResource
    {
        [Required, JsonPropertyName("url"), Description("The linked resource url.")] public string Url { get; set; } = default!;
        [JsonPropertyName("displayName"), Description("The linked resource display name.")] public string? DisplayName { get; set; }
    }

    [Description("Please review the linked resource fields to update.")]
    public sealed class GraphUpdateLinkedResource
    {
        [JsonPropertyName("webUrl")] public string? WebUrl { get; set; }
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    }

    [Description("Please confirm the To Do linked resource ID to delete: {0}")]
    public sealed class GraphDeleteLinkedResource : IHasName
    {
        [Required] public string Name { get; set; } = default!;
    }
}

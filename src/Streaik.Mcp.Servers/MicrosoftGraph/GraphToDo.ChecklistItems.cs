using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphToDo
{
    [Description("Create a checklist item on an existing Microsoft To Do task.")]
    [McpServerTool(Title = "Create To Do checklist item", Name = "graph_todo_create_checklist_item",
        UseStructuredContent = true, OutputSchemaType = typeof(ChecklistItem), Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_CreateChecklistItem(
        [Description("To Do list ID.")] string listId,
        [Description("To Do task ID.")] string taskId,
        [Description("Checklist item display name.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Whether the checklist item is completed.")] bool isChecked = false,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphChecklistItemInput { DisplayName = displayName, IsChecked = isChecked }, cancellationToken,
            preserveOmittedValues: true);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists[listId].Tasks[taskId].ChecklistItems.PostAsync(
                new ChecklistItem { DisplayName = input.DisplayName.Trim(), IsChecked = input.IsChecked }, cancellationToken: cancellationToken)));
    });

    [Description("Rename or complete/reopen a checklist item on a Microsoft To Do task.")]
    [McpServerTool(Title = "Update To Do checklist item", Name = "graph_todo_update_checklist_item",
        UseStructuredContent = true, OutputSchemaType = typeof(ChecklistItem), Destructive = true,
        Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_UpdateChecklistItem(
        [Description("To Do list ID.")] string listId,
        [Description("To Do task ID.")] string taskId,
        [Description("Checklist item ID.")] string checklistItemId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Updated display name. Leave empty to keep unchanged.")] string? displayName = null,
        [Description("Updated completion state. Leave empty to keep unchanged.")] bool? isChecked = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphChecklistItemUpdate { DisplayName = displayName, IsChecked = isChecked }, cancellationToken);
        if (input.DisplayName is null && input.IsChecked is null)
            throw new ValidationException("displayName or isChecked must be provided.");
        if (input.DisplayName is not null) ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists[listId].Tasks[taskId].ChecklistItems[checklistItemId].PatchAsync(
                new ChecklistItem { DisplayName = input.DisplayName?.Trim(), IsChecked = input.IsChecked }, cancellationToken: cancellationToken)));
    });

    [Description("Delete a checklist item from a Microsoft To Do task.")]
    [McpServerTool(Title = "Delete To Do checklist item", Name = "graph_todo_delete_checklist_item",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_DeleteChecklistItem(
        [Description("To Do list ID.")] string listId,
        [Description("To Do task ID.")] string taskId,
        [Description("Checklist item ID to delete.")] string checklistItemId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteChecklistItem>(GraphToolSupport.ValidateId(checklistItemId),
            ct => client.Me.Todo.Lists[listId].Tasks[taskId].ChecklistItems[checklistItemId].DeleteAsync(cancellationToken: ct),
            "To Do checklist item deleted.", cancellationToken, exactMatch: true));

    [Description("Please fill in the Microsoft To Do checklist item details.")]
    public sealed class GraphChecklistItemInput
    {
        [Required, JsonPropertyName("displayName")] public string DisplayName { get; set; } = default!;
        [JsonPropertyName("isChecked")] public bool IsChecked { get; set; }
    }

    [Description("Please fill in the Microsoft To Do checklist item fields to update.")]
    public sealed class GraphChecklistItemUpdate
    {
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [JsonPropertyName("isChecked")] public bool? IsChecked { get; set; }
    }

    [Description("Please confirm the To Do checklist item ID to delete: {0}")]
    public sealed class GraphDeleteChecklistItem : IHasName
    {
        [Required] public string Name { get; set; } = default!;
    }
}

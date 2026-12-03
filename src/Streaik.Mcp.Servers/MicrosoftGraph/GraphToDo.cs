using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TodoStatus = Microsoft.Graph.Beta.Models.TaskStatus;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphToDo
{
    [Description("Create a new Microsoft To Do task")]
    [McpServerTool(Title = "Create Microsoft To Do task",
        UseStructuredContent = true, OutputSchemaType = typeof(TodoTask), Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_CreateTask(
        [Description("ToDo list id")] string listId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The task title.")] string? title = null,
        [Description("The task content/description.")] string? content = null,
        [Description("The task content type (text or html).")] BodyType? contentType = BodyType.Text,
        [Description("The due date (YYYY-MM-DD).")] DateTime? dueDateTime = null,
        [Description("Importance (low, normal, high).")] Importance? importance = null,
        [Description("Linked resource URLs.")] IEnumerable<string>? linkedResources = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphNewTodoTask
        {
            Title = title ?? string.Empty, Content = content ?? string.Empty, ContentType = contentType ?? BodyType.Text,
            DueDateTime = dueDateTime, Importance = importance,
            LinkedResources = linkedResources is null ? null : JsonSerializer.Serialize(linkedResources),
        }, cancellationToken, preserveOmittedValues: true);

        var links = ReadLinkedResources(input.LinkedResources);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var tasks = client.Me.Todo.Lists[listId].Tasks;
            var task = await tasks.PostAsync(new TodoTask
            {
                Title = input.Title,
                Importance = input.Importance,
                Body = new ItemBody { Content = input.Content, ContentType = input.ContentType },
                DueDateTime = DueDate(input.DueDateTime),
            }, cancellationToken: cancellationToken);

            if (links.Length != 0)
            {
                if (task?.Id is not { Length: > 0 } taskId)
                    throw new GraphToolException("Microsoft Graph did not return a task ID for the linked resources.");
                var target = tasks[GraphToolSupport.ValidateId(taskId)].LinkedResources;
                foreach (var url in links)
                    await target.PostAsync(new LinkedResource { WebUrl = url }, cancellationToken: cancellationToken);
            }
            return task;
        }));
    });

    [Description("Create a new Microsoft To Do task list")]
    [McpServerTool(Title = "Create Microsoft To Do task list",
        UseStructuredContent = true, OutputSchemaType = typeof(TodoTaskList), Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_CreateTaskList(
        [Description("The task display name.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphNewTodoTaskList { DisplayName = displayName }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists.PostAsync(new TodoTaskList { DisplayName = input.DisplayName }, cancellationToken: cancellationToken)));
    });

    [Description("Update an existing Microsoft To Do task.")]
    [McpServerTool(Title = "Update Microsoft To Do task", Name = "graph_todo_update_task",
        UseStructuredContent = true, OutputSchemaType = typeof(TodoTask), Destructive = true,
        Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_UpdateTask(
        [Description("To Do list id.")] string listId,
        [Description("To Do task id.")] string taskId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Updated task title.")] string? title = null,
        [Description("Updated task content.")] string? content = null,
        [Description("Updated task content type.")] BodyType? contentType = null,
        [Description("Updated due date.")] DateTime? dueDateTime = null,
        [Description("Updated importance.")] Importance? importance = null,
        [Description("Updated task status.")] TodoStatus? status = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphUpdateTodoTask
        {
            Title = title, Content = content, ContentType = contentType,
            DueDateTime = dueDateTime, Importance = importance, Status = status,
        }, cancellationToken);
        var update = new TodoTask
        {
            Title = input.Title,
            Importance = input.Importance,
            Status = input.Status,
            Body = input.Content is null && input.ContentType is null ? null : new ItemBody { Content = input.Content, ContentType = input.ContentType },
            DueDateTime = DueDate(input.DueDateTime),
        };
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists[listId].Tasks[taskId].PatchAsync(update, cancellationToken: cancellationToken)));
    });

    [Description("Delete an existing Microsoft To Do task.")]
    [McpServerTool(Title = "Delete Microsoft To Do task", Name = "graph_todo_delete_task",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_DeleteTask(
        [Description("To Do list id.")] string listId,
        [Description("To Do task id to delete.")] string taskId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteTodoTask>(GraphToolSupport.ValidateId(taskId),
            ct => client.Me.Todo.Lists[listId].Tasks[taskId].DeleteAsync(cancellationToken: ct),
            "To Do task deleted.", cancellationToken, exactMatch: true));

    [Description("Rename an existing Microsoft To Do task list.")]
    [McpServerTool(Title = "Update Microsoft To Do task list", Name = "graph_todo_update_task_list",
        UseStructuredContent = true, OutputSchemaType = typeof(TodoTaskList), Destructive = true,
        Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_UpdateTaskList(
        [Description("To Do task list id.")] string listId,
        [Description("Updated task list display name.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new GraphNewTodoTaskList { DisplayName = displayName }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.Todo.Lists[listId].PatchAsync(new TodoTaskList { DisplayName = input.DisplayName }, cancellationToken: cancellationToken)));
    });

    [Description("Delete an existing Microsoft To Do task list and its tasks.")]
    [McpServerTool(Title = "Delete Microsoft To Do task list", Name = "graph_todo_delete_task_list",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTodo_DeleteTaskList(
        [Description("To Do task list id to delete.")] string listId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteTodoTaskList>(GraphToolSupport.ValidateId(listId),
            ct => client.Me.Todo.Lists[listId].DeleteAsync(cancellationToken: ct),
            "To Do task list deleted.", cancellationToken, exactMatch: true));

    private static string[] ReadLinkedResources(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            if (JsonSerializer.Deserialize<string[]>(value) is { } links && links.All(link => !string.IsNullOrWhiteSpace(link)))
                return links;
        }
        catch (JsonException) { }
        throw new ValidationException("Linked resources must be a JSON array of URL strings.");
    }

    private static DateTimeTimeZone? DueDate(DateTime? value) => value is null ? null : new()
    {
        DateTime = value.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), TimeZone = "UTC",
    };

    [Description("Please fill in the To Do task details")]
    public sealed class GraphNewTodoTask
    {
        [Required, JsonPropertyName("title"), Description("The task title.")] public string Title { get; set; } = default!;
        [Required, JsonPropertyName("content"), Description("The task content.")] public string Content { get; set; } = default!;
        [Required, JsonPropertyName("contentType"), Description("The task content type.")] public BodyType ContentType { get; set; }
        [JsonPropertyName("dueDateTime"), Description("The due date (YYYY-MM-DD).")] public DateTime? DueDateTime { get; set; }
        [JsonPropertyName("importance"), Description("Importance (low, normal, high).")] public Importance? Importance { get; set; }
        [JsonPropertyName("linkedResources"), Description("Linked resource URLs as a JSON array of strings.")] public string? LinkedResources { get; set; }
    }

    [Description("Please fill in the Microsoft To Do task fields to update.")]
    public sealed class GraphUpdateTodoTask
    {
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("content")] public string? Content { get; set; }
        [JsonPropertyName("contentType")] public BodyType? ContentType { get; set; }
        [JsonPropertyName("dueDateTime")] public DateTime? DueDateTime { get; set; }
        [JsonPropertyName("importance")] public Importance? Importance { get; set; }
        [JsonPropertyName("status")] public TodoStatus? Status { get; set; }
    }

    [Description("Please fill in the To Do task list details")]
    public sealed class GraphNewTodoTaskList
    {
        [Required, JsonPropertyName("displayName"), Description("The task display name.")]
        public string DisplayName { get; set; } = default!;
    }

    [Description("Please confirm the To Do task id to delete: {0}")]
    public sealed class GraphDeleteTodoTask : IHasName
    {
        [Required] public string Name { get; set; } = default!;
    }

    [Description("Please confirm the To Do task list id to delete: {0}")]
    public sealed class GraphDeleteTodoTaskList : IHasName
    {
        [Required] public string Name { get; set; } = default!;
    }
}

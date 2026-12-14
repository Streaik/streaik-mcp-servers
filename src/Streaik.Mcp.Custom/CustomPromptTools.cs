using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;

namespace Streaik.Mcp.Custom;

internal static class CustomPromptTools
{
    private static string Name(CustomPrompt prompt) => prompt.Template.Name;
    private static string ArgName(PromptArgument argument) => argument.Name;
    private static CustomPrompt Find(CustomDefinition definition, string promptName) => Get(definition.Prompts, promptName, Name, "Prompt");

    [McpServerTool(Name = "list_custom_mcp_prompts", ReadOnly = true, OpenWorld = false), Description("List prompt metadata and arguments for an MCP you own.")]
    public static Task<CallToolResult> List(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct) =>
        Read(request, id, definition => definition.Prompts.Select(prompt => prompt.Template).ToArray(), ct);

    [McpServerTool(Name = "get_custom_mcp_prompt", ReadOnly = true, OpenWorld = false), Description("Get one prompt's body and metadata by name.")]
    public static Task<CallToolResult> GetPrompt(RequestContext<CallToolRequestParams> request, string id, string promptName, CancellationToken ct) =>
        Read(request, id, definition => Find(definition, promptName), ct);

    [McpServerTool(Name = "add_custom_mcp_prompt", Destructive = false, OpenWorld = false), Description("Add a named prompt. Reference named arguments in the body with braces, e.g. {topic}, then add those arguments with the argument tool.")]
    public static Task<CallToolResult> AddPrompt(RequestContext<CallToolRequestParams> request, string id, string promptName, string body,
        CancellationToken ct, string? title = null, string? description = null) => Change(request, id, "Review the new prompt.", definition =>
        definition with { Prompts = Add(definition.Prompts, new(RequiredText(body), new()
        {
            Name = RequiredText(promptName), Title = Text(title), Description = Text(description),
        }), Name, "Prompt") }, ct, new("promptName", promptName), new("body", body, MaxLength: CustomDefinition.MaxBytes),
            new("title", title), new("description", description));

    [McpServerTool(Name = "update_custom_mcp_prompt", Destructive = true, OpenWorld = false), Description("Update a prompt's body, title or description without changing its arguments. An empty title or description clears it.")]
    public static Task<CallToolResult> UpdatePrompt(RequestContext<CallToolRequestParams> request, string id, string promptName,
        CancellationToken ct, string? body = null, string? title = null, string? description = null) => Change(request, id, "Review the prompt changes.", definition =>
    {
        RequireChanges(body, title, description);
        return definition with { Prompts = Update(definition.Prompts, promptName, Name, "Prompt", prompt => new(
            body is null ? prompt.Prompt : RequiredText(body), CopyPrompt(prompt.Template, prompt.Template.Arguments, title, description))) };
    }, ct, new("promptName", promptName), new("body", body, MaxLength: CustomDefinition.MaxBytes),
        new("title", title), new("description", description));

    [McpServerTool(Name = "remove_custom_mcp_prompt", Destructive = true, OpenWorld = false), Description("Remove one prompt and all its arguments.")]
    public static Task<CallToolResult> RemovePrompt(RequestContext<CallToolRequestParams> request, string id, string promptName, CancellationToken ct) =>
        Change(request, id, "Confirm removal of the prompt and its arguments.",
            definition => definition with { Prompts = Remove(definition.Prompts, promptName, Name, "Prompt") }, ct, new ReviewField("promptName", promptName));

    [McpServerTool(Name = "list_custom_mcp_prompt_arguments", ReadOnly = true, OpenWorld = false), Description("List a prompt's arguments.")]
    public static Task<CallToolResult> ListArguments(RequestContext<CallToolRequestParams> request, string id, string promptName, CancellationToken ct) =>
        Read(request, id, definition => Find(definition, promptName).Template.Arguments?.ToArray() ?? [], ct);

    [McpServerTool(Name = "get_custom_mcp_prompt_argument", ReadOnly = true, OpenWorld = false), Description("Get one argument by prompt name and argument name.")]
    public static Task<CallToolResult> GetArgument(RequestContext<CallToolRequestParams> request, string id, string promptName, string argumentName, CancellationToken ct) =>
        Read(request, id, definition => Get(Find(definition, promptName).Template.Arguments ?? [], argumentName, ArgName, "Prompt argument"), ct);

    [McpServerTool(Name = "add_custom_mcp_prompt_argument", Destructive = false, OpenWorld = false), Description("Add an argument using letters, digits, underscores or hyphens in its name.")]
    public static Task<CallToolResult> AddArgument(RequestContext<CallToolRequestParams> request, string id, string promptName, string argumentName,
        CancellationToken ct, string? title = null, string? description = null, bool required = false) =>
        ChangeArguments(request, id, promptName, argumentName, "Review the new prompt argument.", args =>
        {
            if (!Regex.IsMatch(argumentName, @"\A[A-Za-z0-9_-]+\z")) throw new ArgumentException("Invalid prompt argument name.");
            return Add(args, new() { Name = argumentName, Title = Text(title), Description = Text(description), Required = required }, ArgName, "Prompt argument");
        }, ct, new("title", title), new("description", description), new("required", required));

    [McpServerTool(Name = "update_custom_mcp_prompt_argument", Destructive = true, OpenWorld = false), Description("Update an argument's title, description or required flag. Omitted values are unchanged.")]
    public static Task<CallToolResult> UpdateArgument(RequestContext<CallToolRequestParams> request, string id, string promptName, string argumentName,
        CancellationToken ct, string? title = null, string? description = null, bool? required = null) =>
        ChangeArguments(request, id, promptName, argumentName, "Review the prompt argument changes.", args =>
        {
            RequireChanges(title, description, required);
            return Update(args, argumentName, ArgName, "Prompt argument", argument => new()
            {
                Name = argument.Name, Title = Text(title, argument.Title), Description = Text(description, argument.Description),
                Required = required ?? argument.Required,
            });
        }, ct, new("title", title), new("description", description), new("required", required));

    [McpServerTool(Name = "remove_custom_mcp_prompt_argument", Destructive = true, OpenWorld = false), Description("Remove one argument. Use the prompt update tool separately to remove its placeholder from the body.")]
    public static Task<CallToolResult> RemoveArgument(RequestContext<CallToolRequestParams> request, string id, string promptName, string argumentName, CancellationToken ct) =>
        ChangeArguments(request, id, promptName, argumentName, "Confirm removal of the prompt argument.",
            args => Remove(args, argumentName, ArgName, "Prompt argument"), ct);

    private static Task<CallToolResult> ChangeArguments(RequestContext<CallToolRequestParams> request, string id, string promptName,
        string argumentName, string message, Func<PromptArgument[], PromptArgument[]> change, CancellationToken ct, params ReviewField[] fields) =>
        Change(request, id, message, definition => definition with { Prompts = Update(definition.Prompts, promptName, Name, "Prompt", prompt =>
            prompt with { Template = CopyPrompt(prompt.Template, change(prompt.Template.Arguments?.ToArray() ?? [])) }) },
            ct, [new("promptName", promptName), new("argumentName", argumentName), .. fields]);

    private static Prompt CopyPrompt(Prompt source, IList<PromptArgument>? arguments, string? title = null, string? description = null) => new()
    {
        Name = source.Name, Title = Text(title, source.Title), Description = Text(description, source.Description),
        Arguments = arguments, Icons = source.Icons, Meta = source.Meta,
    };
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Anthropic.Agents;

internal static partial class AnthropicAgents
{
    [Description("Add or replace a custom tool on an Anthropic Managed Agent. Supply the input schema via fileUrl so elicitation stays a normal form instead of raw JSON.")]
    [McpServerTool(
        Title = "Add custom tool to Anthropic Agent",
        Name = "anthropic_agents_add_custom_tool",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static Task<CallToolResult> AnthropicAgents_AddCustomToolToAgent(
        [Description("Agent ID.")] string agentId,
        [Description("Unique custom tool name.")] string toolName,
        [Description("Custom tool description.")] string description,
        [Description("URL of the JSON Schema file for the custom tool input. SharePoint and OneDrive URLs are supported through the default downloader.")] string fileUrl,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var typed = requestContext.Review(new AnthropicAgentCustomToolMutationRequest
        {
            AgentId = agentId,
            ToolName = toolName,
            Description = description,
            FileUrl = fileUrl,

        }, ct);

        if (string.IsNullOrWhiteSpace(typed.AgentId))
            throw new ValidationException("agentId is required.");

        if (string.IsNullOrWhiteSpace(typed.ToolName))
            throw new ValidationException("toolName is required.");

        if (string.IsNullOrWhiteSpace(typed.Description))
            throw new ValidationException("description is required.");

        if (string.IsNullOrWhiteSpace(typed.FileUrl))
            throw new ValidationException("fileUrl is required.");

        var inputSchema = await LoadCustomToolInputSchemaAsync(serviceProvider, typed.FileUrl, ct);

        var current = await GetAgentAsync(serviceProvider, typed.AgentId,  ct);
        var tools = AnthropicManagedAgentsHttp.CloneArray(current["tools"]);

        RemoveCustomTool(tools, typed.ToolName);
        tools.Add(new JsonObject
        {
            ["type"] = CustomToolType,
            ["name"] = typed.ToolName,
            ["description"] = typed.Description,
            ["input_schema"] = inputSchema
        });

        var body = CreateVersionedUpdateBody(current);
        body["tools"] = tools;

        return await UpdateAgentAsync(serviceProvider, typed.AgentId,  body, ct);
    }, cancellationToken);

    [Description("Remove a custom tool from an Anthropic Managed Agent after explicit typed confirmation.")]
    [McpServerTool(
        Title = "Remove custom tool from Anthropic Agent",
        Name = "anthropic_agents_remove_custom_tool",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = true)]
    public static Task<CallToolResult> AnthropicAgents_RemoveCustomToolFromAgent(
        [Description("Agent ID.")] string agentId,
        [Description("Custom tool name to remove.")] string toolName,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var expected = $"{agentId}:{toolName}";
        requestContext.ConfirmTarget(expected, ct);

        var current = await GetAgentAsync(serviceProvider, agentId,  ct);
        var tools = AnthropicManagedAgentsHttp.CloneArray(current["tools"]);

        if (!RemoveCustomTool(tools, toolName))
            throw new ValidationException($"Custom tool '{toolName}' was not found on agent '{agentId}'.");

        var body = CreateVersionedUpdateBody(current);
        body["tools"] = tools;

        return await UpdateAgentAsync(serviceProvider, agentId,  body, ct);
    }, cancellationToken);
}

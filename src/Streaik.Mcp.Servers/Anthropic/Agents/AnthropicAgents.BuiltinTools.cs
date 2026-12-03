using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Anthropic.Agents;

internal static partial class AnthropicAgents
{
    [Description("Add or replace a built-in agent tool configuration on an Anthropic Managed Agent using flat primitive fields.")]
    [McpServerTool(
        Title = "Add built-in tool to Anthropic Agent",
        Name = "anthropic_agents_add_builtin_tool",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static Task<CallToolResult> AnthropicAgents_AddBuiltinToolToAgent(
        [Description("Agent ID.")] string agentId,
        [Description("Built-in tool name. Allowed values: bash, edit, read, write, glob, grep, web_fetch, web_search.")] string toolName,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional enabled flag override.")] bool? enabled = null,
        [Description("Optional permission policy. Allowed values: always_allow or always_ask.")] string? permissionPolicy = null,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var typed = requestContext.Review(new AnthropicAgentBuiltinToolMutationRequest
        {
            AgentId = agentId,
            ToolName = toolName,
            Enabled = enabled,
            PermissionPolicy = permissionPolicy,

        }, ct);

        if (string.IsNullOrWhiteSpace(typed.AgentId))
            throw new ValidationException("agentId is required.");

        ValidateBuiltinToolName(typed.ToolName);
        if (!string.IsNullOrWhiteSpace(typed.PermissionPolicy))
            AnthropicManagedAgentsHttp.ValidatePermissionPolicy(typed.PermissionPolicy);

        var current = await GetAgentAsync(serviceProvider, typed.AgentId, ct);
        var tools = AnthropicManagedAgentsHttp.CloneArray(current["tools"]);
        var toolset = EnsureAgentToolset(tools);
        var configs = EnsureConfigsArray(toolset);

        RemoveBuiltinToolConfig(configs, typed.ToolName);

        var config = new JsonObject
        {
            ["name"] = typed.ToolName
        };

        if (typed.Enabled.HasValue)
            config["enabled"] = typed.Enabled.Value;

        if (!string.IsNullOrWhiteSpace(typed.PermissionPolicy))
            config["permission_policy"] = AnthropicManagedAgentsHttp.BuildPermissionPolicy(typed.PermissionPolicy);

        configs.Add(config);

        var body = CreateVersionedUpdateBody(current);
        body["tools"] = tools;

        return await UpdateAgentAsync(serviceProvider, typed.AgentId, body, ct);
    }, cancellationToken);

    [Description("Remove a built-in agent tool configuration from an Anthropic Managed Agent after explicit typed confirmation.")]
    [McpServerTool(
        Title = "Remove built-in tool from Anthropic Agent",
        Name = "anthropic_agents_remove_builtin_tool",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = true)]
    public static Task<CallToolResult> AnthropicAgents_RemoveBuiltinToolFromAgent(
        [Description("Agent ID.")] string agentId,
        [Description("Built-in tool name to remove.")] string toolName,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        ValidateBuiltinToolName(toolName);

        var expected = $"{agentId}:{toolName}";
        requestContext.ConfirmTarget(expected, ct);

        var current = await GetAgentAsync(serviceProvider, agentId, ct);
        var tools = AnthropicManagedAgentsHttp.CloneArray(current["tools"]);
        var toolset = FindAgentToolset(tools)
                      ?? throw new ValidationException($"Agent '{agentId}' does not contain an {AgentToolsetType} toolset.");
        var configs = EnsureConfigsArray(toolset);

        if (!RemoveBuiltinToolConfig(configs, toolName))
            throw new ValidationException($"Built-in tool config '{toolName}' was not found on agent '{agentId}'.");

        CleanupToolsetIfEmpty(tools, toolset);

        var body = CreateVersionedUpdateBody(current);
        body["tools"] = tools;

        return await UpdateAgentAsync(serviceProvider, agentId, body, ct);
    }, cancellationToken);

    [Description("Set the default built-in tool behavior for an Anthropic Managed Agent using normal form fields instead of raw JSON.")]
    [McpServerTool(
        Title = "Set built-in tool defaults on Anthropic Agent",
        Name = "anthropic_agents_set_builtin_tool_defaults",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static Task<CallToolResult> AnthropicAgents_SetBuiltinToolDefaults(
        [Description("Agent ID.")] string agentId,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional default enabled flag for built-in tools.")] bool? enabled = null,
        [Description("Optional default permission policy. Allowed values: always_allow or always_ask.")] string? permissionPolicy = null,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var typed = requestContext.Review(new AnthropicAgentBuiltinToolsetDefaultsRequest
        {
            AgentId = agentId,
            Enabled = enabled,
            PermissionPolicy = permissionPolicy,

        }, ct);

        if (string.IsNullOrWhiteSpace(typed.AgentId))
            throw new ValidationException("agentId is required.");

        var current = await GetAgentAsync(serviceProvider, typed.AgentId, ct);
        var tools = AnthropicManagedAgentsHttp.CloneArray(current["tools"]);
        var toolset = EnsureAgentToolset(tools);

        toolset["default_config"] = BuildToolsetDefaultConfig(typed.Enabled, typed.PermissionPolicy);

        var body = CreateVersionedUpdateBody(current);
        body["tools"] = tools;

        return await UpdateAgentAsync(serviceProvider, typed.AgentId, body, ct);
    }, cancellationToken);

    [Description("Clear the default built-in tool behavior from an Anthropic Managed Agent after explicit typed confirmation.")]
    [McpServerTool(
        Title = "Clear built-in tool defaults on Anthropic Agent",
        Name = "anthropic_agents_clear_builtin_tool_defaults",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = true)]
    public static Task<CallToolResult> AnthropicAgents_ClearBuiltinToolDefaults(
        [Description("Agent ID.")] string agentId,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var expected = $"{agentId}:builtin_tool_defaults";
        requestContext.ConfirmTarget(expected, ct);

        var current = await GetAgentAsync(serviceProvider, agentId, ct);
        var tools = AnthropicManagedAgentsHttp.CloneArray(current["tools"]);
        var toolset = FindAgentToolset(tools)
                      ?? throw new ValidationException($"Agent '{agentId}' does not contain an {AgentToolsetType} toolset.");

        if (!toolset.Remove("default_config"))
            throw new ValidationException($"Agent '{agentId}' does not have built-in tool defaults configured.");

        CleanupToolsetIfEmpty(tools, toolset);

        var body = CreateVersionedUpdateBody(current);
        body["tools"] = tools;

        return await UpdateAgentAsync(serviceProvider, agentId, body, ct);
    }, cancellationToken);
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Anthropic.Agents;

internal static partial class AnthropicAgents
{
    [Description("Add or replace a skill on an Anthropic Managed Agent using flat primitive inputs.")]
    [McpServerTool(
        Title = "Add skill to Anthropic Agent",
        Name = "anthropic_agents_add_skill",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static Task<CallToolResult> AnthropicAgents_AddSkillToAgent(
        [Description("Agent ID.")] string agentId,
        [Description("Skill ID to add.")] string skillId,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Skill type. Allowed values: anthropic or custom.")] string skillType = "anthropic",
        [Description("Optional skill version.")] string? skillVersion = null,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var typed = requestContext.Review(new AnthropicAgentSkillMutationRequest
        {
            AgentId = agentId,
            SkillId = skillId,
            SkillType = skillType,
            SkillVersion = skillVersion,

        }, ct);

        if (string.IsNullOrWhiteSpace(typed.AgentId))
            throw new ValidationException("agentId is required.");

        if (string.IsNullOrWhiteSpace(typed.SkillId))
            throw new ValidationException("skillId is required.");

        ValidateSkillType(typed.SkillType);

        var current = await GetAgentAsync(serviceProvider, typed.AgentId, ct);
        var skills = AnthropicManagedAgentsHttp.CloneArray(current["skills"]);

        RemoveSkill(skills, typed.SkillId, typed.SkillType);

        var skill = new JsonObject
        {
            ["skill_id"] = typed.SkillId,
            ["type"] = typed.SkillType
        };

        if (!string.IsNullOrWhiteSpace(typed.SkillVersion))
            skill["version"] = typed.SkillVersion;

        skills.Add(skill);

        var body = CreateVersionedUpdateBody(current);
        body["skills"] = skills;

        return await UpdateAgentAsync(serviceProvider, typed.AgentId, body, ct);
    }, cancellationToken);

    [Description("Remove a skill from an Anthropic Managed Agent after explicit typed confirmation.")]
    [McpServerTool(
        Title = "Remove skill from Anthropic Agent",
        Name = "anthropic_agents_remove_skill",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = true)]
    public static Task<CallToolResult> AnthropicAgents_RemoveSkillFromAgent(
        [Description("Agent ID.")] string agentId,
        [Description("Skill ID to remove.")] string skillId,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Skill type. Allowed values: anthropic or custom.")] string skillType = "anthropic",

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        ValidateSkillType(skillType);

        var expected = $"{agentId}:{skillType}:{skillId}";
        requestContext.ConfirmTarget(expected, ct);

        var current = await GetAgentAsync(serviceProvider, agentId, ct);
        var skills = AnthropicManagedAgentsHttp.CloneArray(current["skills"]);

        if (!RemoveSkill(skills, skillId, skillType))
            throw new ValidationException($"Skill '{skillId}' with type '{skillType}' was not found on agent '{agentId}'.");

        var body = CreateVersionedUpdateBody(current);
        body["skills"] = skills;

        return await UpdateAgentAsync(serviceProvider, agentId, body, ct);
    }, cancellationToken);
}

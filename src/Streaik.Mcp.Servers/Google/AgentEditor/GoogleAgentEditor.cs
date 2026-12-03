using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Servers.Google.Agents;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Google.AgentEditor;

public static partial class GoogleAgentEditor
{
    [Description("List Google Agent JSON drafts stored in /google-agents in the user's OneDrive.")]
    [McpServerTool(Title = "List Google Agent Drafts", Name = "google_agent_editor_list", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    public static async Task<CallToolResult?> List(
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            var folders = await graph.ListAgentDraftFoldersAsync(driveId, RootFolder, cancellationToken);
            return new { root = $"/{RootFolder}", drafts = folders.Select(item => new { name = item.Name, webUrl = item.WebUrl }) };
        });

    [Description("Create a managed Google Agent draft. The draft name becomes the agent ID unless id is supplied; baseAgent defaults to antigravity-preview-09-2026. Omit model to use Google's default.")]
    [McpServerTool(Title = "Create Google Agent Draft", Name = "google_agent_editor_create", ReadOnly = false, Idempotent = false, OpenWorld = false, Destructive = false)]
    public static async Task<CallToolResult?> Create(
        string draftName,
        RequestContext<CallToolRequestParams> context,
        string? id = null,
        string? description = null,
        string? systemInstruction = null,
        string? baseAgent = null,
        string? model = null,
        long? maxTotalTokens = null,
        CancellationToken cancellationToken = default)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var name = RequireDraftName(draftName);
            if (maxTotalTokens < 1) throw new ValidationException("maxTotalTokens must be positive.");
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            if (await graph.FindAgentDraftItemAsync(driveId, DraftRoot(name), cancellationToken) is not null)
                throw new ValidationException($"Google Agent draft '{name}' already exists.");
            var document = new JsonObject();
            document["id"] = id ?? name;
            GoogleAgents.Add(document, "description", description);
            GoogleAgents.Add(document, "system_instruction", systemInstruction);
            document["base_agent"] = baseAgent ?? GoogleAgentDocument.SupportedBaseAgent;
            if (model is not null || maxTotalTokens is not null)
            {
                var config = new JsonObject { ["type"] = "antigravity" };
                GoogleAgents.Add(config, "model", model);
                if (maxTotalTokens is not null) config["max_total_tokens"] = maxTotalTokens.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                document["agent_config"] = config;
            }
            await WriteAsync(graph, driveId, name, document, cancellationToken, create: true);
            return new { success = true, draftName = name, path = DraftPath(name), document };
        });

    [Description("Read and validate a Google Agent JSON draft.")]
    [McpServerTool(Title = "Inspect Google Agent Draft", Name = "google_agent_editor_inspect", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    public static async Task<CallToolResult?> Inspect(
        string draftName,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            var document = await ReadRequiredAsync(graph, driveId, draftName, cancellationToken);
            var effectiveDocument = GoogleAgentDocument.ForDeployment(document, RequireDraftName(draftName));
            var diagnostics = GoogleAgentDocument.Validate(effectiveDocument);
            return new { draftName = RequireDraftName(draftName), valid = diagnostics.Count == 0, diagnostics, document, effectiveDocument };
        });

    [Description("Read the raw, formatted agent.json file for a Google Agent draft.")]
    [McpServerTool(Title = "Read Google Agent Draft JSON", Name = "google_agent_editor_read", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    public static async Task<CallToolResult?> Read(
        string draftName,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            var document = await ReadRequiredAsync(graph, driveId, draftName, cancellationToken);
            return document;
        });

    [Description("Update scalar fields in a Google Agent draft. Omitted values remain unchanged; clear flags remove optional values.")]
    [McpServerTool(Title = "Update Google Agent Draft", Name = "google_agent_editor_update", ReadOnly = false, Idempotent = true, OpenWorld = false, Destructive = false)]
    public static async Task<CallToolResult?> Update(
        string draftName,
        RequestContext<CallToolRequestParams> context,
        string? id = null,
        string? description = null,
        string? systemInstruction = null,
        string? baseAgent = null,
        string? model = null,
        long? maxTotalTokens = null,
        bool clearId = false,
        bool clearDescription = false,
        bool clearSystemInstruction = false,
        bool clearBaseAgent = false,
        bool clearAgentConfig = false,
        CancellationToken cancellationToken = default)
        => await WithDraftMutation(draftName, context, document =>
        {
            Set(document, "id", id, clearId);
            Set(document, "description", description, clearDescription);
            Set(document, "system_instruction", systemInstruction, clearSystemInstruction);
            Set(document, "base_agent", baseAgent, clearBaseAgent);
            if (clearAgentConfig) document.Remove("agent_config");
            else if (model is not null || maxTotalTokens is not null)
            {
                if (maxTotalTokens < 1) throw new ValidationException("maxTotalTokens must be positive.");
                var config = EnsureObject(document, "agent_config");
                config["type"] = "antigravity";
                if (model is not null) config["model"] = model;
                if (maxTotalTokens is not null) config["max_total_tokens"] = maxTotalTokens.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }, cancellationToken);

    [Description("Validate and deploy a stored Google Agent draft to the Google Agents API.")]
    [McpServerTool(Title = "Deploy Google Agent Draft", Name = "google_agent_editor_deploy", ReadOnly = false, Idempotent = false, OpenWorld = true, Destructive = false)]
    public static async Task<CallToolResult?> Deploy(
        string draftName,
        IServiceProvider services,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            var document = await ReadRequiredAsync(graph, driveId, draftName, cancellationToken);
            return await GoogleAgents.CreateValidatedAsync(services,
                GoogleAgentDocument.ForDeployment(document, RequireDraftName(draftName)), cancellationToken);
        });

    [Description("Delete a Google Agent draft from OneDrive after explicit typed confirmation. This does not delete a deployed Google Agent.")]
    [McpServerTool(Title = "Delete Google Agent Draft", Name = "google_agent_editor_delete", ReadOnly = false, Idempotent = true, OpenWorld = false, Destructive = true)]
    public static async Task<CallToolResult?> Delete(
        string draftName,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var name = RequireDraftName(draftName);
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            _ = await ReadRequiredAsync(graph, driveId, name, cancellationToken);
            await graph.DeleteAgentDraftAsync(driveId, DraftRoot(name), cancellationToken);
            return new { success = true, draftName = name };
        });

    private static async Task<CallToolResult?> WithDraftMutation(
        string draftName,
        RequestContext<CallToolRequestParams> context,
        Action<JsonObject> mutation,
        CancellationToken cancellationToken)
        => await AgentToolSupport.Json(async () =>
        {
            var graph = context.Services!.GetRequiredService<DelegatedFiles>();
            var driveId = await graph.GetAgentDraftDriveAsync(cancellationToken);
            return await MutateAsync(graph, driveId, draftName, mutation, cancellationToken);
        });

    private static void Set(JsonObject document, string field, string? value, bool clear)
    {
        if (clear && value is not null) throw new ValidationException($"{field} and its clear flag cannot be used together.");
        if (clear) document.Remove(field);
        else if (value is not null) document[field] = value;
    }
}

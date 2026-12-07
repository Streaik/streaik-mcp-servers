using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;
using static Streaik.Mcp.Custom.LegacySecurityTools;

namespace Streaik.Mcp.Custom;

// Legacy public tool descriptors from MCPhappey.Servers.SQL/Tools/ModelContextEditor*.cs.
// Plugin and arbitrary tool management are intentionally omitted.
internal static partial class LegacyContentTools
{
    [Description("Search editable (dynamic) MCP servers by name, title or description.")]
    [McpServerTool(
    Title = "Search MCP servers",
    ReadOnly = true,
    Idempotent = true,
    Destructive = false,
    OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_SearchMcpServers(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Search text used to match server name, title or description.")]
        string query,
        [Description("When true, include full server details such as prompts, resources, templates and tools.")]
        bool includeDetails = false,
        CancellationToken cancellationToken = default) =>
        ListServers(requestContext, query, includeDetails, cancellationToken);

    [Description("Clone a MCP-server.")]
    [McpServerTool(Title = "Clone a MCP-server",
        Destructive = false,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_CloneServer(
        [Description("Name of the server to clone")]
        string cloneServerName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Name of the new server")]
        string? newServerName = null,
        CancellationToken cancellationToken = default) =>
        CloneServer(requestContext, cloneServerName, newServerName, cancellationToken);

    [Description("Create a new MCP-server")]
    [McpServerTool(Title = "Create a new MCP-server",
        Destructive = false,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_CreateServer(
        [Description("Server name"), MaxLength(150), MinLength(3), RegularExpression("^[a-zA-Z0-9._-]+$")]
        string serverName,
        [Description("Clear human-readable explanation of server functionality."), MaxLength(100), MinLength(1)]
        string serverDescription,
        [Description("Human-readable title or display name for the MCP server."), MaxLength(100), MinLength(1)]
        string serverTitle,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Server instructions.")]
        string? instructions = null,
        [Description("Optional URL to the server's homepage, documentation, or project website.")]
        string? websiteUrl = null,
        [Description("Enable to exclude the MCP server from the MCP registry.")]
        bool? hidden = false,
        CancellationToken cancellationToken = default) =>
        CreateServer(requestContext, serverName, serverDescription, serverTitle, instructions, websiteUrl, hidden, cancellationToken);

    [Description("Updates a MCP-server")]
    [McpServerTool(Title = "Update an MCP-server",
        Destructive = true,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_UpdateServer(
        [Description("Name of the server")] string serverName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("New server title"), MaxLength(100), MinLength(1)]
        string? serverTitle = null,
        [Description("New description for the server"), MaxLength(100), MinLength(1)]
        string? serverDescription = null,
        [Description("New website url")]
        string? websiteUrl = null,
        [Description("Updated instructions for the server")]
        string? instructions = null,
        [Description("If the server should be hidden")]
        bool? hidden = null,
        CancellationToken cancellationToken = default) =>
        UpdateServer(requestContext, serverName, serverTitle, serverDescription, websiteUrl, instructions, hidden, cancellationToken);

    [Description("Deletes an MCP-server")]
    [McpServerTool(Title = "Delete an MCP-server",
        Destructive = true,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_DeleteServer(
        [Description("Name of the server")] string serverName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        DeleteServer(requestContext, serverName, cancellationToken);

    [Description("Adds a prompt to a MCP-server")]
    [McpServerTool(Title = "Add a prompt to an MCP-server",
        Destructive = true,
        ReadOnly = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(CustomPrompt),
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_AddPrompt(
        [Description("Name of the server")]
        string serverName,
        [Description("The name of the prompt to add")]
        string promptName,
        [Description("The prompt to add. You can use {argument} style placeholders for prompt arguments.")]
        string prompt,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional title of the prompt.")]
        string? title = null,
        [Description("Optional description of the prompt.")]
        string? description = null,
        CancellationToken cancellationToken = default) =>
        ChangePrompt(requestContext, serverName, promptName, prompt, title, description, add: true, cancellationToken);

    [Description("Updates a prompt of an MCP-server")]
    [McpServerTool(Title = "Update a prompt of an MCP-server",
        Destructive = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(CustomPrompt),
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_UpdatePrompt(
        [Description("Name of the server")] string serverName,
        [Description("Name of the prompt to update")] string promptName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("New value for the prompt property")] string? newPrompt = null,
        [Description("New value for the title property")] string? newTitle = null,
        [Description("New value for the description property")] string? newDescription = null,
        CancellationToken cancellationToken = default) =>
        ChangePrompt(requestContext, serverName, promptName, newPrompt, newTitle, newDescription, add: false, cancellationToken);

    [Description("Updates a prompt argument of an MCP-server")]
    [McpServerTool(Title = "Update a prompt argument of an MCP-server",
        Destructive = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(PromptArgument),
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_UpdatePromptArgument(
        [Description("Name of the server")] string serverName,
        [Description("Name of the prompt to update")] string promptName,
        [Description("Name of the prompt argument to update")] string promptArgumentName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("New value for the prompt required property")] bool? required = null,
        [Description("New value for the prompt description property")] string? newDescription = null,
        CancellationToken cancellationToken = default) =>
        ChangePromptArgument(requestContext, serverName, promptName, promptArgumentName, required, newDescription, cancellationToken);

    [Description("Deletes a prompt from a MCP-server")]
    [McpServerTool(Title = "Delete a prompt from an MCP-server",
        Destructive = true,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_DeletePrompt(
        [Description("Name of the server")] string serverName,
        [Description("Name of the prompt to delete")] string promptName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        DeletePrompt(requestContext, serverName, promptName, cancellationToken);

    [Description("Get a prompt from a MCP-server.")]
    [McpServerTool(
    Title = "Get a prompt",
    ReadOnly = true,
    UseStructuredContent = true,
    OutputSchemaType = typeof(CustomPrompt),
    Idempotent = true,
    Destructive = false,
    OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_GetPrompt(
        [Description("Name of the server")] string serverName,
        [Description("Name of the prompt")] string promptName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        Read(requestContext, Id(serverName), definition => FindPrompt(definition, promptName), cancellationToken);

    [Description("List prompts from a MCP-server.")]
    [McpServerTool(
        Title = "List prompts",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_ListPrompts(
        [Description("Name of the server")] string serverName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("When true, include full prompt templates and arguments.")]
        bool includeDetails = false,
        CancellationToken cancellationToken = default) =>
        ListPrompts(requestContext, serverName, includeDetails, cancellationToken);

    [Description("Adds a resource to a MCP-server")]
    [McpServerTool(
        Title = "Add a resource to an MCP-server",
        Destructive = true,
        ReadOnly = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Resource),
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_AddResource(
        [Description("Name of the server")]
        string serverName,
        [Description("The URI of the resource to add.")]
        string uri,
        [Description("The name of the resource to add.")]
        string name,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional title of the resource.")]
        string? title = null,
        [Description("Optional description of the resource.")]
        string? description = null,
        [Description("Optional mimeType. Use 'text/html;profile=mcp-app' for mcp app widget resource. Use 'application/vnd.modelcontextprotocol-registry+json' for mcp registries. Use 'application/vnd.agent+json' and 'application/vnd.agents+json' for agent and agent list resources. Use 'application/vnd.agent-skill' for skill resources. Use 'application/vnd.conversation+json' and 'application/vnd.conversations+json' for conversation and conversations list resources.")]
        string? mimeType = null,
        [Description("Optional priority of the resource. Between 0 and 1, where 1 is most important and 0 is least important.")]
        float? priority = null,
        [Description("Optional assistant audience target.")]
        bool? assistantAudience = true,
        [Description("Optional user audience target.")]
        bool? userAudience = null,
        CancellationToken cancellationToken = default) =>
        ChangeResource(requestContext, serverName, name, uri, title, description, mimeType, priority, assistantAudience, userAudience, add: true, cancellationToken);

    [Description("Updates a resource of a MCP-server")]
    [McpServerTool(
        Title = "Update a resource of an MCP-server",
        Destructive = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Resource),
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_UpdateResource(
        [Description("Name of the server")] string serverName,
        [Description("Name of the resource to update")] string resourceName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("New value for the uri property")] string? newUri = null,
        [Description("New value for the title property")] string? newTitle = null,
        [Description("New value for the description property")] string? newDescription = null,
        [Description("Optional mimeType.")]
        string? mimeType = null,
        [Description("New value for the priority of the resource. Between 0 and 1, where 1 is most important and 0 is least important.")]
        float? priority = null,
        [Description("New value for the assistant audience target.")]
        bool? assistantAudience = true,
        [Description("New value for the user audience target.")]
        bool? userAudience = null,
        CancellationToken cancellationToken = default) =>
        ChangeResource(requestContext, serverName, resourceName, newUri, newTitle, newDescription, mimeType, priority, assistantAudience, userAudience, add: false, cancellationToken);

    [Description("Deletes a resource from a MCP-server")]
    [McpServerTool(Title = "Delete a resource from an MCP-server",
        Destructive = true,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_DeleteResource(
        [Description("Name of the server")] string serverName,
        [Description("Name of the resource to delete")] string resourceName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        DeleteResource(requestContext, serverName, resourceName, template: false, cancellationToken);

    [Description("Get a resource from a MCP-server.")]
    [McpServerTool(
        Title = "Get a resource",
        ReadOnly = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Resource),
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_GetResource(
        [Description("Name of the server")] string serverName,
        [Description("Name of the resource")] string resourceName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        Read(requestContext, Id(serverName), d => Find(d.Resources, resourceName, r => r.Name, "Resource"), cancellationToken);

    [Description("List all resources of a MCP-server.")]
    [McpServerTool(
        Title = "List resources",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_ListResources(
        [Description("Name of the server")] string serverName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        Read(requestContext, Id(serverName), d => new { server = Id(serverName), resources = d.Resources.OrderBy(r => r.Name) }, cancellationToken);

    [Description("Adds a resource template to a MCP-server")]
    [McpServerTool(
        Title = "Add a resource template to an MCP-server",
        Destructive = true,
        ReadOnly = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ResourceTemplate),
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_AddResourceTemplate(
        [Description("Name of the server")]
        string serverName,
        [Description("The URI template of the resource template to add.")]
        string uriTemplate,
        [Description("The name of the resource template to add.")]
        string name,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional title of the resource template.")]
        string? title = null,
        [Description("Optional description of the resource template.")]
        string? description = null,
        [Description("Optional priority of the resource. Between 0 and 1, where 1 is most important and 0 is least important.")]
        float? priority = null,
        [Description("Optional assistant audience target.")]
        bool? assistantAudience = true,
        [Description("Optional user audience target.")]
        bool? userAudience = null,
        CancellationToken cancellationToken = default) =>
        ChangeTemplate(requestContext, serverName, name, uriTemplate, title, description, priority, assistantAudience, userAudience, add: true, cancellationToken);

    [Description("Updates a resource template of a MCP-server")]
    [McpServerTool(
        Title = "Update a resource template of an MCP-server",
        Destructive = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ResourceTemplate),
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_UpdateResourceTemplate(
        [Description("Name of the server")] string serverName,
        [Description("Name of the resource template to update")] string resourceTemplateName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("New value for the uri template property")] string? newUriTemplate = null,
        [Description("New value for the title property")] string? newTitle = null,
        [Description("New value for the description property")] string? newDescription = null,
        [Description("New value for the priority of the resource template. Between 0 and 1, where 1 is most important and 0 is least important.")]
        float? priority = null,
        [Description("New value for the assistant audience target.")]
        bool? assistantAudience = true,
        [Description("New value for the user audience target.")]
        bool? userAudience = null,
        CancellationToken cancellationToken = default) =>
        ChangeTemplate(requestContext, serverName, resourceTemplateName, newUriTemplate, newTitle, newDescription, priority, assistantAudience, userAudience, add: false, cancellationToken);

    [Description("Deletes a resource template from a MCP-server")]
    [McpServerTool(Title = "Delete a resource template from an MCP-server",
        Destructive = true,
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_DeleteResourceTemplate(
        [Description("Name of the server")] string serverName,
        [Description("Name of the resource template to delete")] string resourceTemplateName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        DeleteResource(requestContext, serverName, resourceTemplateName, template: true, cancellationToken);

    [Description("Get a resource template from a MCP-server.")]
    [McpServerTool(
        Title = "Get a resource template",
        ReadOnly = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ResourceTemplate),
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_GetResourceTemplate(
        [Description("Name of the server")] string serverName,
        [Description("Name of the resource template")] string resourceTemplateName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        Read(requestContext, Id(serverName), d => Find(d.ResourceTemplates, resourceTemplateName, t => t.Name, "Resource template"), cancellationToken);

    [Description("List all resource templates of a MCP-server.")]
    [McpServerTool(
        Title = "List resource templates",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_ListResourceTemplates(
        [Description("Name of the server")] string serverName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        Read(requestContext, Id(serverName), d => new { server = Id(serverName), resourceTemplates = d.ResourceTemplates.OrderBy(t => t.Name) }, cancellationToken);

    [Description("Get aggregated statistics for all user-managed dynamic MCP servers.")]
    [McpServerTool(
        Title = "Get dynamic MCP server statistics",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_GetDynamicServerStatistics(
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        DynamicStats(requestContext, cancellationToken);

    [Description("Get aggregated statistics for all static MCP servers.")]
    [McpServerTool(
        Title = "Get static MCP server statistics",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_GetStaticServerStatistics(
        RequestContext<CallToolRequestParams> requestContext) =>
        StaticStats(requestContext);

    [Description("List user-managed dynamic MCP servers that the current user can edit.")]
    [McpServerTool(
        Title = "List editable MCP servers",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false)]
    public static Task<CallToolResult> ModelContextEditor_ListMcpServers(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("When true, include full server details such as prompts, resources, templates and tools.")]
        bool includeDetails = false,
        CancellationToken cancellationToken = default) =>
        ListServers(requestContext, null, includeDetails, cancellationToken);
}

using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;

namespace Streaik.Mcp.Custom;

internal static class CustomResourceTools
{
    private static string Uri(Resource resource) => resource.Uri;
    private static string TemplateUri(ResourceTemplate template) => template.UriTemplate;

    [McpServerTool(Name = "list_custom_mcp_resources", ReadOnly = true, OpenWorld = false), Description("List configured HTTPS resources for an MCP you own. Does not fetch their content.")]
    public static Task<CallToolResult> ListResources(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct) =>
        Read(request, id, definition => definition.Resources, ct);

    [McpServerTool(Name = "get_custom_mcp_resource", ReadOnly = true, OpenWorld = false), Description("Get configured resource metadata by exact HTTPS URL without fetching it.")]
    public static Task<CallToolResult> GetResource(RequestContext<CallToolRequestParams> request, string id, string uri, CancellationToken ct) =>
        Read(request, id, definition => Get(definition.Resources, uri, Uri, "Resource"), ct);

    [McpServerTool(Name = "add_custom_mcp_resource", Destructive = false, OpenWorld = false), Description("List an HTTPS resource on your custom MCP. This only edits metadata and does not fetch the URL.")]
    public static Task<CallToolResult> AddResource(RequestContext<CallToolRequestParams> request, string id, string uri, string name,
        CancellationToken ct, string? title = null, string? description = null, string? mimeType = null) =>
        Change(request, id, "Review the new HTTPS resource.", definition => definition with { Resources = Add(definition.Resources, new()
        {
            Uri = uri, Name = name, Title = Text(title), Description = Text(description), MimeType = Text(mimeType),
        }, Uri, "Resource") }, ct, new("uri", uri), new("name", name), new("title", title), new("description", description), new("mimeType", mimeType));

    [McpServerTool(Name = "update_custom_mcp_resource", Destructive = true, OpenWorld = false), Description("Update a resource's URL or metadata. An empty title, description or MIME type clears it.")]
    public static Task<CallToolResult> UpdateResource(RequestContext<CallToolRequestParams> request, string id, string uri, CancellationToken ct,
        string? newUri = null, string? name = null, string? title = null, string? description = null, string? mimeType = null) =>
        Change(request, id, "Review the resource changes.", definition =>
        {
            RequireChanges(newUri, name, title, description, mimeType);
            return definition with { Resources = Update(definition.Resources, uri, Uri, "Resource", resource => new()
            {
                Uri = newUri ?? resource.Uri, Name = name ?? resource.Name, Title = Text(title, resource.Title),
                Description = Text(description, resource.Description), MimeType = Text(mimeType, resource.MimeType),
                Size = resource.Size, Annotations = resource.Annotations, Icons = resource.Icons, Meta = resource.Meta,
            }) };
        }, ct, new("uri", uri), new("newUri", newUri), new("name", name), new("title", title), new("description", description), new("mimeType", mimeType));

    [McpServerTool(Name = "remove_custom_mcp_resource", Destructive = true, OpenWorld = false), Description("Remove one resource from the custom MCP listing by exact URL. Does not delete the upstream file.")]
    public static Task<CallToolResult> RemoveResource(RequestContext<CallToolRequestParams> request, string id, string uri, CancellationToken ct) =>
        Change(request, id, "Confirm removal of the resource from this MCP's listing.",
            definition => definition with { Resources = Remove(definition.Resources, uri, Uri, "Resource") }, ct, new ReviewField("uri", uri));

    [McpServerTool(Name = "list_custom_mcp_resource_templates", ReadOnly = true, OpenWorld = false), Description("List configured HTTPS resource templates for an MCP you own.")]
    public static Task<CallToolResult> ListTemplates(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct) =>
        Read(request, id, definition => definition.ResourceTemplates, ct);

    [McpServerTool(Name = "get_custom_mcp_resource_template", ReadOnly = true, OpenWorld = false), Description("Get configured metadata by exact URI template.")]
    public static Task<CallToolResult> GetTemplate(RequestContext<CallToolRequestParams> request, string id, string uriTemplate, CancellationToken ct) =>
        Read(request, id, definition => Get(definition.ResourceTemplates, uriTemplate, TemplateUri, "Resource template"), ct);

    [McpServerTool(Name = "add_custom_mcp_resource_template", Destructive = false, OpenWorld = false), Description("Add an HTTPS template with a fixed host and variables in the path or query string.")]
    public static Task<CallToolResult> AddTemplate(RequestContext<CallToolRequestParams> request, string id, string uriTemplate, string name,
        CancellationToken ct, string? title = null, string? description = null, string? mimeType = null) =>
        Change(request, id, "Review the new HTTPS resource template.", definition => definition with { ResourceTemplates = Add(definition.ResourceTemplates, new()
        {
            UriTemplate = uriTemplate, Name = name, Title = Text(title), Description = Text(description), MimeType = Text(mimeType),
        }, TemplateUri, "Resource template") }, ct, new("uriTemplate", uriTemplate), new("name", name), new("title", title), new("description", description), new("mimeType", mimeType));

    [McpServerTool(Name = "update_custom_mcp_resource_template", Destructive = true, OpenWorld = false), Description("Update a template's URI or metadata. An empty title, description or MIME type clears it.")]
    public static Task<CallToolResult> UpdateTemplate(RequestContext<CallToolRequestParams> request, string id, string uriTemplate, CancellationToken ct,
        string? newUriTemplate = null, string? name = null, string? title = null, string? description = null, string? mimeType = null) =>
        Change(request, id, "Review the resource template changes.", definition =>
        {
            RequireChanges(newUriTemplate, name, title, description, mimeType);
            return definition with { ResourceTemplates = Update(definition.ResourceTemplates, uriTemplate, TemplateUri, "Resource template", template => new()
            {
                UriTemplate = newUriTemplate ?? template.UriTemplate, Name = name ?? template.Name, Title = Text(title, template.Title),
                Description = Text(description, template.Description), MimeType = Text(mimeType, template.MimeType),
                Annotations = template.Annotations, Icons = template.Icons, Meta = template.Meta,
            }) };
        }, ct, new("uriTemplate", uriTemplate), new("newUriTemplate", newUriTemplate), new("name", name), new("title", title), new("description", description), new("mimeType", mimeType));

    [McpServerTool(Name = "remove_custom_mcp_resource_template", Destructive = true, OpenWorld = false), Description("Remove one resource template by exact URI template.")]
    public static Task<CallToolResult> RemoveTemplate(RequestContext<CallToolRequestParams> request, string id, string uriTemplate, CancellationToken ct) =>
        Change(request, id, "Confirm removal of the resource template.", definition => definition with
        { ResourceTemplates = Remove(definition.ResourceTemplates, uriTemplate, TemplateUri, "Resource template") }, ct, new ReviewField("uriTemplate", uriTemplate));
}

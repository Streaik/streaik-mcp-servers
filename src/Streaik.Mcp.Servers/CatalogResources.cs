using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers;

internal sealed class CatalogResources
{
    private readonly ListResourcesResult resources;
    private readonly ListResourceTemplatesResult templates;
    private readonly McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> read;

    internal CatalogResources(McpCatalog.Entry entry, McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> read)
    {
        this.read = read;
        resources = entry.Capabilities.Deserialize<ListResourcesResult>(McpJsonUtilities.DefaultOptions)!;
        templates = entry.Capabilities.Deserialize<ListResourceTemplatesResult>(McpJsonUtilities.DefaultOptions)!;
        resources.Resources = resources.Resources.OrderByDescending(resource => resource.Annotations?.Priority).ToArray();
        templates.ResourceTemplates = templates.ResourceTemplates.OrderByDescending(template => template.Annotations?.Priority).ToArray();
        var icons = entry.CreateServerInfo().Icons;
        foreach (var resource in resources.Resources)
            if (resource.Icons is not { Count: > 0 }) resource.Icons = icons;
        foreach (var template in templates.ResourceTemplates)
            if (template.Icons is not { Count: > 0 }) template.Icons = icons;
    }

    internal void Configure(McpServerHandlers handlers)
    {
        handlers.ListResourcesHandler = (_, _) => ValueTask.FromResult(resources);
        handlers.ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(templates);
        handlers.ReadResourceHandler = read;
    }

    internal bool Advertises(string uri) => resources.Resources.Any(resource => resource.Uri == uri) ||
        templates.ResourceTemplates.Any(template => template.UriTemplate == uri);
}

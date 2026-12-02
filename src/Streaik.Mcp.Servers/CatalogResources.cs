using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers;

internal sealed class CatalogResources(McpCatalog.Entry entry, McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> read)
{
    private readonly ListResourcesResult resources = entry.Capabilities.Deserialize<ListResourcesResult>(McpJsonUtilities.DefaultOptions)!;
    private readonly ListResourceTemplatesResult templates = entry.Capabilities.Deserialize<ListResourceTemplatesResult>(McpJsonUtilities.DefaultOptions)!;

    internal void Configure(McpServerHandlers handlers)
    {
        handlers.ListResourcesHandler = (_, _) => ValueTask.FromResult(resources);
        handlers.ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(templates);
        handlers.ReadResourceHandler = read;
    }
}

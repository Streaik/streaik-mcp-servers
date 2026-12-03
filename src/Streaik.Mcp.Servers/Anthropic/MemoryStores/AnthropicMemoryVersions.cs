using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Anthropic.MemoryStores;

internal static partial class AnthropicMemoryVersions
{
    [Description("Redact an Anthropic memory version. Only memory store owners can redact versions.")]
    [McpServerTool(Title = "Redact Anthropic Memory Version", Name = "anthropic_memory_versions_redact", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> AnthropicMemoryVersions_Redact(
        [Description("Memory store ID.")] string memoryStoreId,
        [Description("Memory version ID.")] string memoryVersionId,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,

        CancellationToken cancellationToken = default)
        => AnthropicToolSupport.RunJson(async ct =>
    {
        var normalizedMemoryStoreId = AnthropicMemoryStores.NormalizeMemoryStoreId(memoryStoreId);
        var normalizedMemoryVersionId = AnthropicMemoryStores.NormalizeId(memoryVersionId, "memoryVersionId");
        requestContext.ConfirmTarget($"{normalizedMemoryStoreId}:{normalizedMemoryVersionId}", ct);
        await AnthropicMemoryStores.GetOwnerMemoryStoreAsync(serviceProvider, normalizedMemoryStoreId,  ct);

        return await AnthropicManagedAgentsHttp.SendAsync(
            serviceProvider,
            HttpMethod.Post,
            $"{AnthropicMemoryStores.BaseUrl}/{Uri.EscapeDataString(normalizedMemoryStoreId)}/memory_versions/{Uri.EscapeDataString(normalizedMemoryVersionId)}/redact",
            null,

            ct);
    }, cancellationToken);
}

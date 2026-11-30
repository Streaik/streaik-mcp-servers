using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Telemetry;

namespace Streaik.Mcp.Servers;

internal static class McpUsage
{
    internal sealed record EndpointPath(string Value);

    internal static Task RecordAsync(IServiceProvider services, string provider, string model, object? usage)
    {
        if (usage is null || services.GetService<UsageRecorder>() is not { } recorder ||
            services.GetService<IHttpContextAccessor>()?.HttpContext is not { } context ||
            context.GetEndpoint()?.Metadata.GetMetadata<EndpointPath>() is not { } endpoint)
            return Task.CompletedTask;
        var json = UsagePayload.Serialize(usage, JsonSerializerOptions.Web);
        return recorder.RecordAsync(context.User, endpoint.Value, provider, model, json);
    }
}

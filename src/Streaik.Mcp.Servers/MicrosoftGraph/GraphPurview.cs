using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphPurview
{
    internal static async Task<CallToolResult> WriteAsync(RequestContext<CallToolRequestParams> context,
        HttpMethod method, string path, object body, string success, CancellationToken ct)
    {
        using var response = await SendAsync(context, method, path, body, ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            return GraphToolSupport.Text(success);
        return new() { StructuredContent = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct) };
    }

    internal static async Task DeleteAsync(RequestContext<CallToolRequestParams> context, string path, CancellationToken ct)
    {
        using var response = await SendAsync(context, HttpMethod.Delete, path, null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<HttpResponseMessage> SendAsync(RequestContext<CallToolRequestParams> context,
        HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var client = await context.Services!.GetRequiredService<GraphToolSession>().GetHttpAsync(ct);
        using var request = new HttpRequestMessage(method, MicrosoftGraphTools.Origin + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, ct);
    }
}

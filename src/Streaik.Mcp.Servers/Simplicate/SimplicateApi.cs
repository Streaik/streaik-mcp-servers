using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Servers.Simplicate;

internal sealed class SimplicateApi(IHttpClientFactory clients, IHttpContextAccessor accessor, SimplicateOptions options)
{
    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, JsonObject? body, CancellationToken ct)
    {
        if (uri.Scheme != "https" || uri.IdnHost != options.Api.IdnHost || !uri.IsDefaultPort ||
            !uri.AbsolutePath.StartsWith(options.Api.AbsolutePath, StringComparison.Ordinal) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new McpException("The Simplicate API URL is outside the configured organization.");
        var credentials = accessor.HttpContext?.Items[SimplicateHosting.AccessKey] as SimplicateCredentials
            ?? throw new McpException("Valid Simplicate credentials are required.");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(SimplicateCredentials.KeyHeader, credentials.Key);
        request.Headers.Add(SimplicateCredentials.SecretHeader, credentials.Secret);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var client = clients.CreateClient(SimplicateHosting.RestClient);
        var response = await client.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new McpException($"Simplicate returned HTTP {(int)response.StatusCode}.");
    }

    internal async Task<T?> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, options.Url(path), null, ct);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }

    internal Task<SimplicateItemData<T>?> ItemAsync<T>(string path, CancellationToken ct) => GetAsync<SimplicateItemData<T>>(path, ct);

    internal Task<SimplicateData<T>?> PageAsync<T>(string path, CancellationToken ct) => GetAsync<SimplicateData<T>>(path, ct);

    internal async Task<List<T>> ListAsync<T>(string endpoint, string filter, int maxResults, CancellationToken ct)
    {
        var items = new List<T>();
        for (var offset = 0; items.Count < maxResults; offset += 100)
        {
            var page = await PageAsync<T>($"{endpoint}?{filter}{(filter.Length == 0 ? "" : "&")}limit=100&offset={offset}&metadata=count", ct);
            if (page?.Data is null || page.Errors?.Any() == true) throw new McpException("Simplicate did not return a list.");
            var batch = page.Data.ToList();
            items.AddRange(batch);
            if (batch.Count < 100 || page.Metadata?.Count > 0 && items.Count >= page.Metadata.Count) break;
        }
        return items;
    }

    // Don't publish a misleading partial dropdown; a large/failed table can be supplied by exact ID instead.
    internal async Task<List<JsonObject>> FormLookupAsync(string endpoint, CancellationToken ct, string filter = "")
    {
        const int pageSize = 100;
        const int limit = 200;
        var items = new List<JsonObject>();
        for (var offset = 0; offset < limit; offset += pageSize)
        {
            var page = await PageAsync<JsonObject>($"{endpoint}?{filter}{(filter.Length == 0 ? "" : "&")}limit={pageSize}&offset={offset}&metadata=count", ct);
            if (page?.Data is null || page.Errors?.Any() == true) throw new McpException("Simplicate did not return a lookup list.");
            if (page.Metadata?.Count > limit) return [];
            var batch = page.Data.ToList();
            items.AddRange(batch);
            if (batch.Count < pageSize || page.Metadata?.Count > 0 && items.Count >= page.Metadata.Count) return items;
        }
        return [];
    }

    internal async Task<CallToolResult> WriteAsync(string path, JsonObject body, bool update, CancellationToken ct)
    {
        using var response = await SendAsync(update ? HttpMethod.Put : HttpMethod.Post, options.Url(path), body, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
            return LocalToolSupport.Text(update ? "Simplicate record updated." : "Simplicate record created.");
        var result = await response.Content.ReadAsStringAsync(ct);
        if (result.Length == 0) return LocalToolSupport.Text(update ? "Simplicate record updated." : "Simplicate record created.");
        var json = JsonNode.Parse(result);
        if (json is JsonObject envelope && envelope["errors"] is JsonArray { Count: > 0 })
            throw new McpException("Simplicate rejected the write.");
        return LocalToolSupport.Text(result);
    }

    internal async Task DeleteAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, options.Url(path), null, ct);
    }
}

internal static class SimplicateApiServices
{
    internal static Uri Url(this SimplicateOptions options, string path) => new(options.Api, path.TrimStart('/'));
    internal static SimplicateApi Simplicate(this IServiceProvider services) => services.GetRequiredService<SimplicateApi>();

    internal static async Task<CallToolResult> DeleteSimplicateResourceAsync(this IServiceProvider services, string path, string success, CancellationToken ct)
    {
        await services.Simplicate().DeleteAsync(path, ct);
        return LocalToolSupport.Text(success);
    }

    internal static CallToolResult ToTextCallToolResponse(this string text) => LocalToolSupport.Text(text);
    internal static CallToolResult ToErrorCallToolResponse(this string text) => LocalToolSupport.Text(text, error: true);
}

using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Anthropic.MemoryStores;
using Streaik.Mcp.Servers.Anthropic.Vaults;
using Streaik.Providers;

namespace Streaik.Mcp.Servers.Anthropic;

internal static class AnthropicResources
{
    private static readonly Dictionary<string, McpRequestHandler<ReadResourceRequestParams, ReadResourceResult>> SkillArticles = new(StringComparer.Ordinal)
    {
        ["https://www.anthropic.com/news/skills"] = PublicDataResources.ReadFrom(new("https://www.anthropic.com/news/skills")),
        ["https://www.anthropic.com/engineering/equipping-agents-for-the-real-world-with-agent-skills"] =
            PublicDataResources.ReadFrom(new("https://www.anthropic.com/engineering/equipping-agents-for-the-real-world-with-agent-skills")),
    };

    internal static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> Reader(string server) => async (request, ct) =>
    {
        var value = request.Params?.Uri ?? "";
        var services = request.Services ?? throw new InvalidOperationException("Request services are unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        if (server == "skills" && SkillArticles.TryGetValue(value, out var article)) return await article(request, timeout.Token);

        try
        {
            var uri = AnthropicApi.ValidateUrl(value);
            var segments = uri.AbsolutePath[1..].Split('/');
            if (!IsReadable(server, segments)) throw new ArgumentException("URI is not a resource on this MCP server.");
            var cancellation = timeout.Token;
            var owner = server is "memory-stores" or "memories" or "memory-versions" or "vaults"
                ? AnthropicToolSupport.DelegatedOwner(services) : null;

            // On nested resources, check the parent before fetching the private content.
            if (owner is not null && server is ("memories" or "memory-versions"))
                await AnthropicMemoryStores.GetOwnerMemoryStoreAsync(services, Uri.UnescapeDataString(segments[2]), cancellation);

            var json = server == "skills"
                ? await AnthropicApi.SendAsync(services, HttpMethod.Get, value, null, AnthropicApi.SkillsBeta, cancellation)
                : await AnthropicApi.SendJsonAsync(services, HttpMethod.Get, value, null, cancellation);

            if (owner is not null && server is ("memory-stores" or "vaults"))
            {
                bool IsOwner(JsonObject item) => server == "vaults" ? AnthropicVaults.IsOwner(item, owner) : AnthropicMemoryStores.IsOwner(item, owner);
                if (segments.Length == 2 && json is JsonObject list && list["data"] is JsonArray items)
                    list["data"] = new JsonArray(items.OfType<JsonObject>().Where(IsOwner).Select(item => item.DeepClone()).ToArray());
                else if (segments.Length == 2 || json is not JsonObject item || !IsOwner(item))
                    throw new UnauthorizedAccessException("Only owners can read this Anthropic resource.");
            }

            return new ReadResourceResult { Contents = [new TextResourceContents { Uri = value, MimeType = "application/json", Text = json.ToJsonString() }] };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ProviderCredentialException) { throw new McpProtocolException("The provider credential is missing.", McpErrorCode.InvalidParams); }
        catch (ArgumentException ex) { throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams); }
        catch (UnauthorizedAccessException ex) { throw new McpProtocolException(ex.Message, McpErrorCode.ResourceNotFound); }
        catch (McpProviderException ex) { throw new McpProtocolException(ex.Message, McpErrorCode.InternalError); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or System.Text.Json.JsonException or
            InvalidOperationException or InvalidDataException or System.ComponentModel.DataAnnotations.ValidationException)
        { throw new McpProtocolException("Could not read the Anthropic resource.", McpErrorCode.InternalError); }
    };

    private static bool IsReadable(string server, string[] segments) => server switch
    {
        "agents" => segments is ["v1", "agents"] or ["v1", "agents", _] or ["v1", "agents", _, "versions"],
        "environments" => segments is ["v1", "environments"] or ["v1", "environments", _],
        "memory-stores" => segments is ["v1", "memory_stores"] or ["v1", "memory_stores", _],
        "memories" => segments is ["v1", "memory_stores", _, "memories"] or ["v1", "memory_stores", _, "memories", _],
        "memory-versions" => segments is ["v1", "memory_stores", _, "memory_versions"] or ["v1", "memory_stores", _, "memory_versions", _],
        "vaults" => segments is ["v1", "vaults"] or ["v1", "vaults", _],
        "skills" => segments is ["v1", "skills"] or ["v1", "skills", _] or ["v1", "skills", _, "versions"] or ["v1", "skills", _, "versions", _],
        _ => false,
    };
}

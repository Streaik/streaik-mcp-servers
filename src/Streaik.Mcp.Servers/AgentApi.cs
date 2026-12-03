using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Providers;

namespace Streaik.Mcp.Servers;

internal sealed class AgentApi(string provider, string host, string path)
{
    internal static readonly AgentApi Google = new("google", "generativelanguage.googleapis.com", "/v1beta/agents");
    internal static readonly AgentApi OpenAI = new("openai", "api.openai.com", "/v1/agents");
    internal const string OpenAIClient = "mcp-openai-agents";
    internal string Url { get; } = $"https://{host}{path}";

    internal string Detail(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id is "." or ".." || id.Any(c => char.IsControl(c) || c is '/' or '\\' or '%'))
            throw new ValidationException("Supply a single agent ID.");
        return $"{Url}/{Uri.EscapeDataString(id)}";
    }

    internal async Task<JsonNode> SendAsync(IServiceProvider services, HttpMethod method, string url, JsonObject? body, CancellationToken ct)
    {
        var key = ProviderToolSupport.Key(services, provider);
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (provider == "google") request.Headers.Add("x-goog-api-key", key);
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Add("OpenAI-Beta", "agents=v1");
        }
        var bytes = await ProviderToolSupport.Send(services, provider == "google" ? "mcp-google" : OpenAIClient, request, 8 * 1024 * 1024, ct);
        return bytes.Length == 0 ? new JsonObject() : JsonNode.Parse(bytes) ?? throw new ValidationException("The agents API returned invalid JSON.");
    }

    internal async ValueTask<ReadResourceResult> ReadAsync(RequestContext<ReadResourceRequestParams> context, CancellationToken ct)
    {
        var raw = context.Params?.Uri;
        if (raw is null || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.IdnHost != host ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || raw.Contains('\\') ||
            (uri.AbsolutePath != path && (!uri.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal) ||
                !ValidResourceId(uri.AbsolutePath[(path.Length + 1)..]) || uri.Query.Length != 0)))
            throw new McpProtocolException("Invalid agents resource URI.", McpErrorCode.InvalidParams);

        var services = context.Services ?? throw new InvalidOperationException("Missing request services.");
        try
        {
            var json = await SendAsync(services, HttpMethod.Get, uri.AbsoluteUri, null, ct);
            return new() { Contents = [new TextResourceContents { Uri = raw, MimeType = "application/json", Text = json.ToJsonString() }] };
        }
        catch (ProviderCredentialException) { throw new McpProtocolException("The provider credential is missing.", McpErrorCode.InvalidParams); }
        catch (Exception ex) when (ex is HttpRequestException or McpProviderException or ValidationException or System.Text.Json.JsonException)
        { throw new McpProtocolException("The agents resource could not be read.", McpErrorCode.InternalError); }
    }

    private static bool ValidResourceId(string escaped)
    {
        var id = Uri.UnescapeDataString(escaped);
        return id.Length > 0 && id is not ("." or "..") && !id.Any(c => char.IsControl(c) || c is '/' or '\\' or '%');
    }
}

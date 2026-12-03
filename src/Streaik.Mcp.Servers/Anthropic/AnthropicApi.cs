using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Streaik.Mcp.Servers.Anthropic;

internal static class AnthropicApi
{
    internal const string Host = "api.anthropic.com";
    internal const string Origin = "https://" + Host;
    internal const string SkillsBeta = "skills-2025-10-02";
    private const string ManagedAgentsBeta = "managed-agents-2026-04-01";

    internal static Task<JsonNode> SendJsonAsync(IServiceProvider services, HttpMethod method, string url, JsonNode? body, CancellationToken ct) =>
        SendAsync(services, method, url, body is null ? null : JsonContent.Create(body), ManagedAgentsBeta, ct);

    internal static async Task<JsonNode> SendAsync(IServiceProvider services, HttpMethod method, string url, HttpContent? body,
        string beta, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, ValidateUrl(url)) { Content = body };
        request.Headers.Add("x-api-key", ProviderToolSupport.Key(services, "anthropic"));
        request.Headers.Add("anthropic-version", "2023-06-01");
        request.Headers.Add("anthropic-beta", beta);
        var bytes = await ProviderToolSupport.Send(services, "mcp-anthropic", request, 4 * 1024 * 1024, ct);
        return bytes.Length == 0 ? new JsonObject() : JsonNode.Parse(bytes) ?? throw new InvalidDataException("Missing Anthropic JSON result.");
    }

    internal static Uri ValidateUrl(string value)
    {
        if (value.Length > 8192 || !value.StartsWith(Origin + "/v1/", StringComparison.Ordinal) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != Host ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Invalid Anthropic API URI.");

        // Inspect the original path before Uri's dot-segment normalization.
        foreach (var segment in value[(Origin.Length + 1)..].Split('?', 2)[0].Split('/'))
        {
            var decoded = Uri.UnescapeDataString(segment);
            if (decoded.Length == 0 || decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '?', '#', '%', '{', '}']) >= 0 ||
                decoded.Any(char.IsControl))
                throw new ArgumentException("Invalid Anthropic API path.");
        }
        return uri;
    }
}

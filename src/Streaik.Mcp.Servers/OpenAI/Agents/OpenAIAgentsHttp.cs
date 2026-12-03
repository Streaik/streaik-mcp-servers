using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;

namespace Streaik.Mcp.Servers.OpenAI.Agents;

internal static class OpenAIAgentsHttp
{
    internal static Task<JsonNode> SendAsync(IServiceProvider services, HttpMethod method, string url, JsonObject? body, CancellationToken ct) =>
        AgentApi.OpenAI.SendAsync(services, method, url, body, ct);

    internal static async Task<JsonObject> GetObjectAsync(IServiceProvider services, string url, CancellationToken ct) =>
        await SendAsync(services, HttpMethod.Get, url, null, ct) as JsonObject ?? throw new ValidationException("Expected an agent object.");

    internal static JsonObject ParseObject(string json, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ValidationException($"{parameterName} is required.");

        try
        {
            return JsonNode.Parse(json) as JsonObject
                ?? throw new ValidationException($"{parameterName} must contain a JSON object.");
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new ValidationException($"{parameterName} is not valid JSON: {exception.Message}");
        }
    }

    internal static JsonObject CloneObject(JsonNode? node)
        => node?.DeepClone() as JsonObject ?? new JsonObject();

    internal static JsonArray CloneArray(JsonNode? node)
        => node?.DeepClone() as JsonArray ?? new JsonArray();

    internal static JsonArray ToArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var value in values)
            result.Add(value);
        return result;
    }

    internal static List<string> ParseDelimited(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.Ordinal)
                .ToList();

    internal static void ValidateHttpsUrl(string value, string parameterName)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ValidationException($"{parameterName} must be an absolute HTTPS URL.");
    }
}

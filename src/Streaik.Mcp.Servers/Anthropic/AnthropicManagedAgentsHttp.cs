using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;

namespace Streaik.Mcp.Servers.Anthropic;

internal static class AnthropicManagedAgentsHttp
{
    internal const string ApiBaseUrl = AnthropicApi.Origin;

    internal static Task<JsonNode> SendAsync(IServiceProvider services, HttpMethod method, string url, JsonNode? body, CancellationToken ct)
        => AnthropicApi.SendJsonAsync(services, method, url, body, ct);

    internal static async Task<JsonObject> GetJsonObjectAsync(IServiceProvider services, string url, CancellationToken ct)
        => await SendAsync(services, HttpMethod.Get, url, null, ct) as JsonObject
            ?? throw new ValidationException("Expected a JSON object from Anthropic.");

    internal static JsonArray CloneArray(JsonNode? node)
        => node?.DeepClone() as JsonArray ?? new JsonArray();

    internal static JsonObject CloneObject(JsonNode? node)
        => node?.DeepClone() as JsonObject ?? new JsonObject();

    internal static JsonNode BuildModelNode(string modelId, string? modelSpeed, string? modelEffort)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new ValidationException("modelId is required.");

        if (string.IsNullOrWhiteSpace(modelSpeed) && string.IsNullOrWhiteSpace(modelEffort))
            return JsonValue.Create(modelId)!;

        if (!string.IsNullOrWhiteSpace(modelSpeed))
            ValidateSpeed(modelSpeed);

        if (!string.IsNullOrWhiteSpace(modelEffort))
            ValidateEffort(modelEffort);

        var model = new JsonObject
        {
            ["id"] = modelId
        };

        if (!string.IsNullOrWhiteSpace(modelSpeed))
            model["speed"] = modelSpeed;

        if (!string.IsNullOrWhiteSpace(modelEffort))
            model["effort"] = modelEffort;

        return model;
    }

    internal static JsonObject? BuildPermissionPolicy(string? permissionPolicy)
    {
        if (string.IsNullOrWhiteSpace(permissionPolicy))
            return null;

        ValidatePermissionPolicy(permissionPolicy);
        return new JsonObject
        {
            ["type"] = permissionPolicy
        };
    }

    internal static void ValidatePermissionPolicy(string permissionPolicy)
    {
        if (!string.Equals(permissionPolicy, "always_allow", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(permissionPolicy, "always_ask", StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException("permissionPolicy must be 'always_allow' or 'always_ask'.");
        }
    }

    internal static void ValidateSpeed(string speed)
    {
        if (!string.Equals(speed, "standard", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(speed, "fast", StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException("modelSpeed must be 'standard' or 'fast'.");
        }
    }

    internal static void ValidateEffort(string effort)
    {
        if (!string.Equals(effort, "low", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(effort, "medium", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(effort, "high", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(effort, "xhigh", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(effort, "max", StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException("modelEffort must be 'low', 'medium', 'high', 'xhigh', or 'max'.");
        }
    }

    internal static JsonObject? ParseJsonObjectOrNull(string? json, string propertyName)
    {
        if (json is null)
            return null;

        if (string.IsNullOrWhiteSpace(json))
            return new JsonObject();

        var node = JsonNode.Parse(json);
        return node as JsonObject
               ?? throw new ValidationException($"{propertyName} must be a JSON object string.");
    }

    internal static JsonArray? ParseJsonArrayOrNull(string? json, string propertyName)
    {
        if (json is null)
            return null;

        if (string.IsNullOrWhiteSpace(json))
            return new JsonArray();

        var node = JsonNode.Parse(json);
        return node as JsonArray
               ?? throw new ValidationException($"{propertyName} must be a JSON array string.");
    }

    internal static List<string> ParseDelimited(string? value)
    {
        if (value is null)
            return [];

        return value
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add(value);

        return array;
    }

    internal static int GetRequiredInt(JsonObject node, string propertyName)
        => node[propertyName]?.GetValue<int>()
           ?? throw new ValidationException($"Property '{propertyName}' is missing or invalid.");
}

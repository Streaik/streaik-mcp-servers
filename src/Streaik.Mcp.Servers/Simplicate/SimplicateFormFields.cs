using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class SimplicateFormFields
{
    private const string CustomFieldPrefix = "custom_field:";
    internal static ElicitRequestParams.PrimitiveSchemaDefinition LookupSchema(string title, string? current,
        IEnumerable<JsonObject> items, Func<JsonObject, string?> label)
    {
        var options = LookupOptions(items, label).ToList();
        if (options.Count == 0)
            return new ElicitRequestParams.StringSchema { Title = title, Description = "Simplicate ID, not a display name.", Default = current };
        if (current is not null && options.All(option => option.Const != current))
            options.Add(new() { Const = current, Title = $"Current value ({current})" });
        return new ElicitRequestParams.TitledSingleSelectEnumSchema
        { Title = title, Description = "Select a label; the submitted value is its Simplicate ID.", Default = current, OneOf = [.. options] };
    }

    internal static IEnumerable<ElicitRequestParams.EnumSchemaOption> LookupOptions(IEnumerable<JsonObject> items,
        Func<JsonObject, string?> label)
        => items.Where(item => Text(item, "id") is not null && item["blocked"]?.GetValue<bool>() != true)
            .GroupBy(item => Text(item, "id"), StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => label(item) ?? Text(item, "id"), StringComparer.OrdinalIgnoreCase)
            .Select(item => new ElicitRequestParams.EnumSchemaOption
            { Const = Text(item, "id")!, Title = label(item) ?? Text(item, "id")! });

    internal static void ApplySubmittedCustomFields(JsonObject body, Dictionary<string, JsonElement> answers,
        JsonObject? existing)
    {
        var submitted = answers.Where(answer => answer.Key.StartsWith(CustomFieldPrefix, StringComparison.Ordinal)
            && answer.Value.ValueKind != JsonValueKind.Null).ToArray();
        if (submitted.Length == 0) return;
        if (existing is not null && existing["custom_fields"] is not JsonArray)
            throw new ValidationException("Cannot safely edit custom fields: the existing collection is unavailable.");
        var values = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var old in (existing?["custom_fields"] as JsonArray)?.OfType<JsonObject>() ?? [])
            if (Text(old, "name") is string name)
                values[name] = new JsonObject { ["name"] = name, ["value"] = old["value"]?.DeepClone() };
        var changed = false;
        foreach (var (key, answer) in submitted)
        {
            var name = key[CustomFieldPrefix.Length..];
            if (string.IsNullOrWhiteSpace(name)) throw new ValidationException("Custom field name is required.");
            var value = answer.ValueKind switch
            {
                JsonValueKind.String => answer.GetString()!,
                JsonValueKind.Number => answer.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => throw new ValidationException("Custom field values must be primitives, not objects or arrays.")
            };
            // Clearing semantics remain undocumented: empty answers preserve old values.
            if (value.Length == 0) continue;
            values[name] = new JsonObject { ["name"] = name, ["value"] = value };
            changed = true;
        }
        if (changed) body["custom_fields"] = new JsonArray([.. values.Values.Select(field => (JsonNode)field)]);
    }

    internal static void AddCustomFieldSchemas(ElicitRequestParams request, Dictionary<string, object?> defaults,
        IEnumerable<JsonObject> definitions, JsonObject? existing)
        => SimplicateCustomFields.AddSchemas(request, defaults, definitions, existing);

    private static string? Text(JsonNode? node, string key) => node?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

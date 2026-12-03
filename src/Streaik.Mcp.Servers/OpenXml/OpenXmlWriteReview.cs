using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.MicrosoftGraph;

namespace Streaik.Mcp.Servers.OpenXml;

// Review the existing tool arguments without adding parameters or changing the tool's SDK-generated schema.
internal sealed class OpenXmlWriteReview(McpServerTool tool) : DelegatingMcpServerTool(tool)
{
    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var call = request.Params!;
        if (call.RequestState is null && call.InputResponses is null &&
            (!request.Server.IsMrtrSupported || request.Server.ClientCapabilities?.Elicitation?.Form is null))
            return await base.InvokeAsync(request, ct);

        var schema = ProtocolTool.InputSchema;
        var fields = schema.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        var arguments = call.Arguments;
        var title = ProtocolTool.Title ?? ProtocolTool.Name;
        var required = schema.TryGetProperty("required", out var names)
            ? names.EnumerateArray().Select(value => value.GetString()!).ToList() : [];
        try
        {
            var values = request.ElicitForm("officeWrite", $"Review the inputs before running {title}.", new()
            {
                Properties = fields.ToDictionary(pair => pair.Key, pair => CreateField(pair.Key, pair.Value,
                    arguments?.TryGetValue(pair.Key, out var value) == true ? value : GetPropertyOrDefault(pair.Value, "default"))),
                Required = required,
            }, ct, request.ElicitationStateSuffix());
            if (values is null) return await base.InvokeAsync(request, ct);

            var reviewed = arguments is null ? new Dictionary<string, JsonElement>() : new(arguments);
            foreach (var (name, value) in values)
                reviewed[name] = ReadField(name, fields[name], value);

            call.Arguments = reviewed;
            try { return await base.InvokeAsync(request, ct); }
            finally { call.Arguments = arguments; }
        }
        catch (ToolElicitationException ex) { return OpenXmlToolSupport.Error(ex.Message); }
    }

    private static JsonElement GetPropertyOrDefault(JsonElement schema, string name) =>
        schema.TryGetProperty(name, out var value) ? value : default;

    private static string? FieldType(JsonElement schema) => GetPropertyOrDefault(schema, "type") switch
    {
        { ValueKind: JsonValueKind.String } type => type.GetString(),
        { ValueKind: JsonValueKind.Array } types => types.EnumerateArray().Select(type => type.GetString()).FirstOrDefault(type => type != "null"),
        _ => null,
    };

    private static ElicitRequestParams.PrimitiveSchemaDefinition CreateField(string name, JsonElement schema, JsonElement value)
    {
        var description = GetPropertyOrDefault(schema, "description") is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
        return FieldType(schema) switch
        {
            "boolean" => new ElicitRequestParams.BooleanSchema
            {
                Title = name, Description = description,
                Default = value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null,
            },
            "integer" => new ElicitRequestParams.NumberSchema
            {
                Title = name, Description = description,
                Default = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null,
            },
            "object" => new ElicitRequestParams.StringSchema
            {
                Title = name, Description = $"{description} Enter a JSON object; leave blank to omit.",
                Default = value.ValueKind == JsonValueKind.Object ? value.GetRawText() : null,
            },
            _ => new ElicitRequestParams.StringSchema
            {
                Title = name, Description = description,
                Default = value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            },
        };
    }

    private static JsonElement ReadField(string name, JsonElement schema, JsonElement value)
    {
        switch (FieldType(schema))
        {
            case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
            case "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _):
            case "string" when value.ValueKind == JsonValueKind.String:
                return value;
            case "object" when value.ValueKind == JsonValueKind.String:
                var text = value.GetString();
                if (string.IsNullOrWhiteSpace(text)) return JsonSerializer.SerializeToElement<object?>(null);
                try
                {
                    using var document = JsonDocument.Parse(text);
                    if (document.RootElement.ValueKind == JsonValueKind.Object) return document.RootElement.Clone();
                }
                catch (JsonException) { }
                break;
        }
        throw new ToolElicitationException($"Invalid elicitation value for {name}.");
    }
}

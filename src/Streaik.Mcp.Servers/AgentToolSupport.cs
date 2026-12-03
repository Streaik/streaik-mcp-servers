using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers;

internal static class AgentToolSupport
{
    internal static McpServerPrimitiveCollection<McpServerTool> CreateTools(Type type)
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            if (method.GetCustomAttribute<McpServerToolAttribute>() is not { } attribute) continue;
            tools.Add(new ReviewedTool(McpServerTool.Create(method), method, attribute.ReadOnly));
        }
        return tools;
    }

    internal static async Task<CallToolResult> Json<T>(Func<Task<T>> action) => LocalToolSupport.Structured(await action());

    private sealed class ReviewedTool(McpServerTool inner, MethodInfo method, bool readOnly) : DelegatingMcpServerTool(inner)
    {
        private readonly ParameterInfo[] fields = method.GetParameters().Where(parameter => ScalarType(parameter) is { } type &&
            (type == typeof(string) || type == typeof(bool) || type == typeof(int) || type == typeof(long))).ToArray();

        public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct = default)
        {
            var call = context.Params!;
            var original = call.Arguments;
            return await ProviderToolSupport.Run(async token =>
            {
                try
                {
                    if (!readOnly && (call.RequestState is not null || call.InputResponses is not null ||
                        (context.Server.IsMrtrSupported && context.Server.ClientCapabilities?.Elicitation?.Form is not null)))
                    {
                        var state = ":" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                            original?.OrderBy(pair => pair.Key, StringComparer.Ordinal))));
                        var targetField = call.Name switch
                        {
                            "google_agents_delete" or "openai_agents_delete" => "agentId",
                            "google_agent_editor_delete" => "draftName",
                            _ => null,
                        };
                        if (targetField is not null)
                        {
                            if (original is null || !original.TryGetValue(targetField, out var arg) || arg.ValueKind != JsonValueKind.String ||
                                string.IsNullOrWhiteSpace(arg.GetString()))
                                throw new ValidationException($"{targetField} is required.");
                            var target = targetField == "draftName" ? Google.AgentEditor.GoogleAgentEditor.RequireDraftName(arg.GetString()) : arg.GetString()!;
                            context.ConfirmDelete(target, token, state);
                        }
                        else
                        {
                            var properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>(StringComparer.Ordinal);
                            foreach (var field in fields)
                            {
                                var name = field.Name!;
                                var value = original is not null && original.TryGetValue(name, out var supplied) ? supplied :
                                    field.HasDefaultValue ? JsonSerializer.SerializeToElement(field.DefaultValue) : default;
                                // Keep secrets and signed URLs bound to the original request, out of the form.
                                if (name == "secretValue" || name == "headerValue" ||
                                    (name == "value" && call.Name is "openai_agents_mcp_header_set" or "google_agent_editor_env_set") ||
                                    (name.EndsWith("Url", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.String && value.GetString()!.Contains('?')))
                                    continue;
                                properties[name] = Schema(field, value);
                            }
                            var reviewed = context.ElicitForm("reviewInputs", $"Review inputs for {ProtocolTool.Title ?? call.Name}.",
                                new() { Properties = properties, Required = fields.Where(f => !f.HasDefaultValue && properties.ContainsKey(f.Name!)).Select(f => f.Name!).ToList() },
                                token, state);
                            if (reviewed is not null)
                            {
                                var merged = original?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                                    ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                                foreach (var field in fields)
                                {
                                    if (!reviewed.TryGetValue(field.Name!, out var value)) continue;
                                    if (!Valid(field, value)) throw new ToolElicitationException($"Invalid value for {field.Name}.");
                                    merged[field.Name!] = value;
                                }
                                call.Arguments = merged;
                            }
                        }
                    }
                    return await base.InvokeAsync(context, token);
                }
                catch (ValidationException ex) { return ProviderToolSupport.Failure(ex.Message); }
                catch (UnauthorizedAccessException) { return ProviderToolSupport.Failure("Delegated access was not granted."); }
                finally { call.Arguments = original; }
            }, ct);
        }

        private static ElicitRequestParams.PrimitiveSchemaDefinition Schema(ParameterInfo field, JsonElement value)
        {
            var type = ScalarType(field);
            var title = field.GetCustomAttribute<DescriptionAttribute>()?.Description ?? field.Name;
            if (type == typeof(bool)) return new ElicitRequestParams.BooleanSchema
                { Title = title, Default = value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null };
            if (type == typeof(int) || type == typeof(long)) return new ElicitRequestParams.NumberSchema
                { Title = title, Default = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null };
            return new ElicitRequestParams.StringSchema
                { Title = title, Default = value.ValueKind == JsonValueKind.String ? value.GetString() : null, MaxLength = AgentFileInputs.MaxBytes };
        }

        private static bool Valid(ParameterInfo field, JsonElement value) => ScalarType(field) switch
        {
            var type when type == typeof(int) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            var type when type == typeof(long) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            var type when type == typeof(bool) => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= AgentFileInputs.MaxBytes,
        };

        private static Type ScalarType(ParameterInfo parameter) => Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
    }
}

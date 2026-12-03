using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Anthropic;

internal static class AnthropicToolSupport
{
    internal static Task<CallToolResult> RunJson(Func<CancellationToken, Task<JsonNode>> action, CancellationToken ct) =>
        ProviderToolSupport.Run(async token =>
        {
            try
            {
                var json = await action(token);
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = json.ToJsonString() }],
                    StructuredContent = JsonSerializer.SerializeToElement(json),
                };
            }
            catch (ValidationException ex) { return ProviderToolSupport.Failure(ex.Message); }
            catch (UnauthorizedAccessException ex) { return ProviderToolSupport.Failure(ex.Message); }
        }, ct);

    // With a caller-owned provider key, Anthropic itself is the authorization boundary.
    // With a shared operator key, only a validated Entra object ID can grant ownership.
    internal static string? DelegatedOwner(IServiceProvider services)
    {
        var context = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        if (!McpHosting.IsManagedProviderRequest(context)) return null;
        var identity = context!.User;
        var oid = identity.FindFirst("oid")?.Value ?? identity.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;
        return identity.Identity?.IsAuthenticated == true && Guid.TryParse(oid, out var id) && id != Guid.Empty
            ? id.ToString("D") : throw new UnauthorizedAccessException("A validated Microsoft user ID is required.");
    }

    internal static T Review<T>(this RequestContext<CallToolRequestParams> context, T values, CancellationToken ct,
        params string[] fixedFields) where T : class
    {
        var fields = FormFields<T>.Fields.Where(field => !fixedFields.Contains(field.Name, StringComparer.Ordinal)).ToArray();
        var reviewed = context.ElicitForm("reviewInputs", FormFields<T>.Message, new()
        {
            Properties = fields.ToDictionary(field => field.Name, field => field.Schema(values), StringComparer.Ordinal),
            Required = fields.Where(field => field.Required).Select(field => field.Name).ToList(),
        }, ct, StateSuffix(context));

        if (reviewed is not null)
        {
            foreach (var field in fields)
            {
                if (!reviewed.TryGetValue(field.Name, out var value)) continue;
                field.Apply(values, value);
            }
        }

        Validator.ValidateObject(values, new ValidationContext(values), validateAllProperties: true);
        return values;
    }

    internal static void ConfirmTarget(this RequestContext<CallToolRequestParams> context, string target, CancellationToken ct) =>
        context.ConfirmDelete(target, ct, StateSuffix(context));

    private static string StateSuffix(RequestContext<CallToolRequestParams> context)
    {
        // Bind the resumption to all original arguments, even when two different compound IDs have the same display text.
        var args = context.Params?.Arguments?.OrderBy(pair => pair.Key, StringComparer.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(args));
        return ":" + Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static class FormFields<T>
    {
        internal static readonly string Message = typeof(T).GetCustomAttribute<DescriptionAttribute>()?.Description
            ?? "Review the Anthropic request.";

        internal static readonly Field[] Fields = typeof(T).GetProperties().Where(property => property.CanWrite).Select(property => new Field(property)).ToArray();
    }

    private sealed class Field(PropertyInfo property)
    {
        private const int MaxTextLength = 1024 * 1024;
        private readonly Type type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        private readonly string title = property.GetCustomAttribute<DescriptionAttribute>()?.Description ?? property.Name;
        internal string Name { get; } = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
        internal bool Required { get; } = property.IsDefined(typeof(RequiredAttribute));

        internal ElicitRequestParams.PrimitiveSchemaDefinition Schema<T>(T values)
        {
            var initial = property.GetValue(values);
            if (type == typeof(bool)) return new ElicitRequestParams.BooleanSchema { Title = title, Default = (bool?)initial };
            if (type == typeof(int)) return new ElicitRequestParams.NumberSchema { Title = title, Default = (int?)initial };
            return new ElicitRequestParams.StringSchema
            {
                Title = title, Default = initial?.ToString(), MinLength = Required ? 1 : null, MaxLength = MaxTextLength,
            };
        }

        internal void Apply<T>(T values, JsonElement value)
        {
            object? parsed = null;
            if (type == typeof(bool) && value.ValueKind is JsonValueKind.True or JsonValueKind.False) parsed = value.GetBoolean();
            else if (type == typeof(int) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) parsed = number;
            else if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= MaxTextLength } text)
            {
                if (type == typeof(string)) parsed = text;
                else if (type.IsEnum && Enum.TryParse(type, text, true, out var item) && item is not null &&
                    Enum.GetNames(type).Contains(text, StringComparer.OrdinalIgnoreCase)) parsed = item;
            }
            if (parsed is null) throw new ToolElicitationException($"Invalid value for {Name}.");
            property.SetValue(values, parsed);
        }
    }
}

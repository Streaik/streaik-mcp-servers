using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Simplicate;

// Shared by CRM and HRM: preserve typed lookup forms but only send the fields that actually changed on update.
internal static class SimplicateRecordTools
{
    private static readonly JsonSerializerOptions WriteOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static async Task<CallToolResult> WithStructuredContent<T>(this RequestContext<CallToolRequestParams> _, Func<Task<T>> read) =>
        LocalToolSupport.Structured(await read());

    internal static string EnsurePrefix(this string id, string resource) => id.StartsWith(resource + ":", StringComparison.OrdinalIgnoreCase)
        ? id : $"{resource}:{id}";

    internal static string RecordSegment(string id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") &&
        id.Length <= 200 && !id.Any(character => char.IsControl(character) || character is '/' or '\\' or '?' or '#' or '%')
        ? Uri.EscapeDataString(id) : throw new McpException("Provide a valid Simplicate record ID.");

    internal static async Task<CallToolResult> WriteSimplicateAsync(this IServiceProvider services, string path, object body, bool update, CancellationToken ct) =>
        await services.Simplicate().WriteAsync(path, Serialize(body), update, ct);

    internal static async Task<CallToolResult> PostSimplicateResourceAsync<T>(this IServiceProvider services,
        RequestContext<CallToolRequestParams> context, string path, T incoming, Func<T, object> mapper,
        Func<IServiceProvider, RequestContext<CallToolRequestParams>, T, CancellationToken, Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>?>>? lookups,
        CancellationToken ct) where T : class, new()
    {
        var reviewed = await ReadFormAsync(services, context, incoming, lookups, ct);
        Validator.ValidateObject(reviewed, new ValidationContext(reviewed), validateAllProperties: true);
        ct.ThrowIfCancellationRequested();
        return await services.WriteSimplicateAsync(path, mapper(reviewed), false, ct);
    }

    internal static async Task<CallToolResult> PutSimplicateResourceMergedAsync<TExisting, T>(this IServiceProvider services,
        RequestContext<CallToolRequestParams> context, string path, T incoming, Func<TExisting?, T, object> mapper,
        Func<TExisting, T> existingToDto,
        Func<IServiceProvider, RequestContext<CallToolRequestParams>, T, CancellationToken, Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>?>>? lookups,
        CancellationToken ct) where TExisting : class where T : class, new()
    {
        var result = await services.Simplicate().ItemAsync<TExisting>(path, ct);
        if (result?.Data is not { } record || result.Errors?.Any() == true) throw new McpException("Simplicate did not return the record to update.");
        var current = existingToDto(record);
        var baseline = Serialize(mapper(record, current));
        var seed = Merge(current, incoming);
        var reviewed = Merge(seed, await ReadFormAsync(services, context, seed, lookups, ct, update: true));
        var mapped = Serialize(mapper(record, reviewed));
        foreach (var field in mapped.ToArray())
            if (JsonNode.DeepEquals(field.Value, baseline[field.Key])) mapped.Remove(field.Key);
        ct.ThrowIfCancellationRequested();
        return mapped.Count == 0 ? LocalToolSupport.Text("No writable changes supplied; no mutation performed.")
            : await services.Simplicate().WriteAsync(path, mapped, true, ct);
    }

    private static async Task<T> ReadFormAsync<T>(IServiceProvider services, RequestContext<CallToolRequestParams> context, T seed,
        Func<IServiceProvider, RequestContext<CallToolRequestParams>, T, CancellationToken, Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>?>>? lookups,
        CancellationToken ct, bool update = false) where T : class, new()
    {
        var resume = context.Params?.InputResponses is not null || context.Params?.RequestState is not null;
        if (!resume && !context.SupportsFormElicitation()) return seed;
        var form = resume ? new ElicitRequestParams { Message = "Review Simplicate details." }
            : ElicitFormExtensions.CreateElicitRequestParamsForType(seed, lookups is null ? null : await lookups(services, context, seed, ct));
        if (!resume && update) form.RequestedSchema!.Required = [];
        var (values, _) = await context.TryElicitForm(form, cancellationToken: ct);
        var submitted = Serialize(seed);
        foreach (var property in typeof(T).GetProperties())
        {
            var name = property.GetJsonPropertyName();
            if (!values.TryGetValue(name, out var value) || value.ValueKind is JsonValueKind.Null) continue;
            var type = property.PropertyType;
            var structured = !type.IsValueType && type != typeof(string) && type != typeof(Uri);
            if (structured && value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())) continue;
            try { submitted[name] = JsonNode.Parse(structured && value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()); }
            catch (JsonException) { throw new McpException($"The Simplicate form field '{name}' is not valid JSON."); }
        }
        try { return submitted.Deserialize<T>() ?? throw new McpException("The Simplicate form was not valid."); }
        catch (JsonException) { throw new McpException("The Simplicate form contains an invalid value."); }
    }

    private static T Merge<T>(T baseline, T supplied) where T : class, new()
    {
        var merged = new T();
        foreach (var property in typeof(T).GetProperties().Where(property => property.CanWrite && property.CanRead))
            property.SetValue(merged, property.GetValue(supplied) ?? property.GetValue(baseline));
        return merged;
    }

    private static JsonObject Serialize(object body) => JsonSerializer.SerializeToNode(body, WriteOptions)!.AsObject();

    internal sealed class SimplicateElicitFieldOverride
    {
        internal required string PropertyName { get; init; }
        internal required string Title { get; init; }
        internal string? Description { get; init; }
        internal string? DefaultValue { get; init; }
        internal IEnumerable<string>? DefaultValues { get; init; }
    }

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicateEmployeeElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields, CancellationToken ct) =>
        LookupAsync<T>(services, fields, "/hrm/employee", "q[employment_status]=active&sort=name&select=id,name", "name", ct);

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicatePersonElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields, CancellationToken ct) =>
        LookupAsync<T>(services, fields, "/crm/person", "q[is_active]=true&sort=full_name&select=id,full_name", "full_name", ct);

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicateEmployeeStatusElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields, CancellationToken ct) =>
        LookupAsync<T>(services, fields, "/hrm/employeestatus", "sort=label&select=id,label", "label", ct);

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicateAbsenceTypeElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields, CancellationToken ct) =>
        LookupAsync<T>(services, fields, "/hrm/absencetype", "sort=label&select=id,label", "label", ct);

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicateLeaveTypeElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields, CancellationToken ct) =>
        LookupAsync<T>(services, fields, "/hrm/leavetype", "sort=label&select=id,label", "label", ct);

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicateRelationTypeElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields,
        string relationTypeScope, CancellationToken cancellationToken) =>
        LookupAsync<T>(services, fields, "/crm/relationtype", $"q[type]={Uri.EscapeDataString(relationTypeScope)}&sort=label&select=id,label", "label", cancellationToken);

    internal static Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSimplicateTeamsElicitOverridesAsync<T>(
        this IServiceProvider services, RequestContext<CallToolRequestParams> _, SimplicateElicitFieldOverride[] fields, CancellationToken ct) =>
        LookupAsync<T>(services, fields, "/hrm/team", "sort=name&select=id,name", "name", ct, multiple: true);

    private static async Task<IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> LookupAsync<T>(IServiceProvider services,
        SimplicateElicitFieldOverride[] fields, string path, string filter, string label, CancellationToken ct, bool multiple = false)
    {
        List<JsonObject> rows;
        try { rows = await services.Simplicate().FormLookupAsync(path, ct, filter); }
        catch (McpException) { rows = []; }
        var schema = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            var name = typeof(T).GetProperty(field.PropertyName)!.GetJsonPropertyName();
            if (!multiple)
            {
                schema[name] = SimplicateFormFields.LookupSchema(field.Title, field.DefaultValue, rows, row => row[label]?.GetValue<string>());
                continue;
            }
            var options = SimplicateFormFields.LookupOptions(rows, row => row[label]?.GetValue<string>()).ToList();
            if (options.Count == 0) continue;
            var defaults = field.DefaultValues?.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var id in defaults ?? [])
                if (options.All(option => option.Const != id)) options.Add(new() { Const = id, Title = $"Current team ({id})" });
            schema[name] = new ElicitRequestParams.TitledMultiSelectEnumSchema
            {
                Title = field.Title, Description = field.Description, Default = defaults,
                Items = new() { AnyOf = [.. options] },
            };
        }
        return schema;
    }

    internal static object? BuildSimplicateTeamAssignments(this IEnumerable<string>? submitted, IEnumerable<string>? existing = null)
    {
        if (submitted is null) return null;
        var selected = submitted.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return selected.Select(id => new { id, value = true }).Concat((existing ?? []).Except(selected, StringComparer.OrdinalIgnoreCase)
            .Select(id => new { id, value = false })).ToArray();
    }
}

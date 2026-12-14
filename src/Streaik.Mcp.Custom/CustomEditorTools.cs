using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Custom;

internal static class CustomEditorTools
{
    internal sealed record EditorOrigin(string Url);
    internal static McpServerPrimitiveCollection<McpServerTool> Create(params Type[] types)
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in types.SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly))
                     .Where(method => method.IsDefined(typeof(McpServerToolAttribute))))
            tools.Add(McpServerTool.Create(method));
        return tools;
    }

    private static HttpContext Context(IServiceProvider services) => services.GetRequiredService<IHttpContextAccessor>().HttpContext!;

    internal static string Url(RequestContext<CallToolRequestParams> request, string id) => Origin(request) + CustomMcpRoutes.ServerPath(id);

    internal static Task<CallToolResult> ListOwned(RequestContext<CallToolRequestParams> request, string? search, CancellationToken ct) =>
        Run(request, (editor, user) => editor.ListOwnedAsync(user, Origin(request), search, ct));

    private static string Origin(RequestContext<CallToolRequestParams> request) => Context(request.Services!).GetEndpoint()!.Metadata.GetMetadata<EditorOrigin>()!.Url;

    internal static async Task<CallToolResult> Run(RequestContext<CallToolRequestParams> request, Func<CustomEditors, CustomUser, Task<object>> action)
    {
        var services = request.Services!;
        if (CustomUser.From(Context(services).User) is not { } user) throw new McpException("A delegated user identity is required.");
        try
        {
            var value = JsonSerializer.SerializeToElement(await action(services.GetRequiredService<CustomEditors>(), user), CustomDefinition.Json);
            return new() { StructuredContent = value, Content = [new TextContentBlock { Text = value.GetRawText() }] };
        }
        catch (Exception error) when (error is ArgumentException or CustomMcpConflict)
        { throw new McpException(error.Message); }
    }

    internal static Task<CallToolResult> Read(RequestContext<CallToolRequestParams> request, string id,
        Func<CustomDefinition, object> read, CancellationToken ct) => Run(request, async (editor, user) =>
            read(await editor.ReadAsync(await editor.OwnedAsync(user, id, ct), ct)));

    internal static Task<CallToolResult> Change(RequestContext<CallToolRequestParams> request, string id, string message,
        Func<CustomDefinition, CustomDefinition> change, CancellationToken ct, params ReviewField[] fields) => Run(request, async (editor, user) =>
    {
        var entry = await editor.OwnedAsync(user, id, ct);
        var updated = change(await editor.ReadAsync(entry, ct));
        updated.Validate(id, entry.Active.Version);
        Review(request, user, entry.ETag, message, ct, [new("id", id), .. fields]);
        await editor.SaveAsync(entry, updated, ct);
        return new { id, updated = true };
    });

    internal static void Review(RequestContext<CallToolRequestParams> request, CustomUser user, string? etag,
        string message, CancellationToken ct, params ReviewField[] proposed)
    {
        ct.ThrowIfCancellationRequested();
        var call = request.Params!;
        var supportsForm = request.Server.IsMrtrSupported && request.Server.ClientCapabilities?.Elicitation?.Form is not null;
        var resuming = call.RequestState is not null || call.InputResponses is not null;
        if (!supportsForm && !resuming) return;

        const string key = "confirmChange";
        var fields = proposed.Where(field => field.Value is not null).ToArray();
        var expected = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { tool = call.Name, user.Tenant, user.Id, etag, fields }, CustomDefinition.Json)));
        var protector = request.Services!.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Streaik.Mcp.Custom.EditReview.v1").ToTimeLimitedDataProtector();

        if (!resuming)
        {
            var schema = new ElicitRequestParams.RequestSchema
            {
                Properties = fields.ToDictionary(field => field.Name, field => field.Schema()),
                Required = fields.Select(field => field.Name).ToList(),
            };
            throw new InputRequiredException(new Dictionary<string, InputRequest>
            {
                [key] = InputRequest.ForElicitation(new ElicitRequestParams { Mode = "form", Message = message, RequestedSchema = schema }),
            }, requestState: protector.Protect(expected, lifetime: TimeSpan.FromMinutes(15)));
        }

        if (!supportsForm || call.RequestState is not { Length: > 0 and <= 1024 } state ||
            call.InputResponses?.Count != 1 || !call.InputResponses.TryGetValue(key, out var response) || response is null)
            throw new McpException("Invalid change confirmation. Nothing was changed.");

        try
        {
            if (!string.Equals(protector.Unprotect(state), expected, StringComparison.Ordinal)) throw new CustomMcpConflict();
        }
        catch (CryptographicException) { throw new McpException("Invalid or expired change confirmation. Nothing was changed."); }

        ElicitResult? result;
        try { result = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo); }
        catch (JsonException) { throw new McpException("Invalid change confirmation. Nothing was changed."); }
        if (result?.Action == "decline") throw new McpException("The user declined the change.");
        if (result?.Action == "cancel") throw new McpException("The user cancelled the change.");
        if (result is not { Action: "accept", Content: { } values } || values.Count != fields.Length ||
            fields.Any(field => !values.TryGetValue(field.Name, out var value) || !field.Matches(value)))
            throw new McpException("The confirmation must match the proposed values. Nothing was changed.");
    }

    // Schema metadata must not change the digest of an in-progress review.
    internal readonly record struct ReviewField(string Name, object? Value, bool TypeToConfirm = false,
        [property: JsonIgnore] int? MaxLength = null)
    {
        internal ElicitRequestParams.PrimitiveSchemaDefinition Schema() => Value switch
        {
            string text => new ElicitRequestParams.StringSchema { Title = Name, Default = TypeToConfirm ? null : text, MaxLength = MaxLength },
            bool value => new ElicitRequestParams.BooleanSchema { Title = Name, Default = value },
            _ => throw new InvalidOperationException("Custom editors only review primitive values."),
        };

        internal bool Matches(JsonElement value) => Value switch
        {
            string text => value.ValueKind == JsonValueKind.String && value.GetString() == text,
            bool flag => value.ValueKind == (flag ? JsonValueKind.True : JsonValueKind.False),
            _ => false,
        };
    }

    internal static string? Text(string? value, string? current = null) => value is null ? current : value.Length == 0 ? null : value;

    internal static string RequiredText(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value;
    }

    internal static void RequireChanges(params object?[] values)
    {
        if (values.All(value => value is null)) throw new ArgumentException("Supply at least one property to change.");
    }

    internal static T Get<T>(IEnumerable<T> items, string key, Func<T, string> select, string kind) where T : class =>
        items.FirstOrDefault(item => select(item) == key) ?? throw new ArgumentException($"{kind} not found.");

    internal static T[] Add<T>(T[] items, T item, Func<T, string> select, string kind)
    {
        if (items.Any(existing => select(existing) == select(item))) throw new ArgumentException($"{kind} already exists.");
        return [.. items, item];
    }

    internal static T[] Update<T>(T[] items, string key, Func<T, string> select, string kind, Func<T, T> update) where T : class
    {
        var existing = Get(items, key, select, kind);
        return items.Select(item => ReferenceEquals(item, existing) ? update(item) : item).ToArray();
    }

    internal static T[] Remove<T>(T[] items, string key, Func<T, string> select, string kind) where T : class
    {
        var existing = Get(items, key, select, kind);
        return items.Where(item => !ReferenceEquals(item, existing)).ToArray();
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class SimplicateForms
{
    private const string Form = "elicitForm";
    internal static bool SupportsFormElicitation(this RequestContext<CallToolRequestParams> request) =>
        request.Server.IsMrtrSupported && request.Server.ClientCapabilities?.Elicitation?.Form is not null;

    internal static Task<(Dictionary<string, JsonElement> Answers, ElicitResult? Result)> TryElicitForm(
        this RequestContext<CallToolRequestParams> request, ElicitRequestParams form,
        IReadOnlyDictionary<string, object?>? fallback = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var answer = Review(request, Form, form);
        var values = answer?.Content?.ToDictionary() ?? fallback?.Where(item => item.Value is not null)
            .ToDictionary(item => item.Key, item => JsonSerializer.SerializeToElement(item.Value, JsonSerializerOptions.Web)) ?? [];
        return Task.FromResult((values, answer));
    }

    internal static T Elicit<T>(this RequestContext<CallToolRequestParams> request, T seed,
        IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>? overrides = null, string? message = null) where T : class, new()
    {
        var key = char.ToLowerInvariant(typeof(T).Name[0]) + typeof(T).Name[1..];
        var form = request.Params?.InputResponses is not null ? new ElicitRequestParams { Message = "Review Simplicate details." }
            : ElicitFormExtensions.CreateElicitRequestParamsForType(seed, overrides, message);
        var answer = Review(request, key, form);
        if (answer is null) return seed;
        try { return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(answer.Content)) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    internal static async Task<CallToolResult> ConfirmAndDeleteAsync<T>(this RequestContext<CallToolRequestParams> request,
        T seed, Func<T, string?> name, string target, Func<CancellationToken, Task> delete, string success, CancellationToken ct) where T : class, new()
    {
        if (request.SupportsFormElicitation() || request.Params?.InputResponses is not null || request.Params?.RequestState is not null)
        {
            var answer = request.Elicit(seed, message: $"Type the exact ID to confirm deletion: {target}");
            if (!string.Equals(name(answer)?.Trim(), target, StringComparison.Ordinal))
                return LocalToolSupport.Text("The confirmation did not match the ID. Nothing was deleted.", error: true);
        }
        ct.ThrowIfCancellationRequested();
        await delete(ct);
        return LocalToolSupport.Text(success);
    }

    private static ElicitResult? Review(RequestContext<CallToolRequestParams> request, string key, ElicitRequestParams form)
    {
        var call = request.Params!;
        if (call.RequestState is null && call.InputResponses is null && !request.SupportsFormElicitation()) return null;
        var services = request.Services!;
        var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        var credentials = (SimplicateCredentials)http.Items[SimplicateHosting.AccessKey]!;
        var owner = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Route = http.Request.Path.Value, Tenant = http.User.FindFirst("tid")?.Value, User = http.User.FindFirst("oid")?.Value,
            credentials.Key, credentials.Secret, Tool = call.Name, Input = key,
            Arguments = call.Arguments?.OrderBy(item => item.Key, StringComparer.Ordinal),
        });
        var protector = services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Streaik.Simplicate.Form.v1", Convert.ToHexString(SHA256.HashData(owner))).ToTimeLimitedDataProtector();
        if (call.RequestState is not null || call.InputResponses is not null)
        {
            if (call.RequestState is not { Length: > 0 and <= 32768 } state || call.InputResponses?.Count != 1 ||
                !call.InputResponses.TryGetValue(key, out var input)) throw Invalid();
            try
            {
                var contract = JsonSerializer.Deserialize<FormContract>(protector.Unprotect(state)) ?? throw Invalid();
                var result = input.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
                if (result?.Action is "cancel" or "decline") throw new McpException("The Simplicate review was not accepted. Nothing was changed.");
                if (result is not { Action: "accept", Content: { } values } || contract.Required.Any(field => !values.ContainsKey(field)) ||
                    values.Keys.Any(field => !contract.Fields.Contains(field, StringComparer.Ordinal))) throw Invalid();
                return result;
            }
            catch (Exception exception) when (exception is CryptographicException or JsonException) { throw Invalid(); }
        }

        form.Mode = "form";
        var schema = form.RequestedSchema!;
        var stateToken = protector.Protect(JsonSerializer.Serialize(new FormContract([.. schema.Properties.Keys], [.. schema.Required ?? []])), TimeSpan.FromMinutes(20));
        throw new InputRequiredException(new Dictionary<string, InputRequest> { [key] = InputRequest.ForElicitation(form) }, requestState: stateToken);
    }

    internal static bool IsResuming(this RequestContext<CallToolRequestParams> request) =>
        request.Params?.RequestState is not null || request.Params?.InputResponses is not null;

    private static McpException Invalid() => new("Invalid or expired Simplicate review. Nothing was changed.");
    private sealed record FormContract(string[] Fields, string[] Required);
}

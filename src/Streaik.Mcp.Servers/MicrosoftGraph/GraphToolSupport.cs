using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using Microsoft.Graph.Beta.Models.ODataErrors;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphToolSupport
{
    internal static readonly JsonSerializerOptions OutputJson = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    internal static async Task<CallToolResult> WithExceptionCheck(Func<Task<CallToolResult>> execute, string? secret = null)
    {
        try { return await execute(); }
        catch (InputRequiredException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (McpException) { throw; }
        catch (ODataError ex) { return Error(GraphErrors.Describe(ex, secret)); }
        catch (ApiException ex) { return Error(GraphFailure(ex.ResponseStatusCode)); }
        catch (HttpRequestException ex) { return Error(GraphFailure((int?)ex.StatusCode)); }
        catch (Exception ex) when (ex is ValidationException or ArgumentException or ToolElicitationException or GraphToolException or DelegatedFileException)
        { return Error(ex.Message); }
        catch (FormatException) { return Error("A supplied Microsoft Graph tool value is not in the expected format."); }
        catch (Exception) { return Error("The Microsoft Graph tool could not complete the operation."); }
    }

    internal static string GraphFailure(int? code) => code switch
    {
        401 or 403 => "Microsoft Graph denied delegated access. Check the signed-in user's permissions and consent.",
        404 => "Microsoft Graph could not find the requested item.",
        405 or 501 => "Microsoft Graph does not support this operation for the requested item.",
        429 => "Microsoft Graph is busy. Try again later.",
        > 0 => $"Microsoft Graph rejected the operation (HTTP {code}).",
        _ => "Microsoft Graph could not complete the operation.",
    };

    internal static Task<CallToolResult> WithOboGraphClient(this RequestContext<CallToolRequestParams> context,
        Func<GraphServiceClient, Task<CallToolResult>> execute, string? secret = null) => WithExceptionCheck(async () =>
    {
        // Kiota encodes IDs as path segments. Do not allow URI dot segments to change the resource.
        if (context.Params?.Arguments is { } arguments)
            foreach (var (name, value) in arguments)
                if (name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: > 0 } id)
                    ValidateId(id);

        using var graph = await context.Services!.GetRequiredService<GraphToolSession>().GetGraphAsync(CancellationToken.None);
        return await execute(graph);
    }, secret);

    internal static string ValidateId(string id) => id is not ("." or "..") && id.Length <= 4096 &&
        !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl)
        ? id : throw new ValidationException("A Microsoft Graph item ID is invalid.");

    internal static async Task<CallToolResult> WithStructuredContent<T>(this RequestContext<CallToolRequestParams> _, Func<Task<T?>> execute)
    {
        var result = await execute();
        return new() { StructuredContent = result is null ? null : JsonSerializer.SerializeToElement(result, OutputJson) };
    }

    internal static CallToolResult Text(string text) => new() { Content = [new TextContentBlock { Text = text }] };
    private static CallToolResult Error(string text) => new() { IsError = true, Content = [new TextContentBlock { Text = text }] };

    internal static EmailAddress ToEmailAddress(this string email) => new() { Address = email.Trim() };
    internal static Recipient ToRecipient(this string email) => new() { EmailAddress = email.ToEmailAddress() };
    internal static DateTimeTimeZone ToDateTimeTimeZone(this DateTimeOffset date) => new()
    {
        DateTime = date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), TimeZone = "UTC",
    };

    internal static EmbeddedResourceBlock ToJsonContentBlock<T>(this T value, string uri) => new()
    {
        Resource = new TextResourceContents { Uri = uri, MimeType = "application/json", Text = JsonSerializer.Serialize(value, OutputJson) },
    };

    internal static CallToolResult ToCallToolResult(this ContentBlock content) => new() { Content = [content] };

    internal static Task SendProgressNotificationAsync(this McpServer server, RequestContext<CallToolRequestParams> context,
        int progressCounter, string message, int total, CancellationToken cancellationToken) => context.Params?.ProgressToken is { } token
        ? server.SendNotificationAsync("notifications/progress", new ProgressNotificationParams
        {
            ProgressToken = token,
            Progress = new() { Progress = progressCounter, Total = total, Message = message },
        }, cancellationToken: cancellationToken) : Task.CompletedTask;

    internal static T Elicit<T>(this RequestContext<CallToolRequestParams> context, T defaults,
        CancellationToken ct = default, string? message = null, T? noFormFallback = null,
        string? targetId = null, string? secretArgument = null, bool preserveOmittedValues = false,
        Func<T, string?>? confirmRemoval = null, string? confirmationDescription = null) where T : class, new()
    {
        var type = typeof(T);
        var fields = type.GetProperties().ToDictionary(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name);
        var key = char.ToLowerInvariant(type.Name[0]) + type.Name[1..];
        var description = type.GetCustomAttribute<DescriptionAttribute>()?.Description ?? $"Review the details for {type.Name}.";
        var schema = new ElicitRequestParams.RequestSchema
        {
            Properties = fields.ToDictionary(field => field.Key, field => Schema(field.Value, defaults)),
            Required = fields.Where(field => field.Value.IsDefined(typeof(RequiredAttribute))).Select(field => field.Key).ToList(),
        };
        const string confirmation = "confirmation";
        if (confirmRemoval is not null)
            schema.Properties.Add(confirmation, new ElicitRequestParams.StringSchema { Title = "Confirm removal", Description = confirmationDescription, MaxLength = 8192 });
        var values = context.ElicitForm(key, message is null ? description : string.Format(CultureInfo.InvariantCulture, description, message),
            schema, ct, context.ElicitationStateSuffix(message, targetId, secretArgument));
        if (values is null)
            return noFormFallback ?? defaults;
        var input = preserveOmittedValues ? defaults : new T();
        foreach (var (name, value) in values)
        {
            if (confirmRemoval is not null && name == confirmation) continue;
            var field = fields[name];
            try
            {
                var fieldType = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
                object? parsed;
                if (fieldType.IsEnum)
                {
                    var text = value.GetString();
                    var choice = fieldType.GetFields(BindingFlags.Public | BindingFlags.Static)
                        .SingleOrDefault(option => string.Equals(text, EnumValue(option), StringComparison.Ordinal));
                    parsed = choice?.GetValue(null) ?? throw new JsonException();
                }
                else if (fieldType == typeof(Dictionary<string, JsonElement>))
                    parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(value.GetString()!, OutputJson);
                else parsed = value.Deserialize(field.PropertyType, OutputJson);
                if (parsed is null && schema.Required.Contains(name)) throw new JsonException();
                if (parsed is string textValue && (field.GetCustomAttribute<MaxLengthAttribute>() is { } limit && textValue.Length > limit.Length ||
                    field.GetCustomAttribute<MinLengthAttribute>() is { } minimum && textValue.Length < minimum.Length)) throw new JsonException();
                field.SetValue(input, parsed);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            { throw new ToolElicitationException($"Invalid elicitation value for {name}."); }
        }
        if (confirmRemoval?.Invoke(input) is { } expected &&
            (!values.TryGetValue(confirmation, out var entered) || entered.ValueKind != JsonValueKind.String ||
                !string.Equals(entered.GetString(), expected, StringComparison.Ordinal)))
            throw new ToolElicitationException("The confirmation did not match the removal target. Nothing was deleted.");
        return input;
    }

    // Bind a resumed form to the original tool arguments and any resolved confirmation target.
    internal static string ElicitationStateSuffix(this RequestContext<CallToolRequestParams> context,
        string? message = null, string? targetId = null, string? secretArgument = null)
    {
        var arguments = context.Params?.Arguments?.Where(pair => pair.Key != secretArgument).OrderBy(pair => pair.Key, StringComparer.Ordinal);
        var binding = targetId is null ? JsonSerializer.Serialize(new { arguments, message })
            : JsonSerializer.Serialize(new { arguments, message, targetId });
        return ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
    }

    internal static Task<(T, CallToolResult?, ElicitResult?)> TryElicit<T>(this RequestContext<CallToolRequestParams> context,
        T defaults, CancellationToken ct) where T : class, new() => Task.FromResult<(T, CallToolResult?, ElicitResult?)>((context.Elicit(defaults, ct), null, null));

    internal static async Task<CallToolResult> ConfirmAndDeleteAsync<T>(this RequestContext<CallToolRequestParams> context,
        string expected, Func<CancellationToken, Task> execute, string success, CancellationToken ct, string? targetId = null,
        bool exactMatch = false) where T : class, IHasName, new()
    {
        var confirmation = context.Elicit(new T(), ct, expected, noFormFallback: new T { Name = expected }, targetId: targetId);
        if (!(exactMatch ? string.Equals(confirmation.Name, expected, StringComparison.Ordinal) :
            string.Equals(confirmation.Name?.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase)))
            return Error("Confirmation did not match the item ID. Nothing was deleted.");
        await execute(ct);
        return Text(success);
    }

    private static string EnumValue(FieldInfo field) => field.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? field.Name;

    private static ElicitRequestParams.PrimitiveSchemaDefinition Schema(PropertyInfo field, object defaults)
    {
        var type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
        var value = field.GetValue(defaults);
        var description = field.GetCustomAttribute<DescriptionAttribute>()?.Description;
        if (type.IsEnum)
            return new ElicitRequestParams.TitledSingleSelectEnumSchema
            {
                Title = field.Name, Description = description,
                Default = value is not null && type.GetField(value.ToString()!) is { } option ? EnumValue(option) : null,
                OneOf = type.GetFields(BindingFlags.Public | BindingFlags.Static).Select(option => new ElicitRequestParams.EnumSchemaOption
                { Title = option.GetCustomAttribute<DisplayAttribute>()?.Name ?? option.Name, Const = EnumValue(option) }).ToArray(),
            };
        if (type == typeof(bool))
            return new ElicitRequestParams.BooleanSchema { Title = field.Name, Description = description, Default = (bool?)value };
        if (type == typeof(int))
            return new ElicitRequestParams.NumberSchema { Title = field.Name, Description = description, Default = (int?)value };
        if (type == typeof(double))
            return new ElicitRequestParams.NumberSchema { Title = field.Name, Description = description, Default = (double?)value };
        return new ElicitRequestParams.StringSchema
        {
            Title = field.Name, Description = description,
            Format = type == typeof(Uri) ? "uri" : type == typeof(DateTimeOffset) || type == typeof(DateTime) ? "date-time" : null,
            Default = value switch
            {
                DateTimeOffset time => time.ToString("O"), DateTime time => time.ToString("O"),
                Dictionary<string, JsonElement> json => JsonSerializer.Serialize(json), _ => value?.ToString(),
            },
            MinLength = field.GetCustomAttribute<MinLengthAttribute>()?.Length,
            MaxLength = field.GetCustomAttribute<MaxLengthAttribute>()?.Length,
        };
    }
}

internal interface IHasName { string Name { get; set; } }

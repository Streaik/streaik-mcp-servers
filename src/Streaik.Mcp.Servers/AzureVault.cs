using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers;

public static partial class AzureVault
{
    public const string ServerId = "azure-vault";
    public const string ScopeTarget = ".vault.azure.net";
    public const string Scope = "https://vault.azure.net/.default";
    internal const string ClientName = "mcp-azure-vault";
    private const string Api = "?api-version=7.4";
    private const string Learn = "https://learn.microsoft.com/api/search?search=%22Azure%20Key%20Vault%20REST%20API%22&locale=en-us&$select=url,title";

    [Description("Create a new Azure Key Vault secret or create a new version for an existing secret name using OBO authentication. Returns structured Key Vault metadata.")]
    [McpServerTool(Title = "Azure Vault secret set", Name = "azure_vault_secret_set", ReadOnly = false, OpenWorld = true)]
    public static async Task<CallToolResult> Set(
        IServiceProvider services,
        [Description("Azure Key Vault URI, for example https://my-vault.vault.azure.net/")] string vaultUri,
        [Description("Secret name.")] string secretName,
        [Description("Secret value. Using an existing secret name creates a new secret version.")] string secretValue,
        [Description("Optional content type.")] string? contentType = null,
        [Description("Optional enabled flag. When omitted, Azure default behavior is used.")] bool? enabled = null,
        [Description("Optional not-before timestamp in ISO 8601 UTC format.")] string? notBeforeUtc = null,
        [Description("Optional expires-on timestamp in ISO 8601 UTC format.")] string? expiresOnUtc = null,
        [Description("Optional tags as comma-separated key=value pairs.")] string? tagsCsv = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretValue)) throw new ValidationException("secretValue is required.");
        var origin = Origin(vaultUri);
        var body = Properties(contentType, enabled, notBeforeUtc, expiresOnUtc, tagsCsv);
        body["value"] = secretValue;
        var json = await SendAsync(services, HttpMethod.Put, new(origin, $"secrets/{Segment(secretName)}{Api}"), body, cancellationToken);
        return Result(vaultUri, origin, secretName, null, json);
    }

    [Description("Update Azure Key Vault metadata on an existing secret version using OBO authentication. This updates secret properties only and does not change the secret value.")]
    [McpServerTool(Title = "Azure Vault secret version update", Name = "azure_vault_secret_version_update", ReadOnly = false, OpenWorld = true)]
    public static async Task<CallToolResult> Update(
        IServiceProvider services,
        [Description("Azure Key Vault URI, for example https://my-vault.vault.azure.net/")] string vaultUri,
        [Description("Secret name.")] string secretName,
        [Description("Secret version to update.")] string secretVersion,
        [Description("Optional content type.")] string? contentType = null,
        [Description("Optional enabled flag.")] bool? enabled = null,
        [Description("Optional not-before timestamp in ISO 8601 UTC format.")] string? notBeforeUtc = null,
        [Description("Optional expires-on timestamp in ISO 8601 UTC format.")] string? expiresOnUtc = null,
        [Description("Optional tags as comma-separated key=value pairs. When provided, replaces the version tags.")] string? tagsCsv = null,
        CancellationToken cancellationToken = default)
    {
        var origin = Origin(vaultUri);
        var body = Properties(contentType, enabled, notBeforeUtc, expiresOnUtc, tagsCsv);
        var json = await SendAsync(services, HttpMethod.Patch, new(origin, $"secrets/{Segment(secretName)}/{Segment(secretVersion)}{Api}"), body, cancellationToken);
        return Result(vaultUri, origin, secretName, secretVersion, json);
    }

    internal static async ValueTask<ReadResourceResult> ReadAsync(RequestContext<ReadResourceRequestParams> context, CancellationToken ct)
    {
        var raw = context.Params?.Uri;
        if (raw is null || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (raw != Learn && !IsVaultRead(uri)))
            throw new McpProtocolException("Invalid Azure Key Vault resource URI.", McpErrorCode.InvalidParams);

        try
        {
            var json = await SendAsync(context.Services!, HttpMethod.Get, uri, null, ct, includeToken: raw != Learn);
            return new() { Contents = [new TextResourceContents { Uri = raw, MimeType = "application/json", Text = json.ToJsonString() }] };
        }
        catch (UnauthorizedAccessException) { throw new McpProtocolException("Azure Key Vault delegated access was not granted.", McpErrorCode.InvalidParams); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or ValidationException or InvalidOperationException)
        { throw new McpProtocolException("The Azure Key Vault resource could not be read.", McpErrorCode.InternalError); }
    }

    private static bool IsVaultRead(Uri uri)
    {
        if (!IsVault(uri)) return false;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        if (!query.TryGetValue("api-version", out var version) || version.Count != 1 || version[0] != "7.4" ||
            query.Keys.Any(key => key is not ("api-version" or "$skiptoken" or "maxresults"))) return false;
        var segments = uri.AbsolutePath.TrimStart('/').Split('/');
        if (!segments.All(value => SafeSegment().IsMatch(value))) return false;
        return segments is ["secrets" or "deletedsecrets" or "certificates" or "keys"] or
            ["secrets" or "deletedsecrets" or "certificates" or "keys", _] or ["secrets", _, _] or ["keys", _, "versions"];
    }

    private static Uri Origin(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsVault(uri) &&
        uri.AbsolutePath == "/" && uri.Query.Length == 0 ? uri : throw new ValidationException("Supply an HTTPS Azure Key Vault origin.");

    private static bool IsVault(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0 && VaultHost().IsMatch(uri.IdnHost) && !uri.OriginalString.Contains('\\');

    internal static bool OwnsResource(Uri uri) => uri.AbsoluteUri == Learn || IsVault(uri);

    private static string Segment(string value) => SafeSegment().IsMatch(value) ? value : throw new ValidationException("Invalid Key Vault name or version.");

    private static async Task<JsonObject> SendAsync(IServiceProvider services, HttpMethod method, Uri uri, JsonObject? body,
        CancellationToken ct, bool includeToken = true)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = body is null ? null : JsonContent.Create(body) };
        if (includeToken)
        {
            if (!IsVault(uri) || services.GetService<IMcpOnBehalfOf>() is not { } obo) throw new UnauthorizedAccessException();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await obo.GetAccessTokenAsync(ScopeTarget, ct));
        }
        var bytes = await ProviderToolSupport.Send(services, ClientName, request, 4 * 1024 * 1024, ct);
        return JsonNode.Parse(bytes) as JsonObject ?? throw new ValidationException("Key Vault returned an invalid response.");
    }

    private static JsonObject Properties(string? contentType, bool? enabled, string? notBeforeUtc, string? expiresOnUtc, string? tagsCsv)
    {
        var body = new JsonObject();
        var attributes = new JsonObject();
        if (enabled is not null) attributes["enabled"] = enabled.Value;
        if (notBeforeUtc is not null) attributes["nbf"] = UnixTime(notBeforeUtc, "notBeforeUtc");
        if (expiresOnUtc is not null) attributes["exp"] = UnixTime(expiresOnUtc, "expiresOnUtc");
        if (attributes.Count > 0) body["attributes"] = attributes;
        if (contentType is not null) body["contentType"] = contentType.Trim();
        if (tagsCsv is not null)
        {
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in tagsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var kv = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                if (kv.Length != 2 || kv.Any(string.IsNullOrEmpty)) throw new ValidationException("tagsCsv must contain key=value pairs.");
                tags[kv[0]] = kv[1];
            }
            body["tags"] = JsonSerializer.SerializeToNode(tags);
        }
        return body;
    }

    private static JsonNode? UnixTime(string value, string field) => string.IsNullOrWhiteSpace(value) ? null :
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? JsonValue.Create(parsed.ToUnixTimeSeconds()) : throw new ValidationException($"{field} must be an ISO 8601 date/time value.");

    private static CallToolResult Result(string vaultUri, Uri origin, string name, string? version, JsonObject response)
    {
        var set = version is null;
        version ??= response["id"]?.GetValue<string>().Split('/').LastOrDefault();
        var result = new JsonObject
        {
            ["provider"] = "azure-key-vault", ["operation"] = set ? "set-secret" : "update-secret-properties",
            ["vaultUri"] = vaultUri, ["host"] = origin.Host, ["secretName"] = name, ["secretVersion"] = version,
        };
        foreach (var field in new[] { "contentType", "managed", "tags" })
            if (response[field] is { } value) result[field] = value.DeepClone();
        if (response["attributes"] is JsonObject attributes)
        {
            foreach (var field in new[] { "enabled", "recoverableDays", "recoveryLevel" })
                if (attributes[field] is { } value) result[field] = value.DeepClone();
            foreach (var (source, target) in new[] { ("nbf", "notBefore"), ("exp", "expiresOn"), ("created", "createdOn"), ("updated", "updatedOn") })
                if (attributes[source] is JsonValue value && value.TryGetValue<long>(out var epoch) && epoch is >= -62135596800 and <= 253402300799)
                    result[target] = DateTimeOffset.FromUnixTimeSeconds(epoch).ToString("O", CultureInfo.InvariantCulture);
        }
        return LocalToolSupport.Structured(result);
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{1,22}[a-z0-9]\.vault\.azure\.net\z", RegexOptions.CultureInvariant)]
    private static partial Regex VaultHost();
    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSegment();
}

using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers.MicrosoftGraph;

namespace Streaik.Mcp.Servers.SharePoint;

/// <summary>Classic SharePoint REST transports and tool registrations for protected MCP hosts.</summary>
public static class SharePointMcpTools
{
    public const string ScopeKey = ".sharepoint.com";
    public const string ScopeTemplate = "https://{tenantName}.sharepoint.com/.default";
    public const string HttpClientName = "StreaikMcpSharePointRest";

    public static bool IsClassicServer(string id) => id is "sharepoint-pages" or "sharepoint-rest";

    public static void AddServices(IServiceCollection services) => services.AddHttpClient(HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
    }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

    public static McpServerPrimitiveCollection<McpServerTool> Create(string id, IList<Icon>? icons)
    {
        var type = id switch
        {
            "sharepoint-pages" => typeof(SharePointPages),
            "sharepoint-rest" => typeof(SharePointREST),
            _ => throw new ArgumentOutOfRangeException(nameof(id)),
        };
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(method => method.IsDefined(typeof(McpServerToolAttribute))))
        {
            var tool = McpServerTool.Create(method);
            tool.ProtocolTool.Icons = icons;
            tools.Add(tool);
        }
        return tools;
    }

    public static bool TryUri(string input, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        return input.Length <= 8192 && !input.Contains('\\') && !input.Any(char.IsControl) &&
            Uri.TryCreate(input, UriKind.Absolute, out uri) &&
            uri is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } &&
            uri.IdnHost.EndsWith(ScopeKey, StringComparison.Ordinal) && uri.IdnHost.Count(c => c == '.') == 2;
    }

    internal static Uri SiteUri(string input)
    {
        if (!TryUri(input, out var uri) || uri.Query.Length != 0 || !SafeSitePath(uri))
            throw new ValidationException("Use an HTTPS SharePoint or OneDrive for Business site URL without a query or fragment.");
        return uri;
    }

    internal static Uri FileUri(string input) => TryUri(input, out var uri) && uri.Query.Length == 0
        ? uri : throw new ValidationException("Use an HTTPS SharePoint file URL without a query or fragment.");

    private static bool SafeSitePath(Uri uri) => uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).All(part =>
        part is not ("." or "..") && !part.Equals("_api", StringComparison.OrdinalIgnoreCase) &&
        part.IndexOfAny(['\\', '/', '%', '?', '#']) < 0 && !part.Any(char.IsControl));

    internal static async Task<HttpClient> OpenClientAsync(IServiceProvider services, Uri uri, CancellationToken ct)
    {
        string token;
        try { token = await services.GetRequiredService<IMcpOnBehalfOf>().GetAccessTokenAsync(uri.IdnHost, ct); }
        catch (InvalidOperationException ex) { throw new UnauthorizedAccessException(AccessError, ex); }
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static async ValueTask<ReadResourceResult> ReadResourceAsync(IServiceProvider services, Uri uri, string input, string? mimeType, CancellationToken ct)
    {
        if (!TryUri(uri.AbsoluteUri, out _) || !uri.AbsolutePath.Contains("/_api/", StringComparison.Ordinal))
            throw new McpProtocolException("Resource not found in this MCP catalog.", McpErrorCode.ResourceNotFound);
        try
        {
            using var client = await OpenClientAsync(services, uri, ct);
            var binary = mimeType == "application/octet-stream";
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd(binary ? "*/*" : "application/json;odata=nometadata");
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new McpProtocolException("SharePoint could not find this resource.", McpErrorCode.ResourceNotFound);
            response.EnsureSuccessStatusCode();
            if (PublicWebResources.CsvMediaType(response.Content.Headers, new Uri(input)) is { } csvMime)
                return new() { Contents = [BlobResourceContents.FromBytes(await response.Content.ReadAsByteArrayAsync(ct), input, csvMime)] };
            ResourceContents content = binary
                ? BlobResourceContents.FromBytes(await response.Content.ReadAsByteArrayAsync(ct), input, response.Content.Headers.ContentType?.ToString() ?? mimeType)
                : new TextResourceContents { Uri = input, MimeType = mimeType, Text = await response.Content.ReadAsStringAsync(ct) };
            return new() { Contents = [content] };
        }
        catch (UnauthorizedAccessException) { throw new McpProtocolException(AccessError, McpErrorCode.InternalError); }
        catch (HttpRequestException ex) { throw new McpProtocolException(HttpError(ex), McpErrorCode.InternalError); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new McpProtocolException("SharePoint did not respond before the resource read timed out.", McpErrorCode.InternalError); }
    }

    public static ValueTask<ReadResourceResult> ReadFileLinkAsync(IServiceProvider services, Uri uri, string input, CancellationToken ct)
    {
        // Convert a direct file path into a GET on the same tenant. The classic server does not gain arbitrary REST access.
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (uri.Query.Length != 0 || !SafeSitePath(uri) || !Path.HasExtension(path))
            throw new McpProtocolException("Use a direct SharePoint file URL or one of this server's REST resource templates.", McpErrorCode.ResourceNotFound);
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        var site = parts is ["sites" or "teams" or "personal", _, _, ..] ? $"/{parts[0]}/{parts[1]}" : "";
        var argument = Uri.EscapeDataString($"'{path.Replace("'", "''", StringComparison.Ordinal)}'");
        var endpoint = new Uri($"{uri.GetLeftPart(UriPartial.Authority)}{site}/_api/web/GetFileByServerRelativePath(decodedurl=@file)/$value?@file={argument}");
        return ReadResourceAsync(services, endpoint, input, "application/octet-stream", ct);
    }

    internal static async Task<CallToolResult> RunAsync(Func<Task<object>> execute, CancellationToken ct)
    {
        try { return new() { StructuredContent = JsonSerializer.SerializeToElement(await execute(), GraphToolSupport.OutputJson) }; }
        catch (InputRequiredException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Error("The SharePoint request timed out."); }
        catch (UnauthorizedAccessException) { return Error(AccessError); }
        catch (HttpRequestException ex) { return Error(HttpError(ex)); }
        catch (Exception ex) when (ex is ValidationException or ArgumentException or ToolElicitationException or InvalidOperationException)
        { return Error(ex.Message); }
        catch (Exception ex) when (ex is JsonException or FormatException) { return Error("SharePoint returned an unexpected response or received an invalid value."); }
    }

    private const string AccessError = "SharePoint delegated access was not granted. Check the configured SharePoint tenant, permissions, and consent.";
    private static string HttpError(HttpRequestException ex) => ex.StatusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AccessError,
        { } status => $"SharePoint rejected the operation (HTTP {(int)status}).",
        _ => "SharePoint could not complete the request.",
    };

    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Providers;

namespace Streaik.Mcp.Servers.Rijksoverheid;

internal sealed class OmgevingswetClient(IHttpClientFactory clients, IProviderCredentials credentials, IHttpContextAccessor context)
{
    internal const string ClientName = "mcp-omgevingswet";
    internal const string InformationServer = "rijksoverheid-omgevingsinformatie";
    internal const string PlansServer = "rijksoverheid-ruimtelijke-plannen";
    internal const string RdNew = "http://www.opengis.net/def/crs/EPSG/0/28992";
    internal static readonly Uri InformationApi = new("https://service.omgevingswet.overheid.nl/publiek/omgevingsinformatie/api/ontsluiten/v2/");
    internal static readonly Uri PlansApi = new("https://ruimte.omgevingswet.overheid.nl/ruimtelijke-plannen/api/opvragen/v4/");

    private static Uri Api(string server) => server switch
    {
        InformationServer => InformationApi,
        PlansServer => PlansApi,
        _ => throw new ArgumentException("Unknown Omgevingswet server.", nameof(server)),
    };

    private static Uri ValidateUri(string server, string input)
    {
        var root = Api(server);
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.IdnHost != root.IdnHost ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.AbsolutePath.StartsWith(root.AbsolutePath, StringComparison.Ordinal))
            throw new ArgumentException("Resource URL must be within this server's production API base path.");

        foreach (var segment in uri.AbsolutePath.Split('/'))
        {
            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '%']) >= 0 || decoded.Any(char.IsControl))
                throw new ArgumentException("Ambiguous API resource path.");
        }
        return uri;
    }

    internal static string ValidateCrs(string crs) => crs is "epsg:4258" or "epsg:28992" ? crs
        : throw new ArgumentException("CRS must be epsg:4258 (ETRS89 longitude/latitude) or epsg:28992 (RD New metres).");

    internal static async ValueTask<ReadResourceResult> ReadResourceAsync(string server, RequestContext<ReadResourceRequestParams> request, CancellationToken ct)
    {
        var input = request.Params?.Uri ?? "";
        try
        {
            var client = request.Services!.GetRequiredService<OmgevingswetClient>();
            return new() { Contents = [await client.GetAsync(server, input, ct)] };
        }
        catch (ArgumentException ex)
        {
            throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new McpProtocolException("The Omgevingswet resource was not found.", McpErrorCode.ResourceNotFound);
        }
        catch (HttpRequestException ex)
        {
            throw new McpProtocolException(StatusMessage(ex), McpErrorCode.InternalError);
        }
    }

    private async Task<TextResourceContents> GetAsync(string server, string input, CancellationToken ct)
    {
        var uri = ValidateUri(server, input);
        var key = RequireKey(server);
        var crs = server == PlansServer ? ResourceCrs() : null;
        using var client = clients.CreateClient(ClientName);
        for (var redirects = 0; ; redirects++)
        {
            using var request = CreateRequest(HttpMethod.Get, uri, key, crs);
            using var response = await client.SendAsync(request, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirects >= 3 || response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var target))
                    throw new HttpRequestException("Invalid or excessive Omgevingswet redirect.");
                uri = ValidateUri(server, target.AbsoluteUri);
                continue;
            }

            response.EnsureSuccessStatusCode();
            return new TextResourceContents
            {
                Uri = input,
                MimeType = response.Content.Headers.ContentType?.MediaType ?? "application/json",
                Text = await response.Content.ReadAsStringAsync(ct),
            };
        }
    }

    internal async Task<JsonNode> PostAsync(string server, string path, JsonObject body, OmgevingswetQuery? query = null,
        string? contentCrs = null, string? acceptCrs = null, CancellationToken cancellationToken = default)
    {
        var uri = ValidateUri(server, Api(server).AbsoluteUri + path.TrimStart('/') + (query?.ToString() ?? ""));
        using var client = clients.CreateClient(ClientName);
        using var request = CreateRequest(HttpMethod.Post, uri, RequireKey(server), acceptCrs);
        request.Content = JsonContent.Create(body);
        if (contentCrs is not null) request.Headers.Add("Content-Crs", contentCrs);
        using var response = await client.SendAsync(request, cancellationToken);
        // POST operations are never replayed, even when the upstream returns a redirect.
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))
            ?? throw new JsonException("The API returned an empty JSON response.");
    }

    internal static async Task<CallToolResult> CallAsync(Func<Task<JsonNode>> send, CancellationToken ct)
    {
        try { return LocalToolSupport.Structured(await send()); }
        catch (ArgumentException ex) { return LocalToolSupport.Text(ex.Message, error: true); }
        catch (HttpRequestException ex) { return LocalToolSupport.Text(StatusMessage(ex), error: true); }
        catch (JsonException) { return LocalToolSupport.Text("Omgevingswet returned invalid JSON.", error: true); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return LocalToolSupport.Text("The Omgevingswet API request timed out.", error: true);
        }
    }

    private static string StatusMessage(HttpRequestException error) => error.StatusCode is { } status
        ? $"The Omgevingswet API returned HTTP {(int)status}."
        : "The Omgevingswet API request failed.";

    private string RequireKey(string server) => credentials.GetApiKey(server)
        ?? throw new ArgumentException("Supply your Omgevingswet API key in the X-Api-Key request header.");

    private string ResourceCrs()
    {
        if (context.HttpContext?.Request.Headers.TryGetValue("Accept-Crs", out var values) != true)
            return "epsg:4258";
        if (values.Count != 1) throw new ArgumentException("Supply at most one Accept-Crs header.");
        var value = values[0];
        return string.IsNullOrWhiteSpace(value) ? "epsg:4258" : ValidateCrs(value);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, string key, string? acceptCrs)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-Api-Key", key);
        var mediaType = uri.AbsolutePath.EndsWith(".yaml", StringComparison.Ordinal) ? "application/yaml"
            : uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) || Path.GetFileName(uri.AbsolutePath) is
                "crss" or "info" or "health" or "app-info" or "app-health" ||
                uri.AbsolutePath.EndsWith("/onderwerpen/_zoek", StringComparison.Ordinal)
                ? "application/json" : "application/hal+json";
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        if (acceptCrs is not null) request.Headers.Add("Accept-Crs", acceptCrs);
        return request;
    }
}

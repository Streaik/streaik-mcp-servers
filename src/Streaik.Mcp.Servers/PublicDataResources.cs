using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Providers;

namespace Streaik.Mcp.Servers;

internal static class PublicDataResources
{
    internal const string ClientName = "mcp-public-data";
    internal const string PixabayClientName = "mcp-pixabay";
    private const string PixabayQueryParameter = "key";
    private static readonly HttpRequestOptionsKey<string> PixabayKey = new("Streaik.PixabayKey");
    internal const string EpOnlineServer = "ep-online";
    internal static readonly Uri EcbApi = new("https://data-api.ecb.europa.eu/service/");
    internal static readonly Uri EpOnlineApi = new("https://public.ep-online.nl/api/v4/");
    internal static readonly Uri TweedeKamerApi = new("https://gegevensmagazijn.tweedekamer.nl/OData/v4/2.0/");
    internal static readonly Uri EKlokApi = new("https://api.eklok.nl/feed");

    internal static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> ReadFrom(Uri api)
        => ReadApis([api]);

    internal static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> ReadApis(Uri[] apis, ApiKey? credential = null)
        => async (request, ct) =>
        {
            var input = request.Params?.Uri ?? "";
            try
            {
                var pixabay = credential?.PixabayQuery == true;
                var uri = ValidateUri(apis, input, exactPath: pixabay);
                if (pixabay && QueryHelpers.ParseQuery(uri.Query.Replace(';', '&')).ContainsKey(PixabayQueryParameter))
                    throw new ArgumentException("Supply your Pixabay API key in the X-Pixabay-Api-Key header, not in the resource URL.");

                var services = request.Services!;
                var key = credential is null ? null : services.GetRequiredService<IProviderCredentials>().GetApiKey(credential.Provider)
                    ?? throw new ArgumentException(credential.MissingKeyMessage);
                if (pixabay && ContainsKey(input, key!))
                    throw new ArgumentException("Do not include your API key in the resource URL.");

                using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(pixabay ? PixabayClientName : ClientName);

                for (var redirects = 0; ; redirects++)
                {
                    using var upstream = new HttpRequestMessage(HttpMethod.Get, uri);
                    if (pixabay) upstream.Options.Set(PixabayKey, key!);
                    if (credential?.UpstreamHeader is { } header)
                        upstream.Headers.TryAddWithoutValidation(header, credential.Scheme is { } scheme ? $"{scheme} {key}" : key);
                    if (credential?.AcceptCrs is { } crs) upstream.Headers.Add("Accept-Crs", crs);
                    using var response = await client.SendAsync(upstream, ct);

                    if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                        HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    {
                        if (pixabay || redirects >= 3 || response.Headers.Location is not { } location ||
                            !Uri.TryCreate(uri, location, out var target) || !apis.Any(api => IsWithinApi(api, target)))
                            throw new HttpRequestException("The upstream API returned an unsupported redirect.");
                        uri = target;
                        continue;
                    }

                    response.EnsureSuccessStatusCode();
                    var contents = pixabay ? await ReadPixabayContentsAsync(input, response.Content, key!, ct)
                        : await ReadContentsAsync(input, response.Content, ct);
                    return new() { Contents = [contents] };
                }
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new McpProtocolException("The upstream resource was not found.", McpErrorCode.ResourceNotFound);
            }
            catch (HttpRequestException ex)
            {
                throw new McpProtocolException(ex.StatusCode is { } status ? $"The upstream API returned HTTP {(int)status}."
                    : "The upstream API request failed.", McpErrorCode.InternalError);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new McpProtocolException("The upstream API request timed out.", McpErrorCode.InternalError);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                throw new McpProtocolException("The upstream response could not be read.", McpErrorCode.InternalError);
            }
        };

    internal sealed record ApiKey(string Provider, string MissingKeyMessage, string? UpstreamHeader = null,
        string? Scheme = null, string? AcceptCrs = null, bool PixabayQuery = false);

    internal sealed class PixabayQueryHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.Options.TryGetValue(PixabayKey, out var key))
                throw new HttpRequestException("A Pixabay API key is required.");

            // Keep the secret-bearing URI below HttpClient logging and request telemetry, at the transport only.
            using var outbound = new HttpRequestMessage(HttpMethod.Get,
                QueryHelpers.AddQueryString(request.RequestUri!.AbsoluteUri, PixabayQueryParameter, key))
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy,
            };
            var response = await base.SendAsync(outbound, ct);
            response.RequestMessage = request;
            return response;
        }
    }

    private static Uri ValidateUri(Uri[] apis, string input, bool exactPath)
    {
        // OData templates contain literal spaces in query expressions; Uri escapes them for the request.
        if (input.Length > 8192 || !input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || input.Contains('\\') || input.Any(char.IsControl) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || !apis.Any(api => IsWithinApi(api, uri, exactPath)))
            throw new ArgumentException("Resource URL must be within this server's HTTPS API.");
        return uri;
    }

    private static bool IsWithinApi(Uri api, Uri uri, bool exactPath = false)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.IdnHost != api.IdnHost ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !(!exactPath && api.AbsolutePath.EndsWith('/') ? uri.AbsolutePath.StartsWith(api.AbsolutePath, StringComparison.Ordinal)
                : uri.AbsolutePath == api.AbsolutePath))
            return false;

        foreach (var segment in uri.Segments)
        {
            var decoded = Uri.UnescapeDataString(segment.TrimEnd('/'));
            if (decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '%']) >= 0 || decoded.Any(char.IsControl)) return false;
        }
        return true;
    }

    private static async Task<ResourceContents> ReadContentsAsync(string uri, HttpContent content, CancellationToken ct)
    {
        var mime = content.Headers.ContentType?.MediaType ?? "application/json";
        var type = mime.ToLowerInvariant();
        // ECB serves several SDMX formats. Tweede Kamer document resources can also be binary.
        if (type.StartsWith("text/", StringComparison.Ordinal) || type is "application/json" or "application/xml" or "application/csv" ||
            type.EndsWith("+json", StringComparison.Ordinal) || type.EndsWith("+xml", StringComparison.Ordinal) ||
            type.EndsWith("+csv", StringComparison.Ordinal))
            return new TextResourceContents { Uri = uri, MimeType = mime, Text = await content.ReadAsStringAsync(ct) };

        return BlobResourceContents.FromBytes(await content.ReadAsByteArrayAsync(ct), uri, mime);
    }

    private static async Task<ResourceContents> ReadPixabayContentsAsync(string uri, HttpContent content, string key, CancellationToken ct)
    {
        // Do not return an upstream echo of the query credential, including JSON-escaped strings or URL values.
        var text = await content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(text);
        if (ContainsKey(text, key) || JsonContainsKey(document.RootElement, key))
            throw new McpProtocolException("The upstream response contained credential data and was not returned.", McpErrorCode.InternalError);

        return new TextResourceContents { Uri = uri, MimeType = "application/json", Text = text };
    }

    private static bool JsonContainsKey(JsonElement element, string key) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsKey(property.Name, key) || JsonContainsKey(property.Value, key)),
        JsonValueKind.Array => element.EnumerateArray().Any(item => JsonContainsKey(item, key)),
        JsonValueKind.String => ContainsKey(element.GetString()!, key),
        _ => false,
    };

    private static bool ContainsKey(string text, string key) => text.Contains(key, StringComparison.Ordinal) ||
        text.Contains('%') && Uri.UnescapeDataString(text).Contains(key, StringComparison.Ordinal);
}

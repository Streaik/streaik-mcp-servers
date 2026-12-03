using System.Net;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Providers;

namespace Streaik.Mcp.Servers;

internal static class PublicDataResources
{
    internal const string ClientName = "mcp-public-data";
    internal const string EpOnlineServer = "ep-online";
    internal static readonly Uri EcbApi = new("https://data-api.ecb.europa.eu/service/");
    internal static readonly Uri EpOnlineApi = new("https://public.ep-online.nl/api/v4/");
    internal static readonly Uri TweedeKamerApi = new("https://gegevensmagazijn.tweedekamer.nl/OData/v4/2.0/");
    internal static readonly Uri EKlokApi = new("https://api.eklok.nl/feed");

    internal static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> ReadFrom(Uri api, string? keyProvider = null)
        => async (request, ct) =>
        {
            var input = request.Params?.Uri ?? "";
            try
            {
                var uri = ValidateUri(api, input);
                var services = request.Services!;
                var key = keyProvider is null ? null : services.GetRequiredService<IProviderCredentials>().GetApiKey(keyProvider)
                    ?? throw new ArgumentException("Supply your raw EP Online API key in the Authorization header, without a Bearer prefix.");
                using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);

                for (var redirects = 0; ; redirects++)
                {
                    using var upstream = new HttpRequestMessage(HttpMethod.Get, uri);
                    // EP Online expects the raw header value, not an HTTP authentication scheme.
                    if (key is not null) upstream.Headers.TryAddWithoutValidation("Authorization", key);
                    using var response = await client.SendAsync(upstream, ct);

                    if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                        HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    {
                        if (redirects >= 3 || response.Headers.Location is not { } location ||
                            !Uri.TryCreate(uri, location, out var target) || !IsWithinApi(api, target))
                            throw new HttpRequestException("The upstream API returned an unsupported redirect.");
                        uri = target;
                        continue;
                    }

                    response.EnsureSuccessStatusCode();
                    return new() { Contents = [await ReadContentsAsync(input, response.Content, ct)] };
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
        };

    private static Uri ValidateUri(Uri api, string input)
    {
        // OData templates contain literal spaces in query expressions; Uri escapes them for the request.
        if (!input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || input.Contains('\\') || input.Any(char.IsControl) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || !IsWithinApi(api, uri))
            throw new ArgumentException("Resource URL must be within this server's HTTPS API.");
        return uri;
    }

    private static bool IsWithinApi(Uri api, Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.IdnHost != api.IdnHost ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !(api.AbsolutePath.EndsWith('/') ? uri.AbsolutePath.StartsWith(api.AbsolutePath, StringComparison.Ordinal)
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
}

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Streaik.Decoders;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Custom;

/// <summary>Host adapter for OBO; receives a scope selected by the resource reader, never an editor-supplied scope.</summary>
public interface ICustomWebAccess
{
    string? SharePointTenant { get; }
    Task<string?> GetTokenAsync(string scope, CancellationToken cancellationToken);
}

public sealed class CustomWebResourceOptions
{
    public const int DefaultPdfDownloadBytes = 32 * 1024 * 1024;
    public int MaxPdfDownloadBytes { get; set; } = DefaultPdfDownloadBytes;
}

public static class CustomWebResources
{
    internal const string Client = "StreaikCustomMcpResources";
    internal const int MaxBytes = PublicWebResources.MaxBytes;

    public static IServiceCollection AddCustomWebResources<TAccess>(this IServiceCollection services) where TAccess : class, ICustomWebAccess
    {
        services.TryAddScoped<ICustomWebAccess, TAccess>();
        services.TryAddScoped<ICustomMcpResourceReader, Reader>();
        services.AddOptions<CustomWebResourceOptions>()
            .Validate(options => options.MaxPdfDownloadBytes is >= MaxBytes and <= 64 * 1024 * 1024,
                "MaxPdfDownloadBytes must be between 8 and 64 MiB.").ValidateOnStart();
        services.AddHttpClient(Client, client => client.Timeout = TimeSpan.FromSeconds(20)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(PublicWebResources.CreateHandler);
        return services;
    }

    internal sealed class Reader(IHttpClientFactory clients, ICustomWebAccess access, IPdfResourceTextExtractor? pdf = null,
        IOptions<CustomWebResourceOptions>? options = null) : ICustomMcpResourceReader
    {
        public ValueTask<ReadResourceResult> ReadAsync(Uri uri, string input, string? mimeType, CancellationToken cancellationToken) =>
            ReadAsync(uri, input, mimeType, default, cancellationToken);

        public async ValueTask<ReadResourceResult> ReadAsync(Uri uri, string input, string? mimeType, ResourceReadPage page, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = limit.Token;
            try
            {
                var target = MicrosoftResourceTarget.Resolve(uri, access.SharePointTenant);
                var token = target.Scope is null ? null : await access.GetTokenAsync(target.Scope, ct)
                    ?? throw Failure("Entra did not grant delegated access to this resource. Check downstream consent and the user's access to the data.");
                using var client = clients.CreateClient(Client);
                if (target.Scope is null)
                {
                    using var publicResponse = await PublicWebResources.GetPublicAsync(client, uri, ct);
                    return await ResultAsync(publicResponse, uri, input, mimeType, page, ct);
                }
                if (target.News is { } news)
                    return await news.ReadAsync(input, page, async (endpoint, cancellation) =>
                    {
                        using var data = await GetAsync(client, target with { Uri = endpoint }, token, cancellation);
                        DemandSuccess(data);
                        using var json = JsonDocument.Parse(await PublicWebResources.ReadBytesAsync(data.Content, MaxBytes, cancellation));
                        return json.RootElement.Clone();
                    }, ct);
                using var response = await GetAsync(client, target, token, ct);
                if (PublicWebResources.IsRedirect(response.StatusCode))
                {
                    var next = response.Headers.Location is { } location && Uri.TryCreate(target.Uri, location, out var absolute) ? absolute : null;
                    if (next is null || !CustomResourceUris.TryHttps(next.AbsoluteUri, out var redirect) ||
                        !(target.GraphDownload && MicrosoftResourceTarget.CanDownload(redirect, access.SharePointTenant)))
                        throw Failure("This MCP resource returned an unapproved redirect.");
                    // Microsoft Graph content/report URLs are short-lived, pre-authorized links. Never forward a token.
                    using var download = await client.GetAsync(redirect, HttpCompletionOption.ResponseHeadersRead, ct);
                    return await ResultAsync(download, uri, input, mimeType, page, ct);
                }
                return await ResultAsync(response, uri, input, mimeType, page, ct);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Failure("The resource read timed out."); }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { throw Failure("The upstream resource could not be read."); }
            catch (JsonException) { throw Failure("The upstream API returned invalid JSON for this resource."); }
        }

        private static async Task<HttpResponseMessage> GetAsync(HttpClient client, MicrosoftResourceTarget target, string? token, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target.Uri);
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (target.Uri.IdnHost == MicrosoftResourceTarget.GraphHost) request.Headers.TryAddWithoutValidation("ConsistencyLevel", "eventual");
            if (target.Scope is not null && !target.GraphDownload && !target.Uri.AbsolutePath.EndsWith("/$value", StringComparison.OrdinalIgnoreCase))
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        private async Task<ReadResourceResult> ResultAsync(HttpResponseMessage response, Uri uri, string input, string? hint, ResourceReadPage page, CancellationToken ct)
        {
            DemandSuccess(response);
            var mime = ResolveMediaType(response.Content.Headers, uri, hint);
            var pdfCandidate = mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
            var max = pdfCandidate && pdf is not null ? options?.Value.MaxPdfDownloadBytes ?? CustomWebResourceOptions.DefaultPdfDownloadBytes : MaxBytes;
            var bytes = await PublicWebResources.ReadBytesAsync(response.Content, max, ct);
            if (page.IsRequested && ResourceReadPage.IsCsv(mime))
                return new() { Contents = [BlobResourceContents.FromBytes(bytes, input, PublicWebResources.CsvMediaType(response.Content.Headers, uri) ?? mime)] };
            if (pdfCandidate && pdf is not null)
            {
                string? converted = null;
                if (bytes.Span[..Math.Min(bytes.Length, 1024)].IndexOf("%PDF-"u8) >= 0)
                {
                    try { converted = pdf.Extract(bytes, ct); }
                    catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException)) { }
                    ct.ThrowIfCancellationRequested();
                }
                if (!string.IsNullOrWhiteSpace(converted))
                    return page.ApplyToText(Text(input, "text/plain", converted),
                        force: bytes.Length > MaxBytes || converted.Length > ResourceReadPage.MaxTextPageCharacters);
                if (bytes.Length > MaxBytes || page.IsRequested)
                    throw Failure("This PDF could not be converted to text within the supported document limits.");
            }
            var text = mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase) ||
                mime.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) || mime is "application/json" or "application/xml";
            return text ? page.ApplyToText(Text(input, mime, Encoding.UTF8.GetString(bytes.Span))) :
                new() { Contents = [BlobResourceContents.FromBytes(bytes, input, mime)] };
        }

        private static string ResolveMediaType(HttpContentHeaders headers, Uri uri, string? hint)
        {
            const string Binary = "application/octet-stream";
            if (PublicWebResources.CsvMediaType(headers, uri) is { } csv) return MediaTypeHeaderValue.Parse(csv).MediaType!;
            var actual = headers.ContentType?.MediaType;
            var suggested = MediaTypeHeaderValue.TryParse(hint, out var type) ? type.MediaType?.ToLowerInvariant() : null;
            if (actual is not null && !actual.Equals(Binary, StringComparison.OrdinalIgnoreCase)) return actual;
            if (DocumentMediaTypes.IsFileType(suggested) || suggested is "text/plain" or "text/markdown" or "text/x-markdown" || ResourceReadPage.IsCsv(suggested)) return suggested!;
            if (PublicWebResources.DocumentMediaType(headers, uri) is { } document) return document;
            var name = (headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName)?.Trim('"') ?? uri.AbsolutePath;
            if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase)) return "text/markdown";
            if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return "text/plain";
            return actual ?? suggested ?? Binary;
        }

        private static ReadResourceResult Text(string input, string mime, string text) =>
            new() { Contents = [new TextResourceContents { Uri = input, MimeType = mime, Text = text }] };

        private static void DemandSuccess(HttpResponseMessage response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound) throw new McpProtocolException("The upstream resource was not found.", McpErrorCode.ResourceNotFound);
            if (!response.IsSuccessStatusCode) throw Failure(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "The upstream API did not authorize this read. Check downstream delegated consent and the user's resource permissions." : "The upstream API could not complete this read.");
        }

    }

    internal static McpProtocolException Failure(string message) => new(message, McpErrorCode.InternalError);
}

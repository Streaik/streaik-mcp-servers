using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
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
    internal const int MaxBytes = 8 * 1024 * 1024;

    public static IServiceCollection AddCustomWebResources<TAccess>(this IServiceCollection services) where TAccess : class, ICustomWebAccess
    {
        services.TryAddScoped<ICustomWebAccess, TAccess>();
        services.TryAddScoped<ICustomMcpResourceReader, Reader>();
        services.AddOptions<CustomWebResourceOptions>()
            .Validate(options => options.MaxPdfDownloadBytes is >= MaxBytes and <= 64 * 1024 * 1024,
                "MaxPdfDownloadBytes must be between 8 and 64 MiB.").ValidateOnStart();
        services.AddHttpClient(Client, client => client.Timeout = TimeSpan.FromSeconds(20)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5), ConnectCallback = ConnectPublicAsync,
            });
        return services;
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct);
        // Use the actual validated IP for the connection; letting the HTTP client resolve again would reopen DNS rebinding.
        foreach (var ip in addresses.Where(IsPublic))
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, endpoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("No permitted public address for the MCP resource.");
    }

    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 4) return b[0] is > 0 and < 224 and not (10 or 127) &&
            !(b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
              b[0] == 192 && (b[1] is 0 or 168 || b[1] == 88 && b[2] == 99) || b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) ||
              b[0] == 203 && b[1] == 0 && b[2] == 113 || ip.Equals(IPAddress.Parse("168.63.129.16")));
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && (b[1] == 2 || b[1] == 1 && (b[2] <= 1 || b[2] == 0x0d && b[3] == 0xb8))) &&
            !(b[0] == 0x3f && b[1] == 0xff);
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
                if (target.News is { } news)
                    return await news.ReadAsync(input, page, async (endpoint, cancellation) =>
                    {
                        using var data = await GetAsync(client, target with { Uri = endpoint }, token, cancellation);
                        DemandSuccess(data);
                        using var json = JsonDocument.Parse(await ReadBytesAsync(data.Content, MaxBytes, cancellation));
                        return json.RootElement.Clone();
                    }, ct);
                using var response = await GetAsync(client, target, token, ct);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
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
            catch (HttpRequestException) { throw Failure("The upstream resource could not be read."); }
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
            var bytes = await ReadBytesAsync(response.Content, max, ct);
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
            var actual = headers.ContentType?.MediaType;
            var suggested = MediaTypeHeaderValue.TryParse(hint, out var type) ? type.MediaType?.ToLowerInvariant() : null;
            if (actual is not null && !actual.Equals(Binary, StringComparison.OrdinalIgnoreCase)) return actual;
            if (suggested is "application/pdf" or "text/plain" or "text/markdown" or "text/x-markdown") return suggested;
            var name = (headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName)?.Trim('"') ?? uri.AbsolutePath;
            if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return "application/pdf";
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

        private static async Task<ReadOnlyMemory<byte>> ReadBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
        {
            McpProtocolException TooLarge() => Failure($"The upstream resource exceeds the {maxBytes / (1024d * 1024):0.##} MiB download limit.");
            if (content.Headers.ContentLength > maxBytes) throw TooLarge();
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            for (int count; (count = await stream.ReadAsync(chunk, ct)) > 0;)
            {
                if (buffer.Length + count > maxBytes) throw TooLarge();
                buffer.Write(chunk, 0, count);
            }
            return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        }
    }

    internal static McpProtocolException Failure(string message) => new(message, McpErrorCode.InternalError);
}

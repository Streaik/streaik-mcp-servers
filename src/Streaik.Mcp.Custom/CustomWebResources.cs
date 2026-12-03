using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Custom;

/// <summary>Host adapter for OBO; receives a scope selected by the resource reader, never an editor-supplied scope.</summary>
public interface ICustomWebAccess
{
    string? SharePointTenant { get; }
    Task<string?> GetTokenAsync(string scope, CancellationToken cancellationToken);
}

public static class CustomWebResources
{
    internal const string Client = "StreaikCustomMcpResources";

    public static IServiceCollection AddCustomWebResources<TAccess>(this IServiceCollection services) where TAccess : class, ICustomWebAccess
    {
        services.TryAddScoped<ICustomWebAccess, TAccess>();
        services.TryAddScoped<ICustomMcpResourceReader, Reader>();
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

    internal sealed class Reader(IHttpClientFactory clients, ICustomWebAccess access) : ICustomMcpResourceReader
    {
        private const int MaxBytes = 8 * 1024 * 1024;

        public async ValueTask<ReadResourceResult> ReadAsync(Uri uri, string input, string? mimeType, CancellationToken cancellationToken)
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
                using var response = await GetAsync(client, target, token, ct);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    var next = response.Headers.Location is { } location && Uri.TryCreate(target.Uri, location, out var absolute) ? absolute : null;
                    if (next is null || !CustomResourceUris.TryHttps(next.AbsoluteUri, out var redirect) ||
                        !(target.GraphDownload && MicrosoftResourceTarget.CanDownload(redirect, access.SharePointTenant)))
                        throw Failure("This MCP resource returned an unapproved redirect.");
                    // Microsoft Graph content/report URLs are short-lived, pre-authorized links. Never forward a token.
                    using var download = await client.GetAsync(redirect, HttpCompletionOption.ResponseHeadersRead, ct);
                    return await ResultAsync(download, input, mimeType, ct);
                }
                return await ResultAsync(response, input, mimeType, ct);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Failure("The resource read timed out."); }
            catch (HttpRequestException) { throw Failure("The upstream resource could not be read."); }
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

        private static async Task<ReadResourceResult> ResultAsync(HttpResponseMessage response, string input, string? hint, CancellationToken ct)
        {
            if (response.StatusCode == HttpStatusCode.NotFound) throw new McpProtocolException("The upstream resource was not found.", McpErrorCode.ResourceNotFound);
            if (!response.IsSuccessStatusCode) throw Failure(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "The upstream API did not authorize this read. Check the user's resource permissions." : "The upstream API could not complete this read.");
            if (response.Content.Headers.ContentLength > MaxBytes) throw Failure("The upstream resource exceeds 8 MiB.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            for (int count; (count = await stream.ReadAsync(chunk, ct)) > 0;)
            {
                if (buffer.Length + count > MaxBytes) throw Failure("The upstream resource exceeds 8 MiB.");
                buffer.Write(chunk, 0, count);
            }
            var mime = response.Content.Headers.ContentType?.MediaType ?? hint ?? "application/octet-stream";
            var bytes = buffer.ToArray();
            var text = mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase) ||
                mime.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) || mime is "application/json" or "application/xml";
            return new() { Contents = [text
                ? new TextResourceContents { Uri = input, MimeType = mime, Text = Encoding.UTF8.GetString(bytes) }
                : BlobResourceContents.FromBytes(bytes, input, mime)] };
        }
    }

    internal static McpProtocolException Failure(string message) => new(message, McpErrorCode.InternalError);
}

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Decoders;

// Preserve the namespace used by existing MCP server hosts.
namespace Streaik.Mcp.Hosting;

/// <summary>Credential-free resource reads, separate from provider and delegated clients.</summary>
public static class PublicWebResources
{
    public const string ClientName = "StreaikPublicMcpResources";
    public const int MaxBytes = 8 * 1024 * 1024;

    public static void AddServices(IServiceCollection services) => services.AddHttpClient(ClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
        .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(CreateHandler);

    /// <summary>Reads only a source approved by the server, preserving the URI requested by the client.</summary>
    public static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> CreateScopedReader(Func<Uri, Uri?> resolveSource)
        => (request, ct) =>
        {
            var input = request.Params?.Uri;
            var source = resolveSource(RequirePublicUrl(input))
                ?? throw new McpProtocolException("The resource URL must match a resource or template listed by this MCP server.", McpErrorCode.InvalidParams);
            return ReadAsync(request.Services!.GetRequiredService<IHttpClientFactory>(), source, input!, ct);
        };

    public static void ConfigureFallback(McpServerOptions session, Func<Uri, bool> ownsSource)
    {
        var handlers = session.Handlers ??= new();
        var specialized = handlers.ReadResourceHandler;
        handlers.ListResourcesHandler ??= (_, _) => ValueTask.FromResult(new ListResourcesResult { Resources = [] });
        handlers.ListResourceTemplatesHandler ??= (_, _) => ValueTask.FromResult(new ListResourceTemplatesResult { ResourceTemplates = [] });
        handlers.ReadResourceHandler = (request, ct) =>
        {
            var input = request.Params?.Uri;
            // Choose the reader before issuing a request. A policy or upstream error is never a fallback signal.
            if (specialized is not null && (!TryHttps(input, out var uri) || ownsSource(uri))) return specialized(request, ct);
            if (!TryHttps(input, out var target)) throw new McpProtocolException("Supply a public HTTPS resource URL.", McpErrorCode.InvalidParams);
            return ReadAsync(request.Services!.GetRequiredService<IHttpClientFactory>(), target, input!, ct);
        };
    }

    public static bool TryHttps(string? text, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (text is not { Length: > 0 and <= 8192 } || text.Any(ch => ch is '\\' or '#' || char.IsControl(ch) || char.IsWhiteSpace(ch)) ||
            !Uri.TryCreate(text, UriKind.Absolute, out var candidate) || !candidate.IsWellFormedOriginalString() || candidate.Scheme != "https" ||
            !candidate.IsDefaultPort || candidate.UserInfo.Length != 0 || candidate.HostNameType != UriHostNameType.Dns ||
            candidate.IdnHost.EndsWith('.') || !candidate.IdnHost.Contains('.')) return false;
        uri = candidate;
        return true;
    }

    public static bool IsWorkspaceHost(string host) => host.EndsWith(".sharepoint.com", StringComparison.Ordinal) || host is "1drv.ms" or "onedrive.live.com";

    private static bool IsDelegatedHost(string host) => IsWorkspaceHost(host) || host.EndsWith(".vault.azure.net", StringComparison.Ordinal) ||
        host.EndsWith(".dynamics.com", StringComparison.Ordinal) || host is "graph.microsoft.com" or "reports.office.com" or
        "api.applicationinsights.io" or "api.applicationinsights.azure.com" or "planner.cloud.microsoft" or
        "teams.microsoft.com" or "teams.cloud.microsoft" or "outlook.office.com" or "outlook.office365.com" or "outlook.cloud.microsoft";

    private static async ValueTask<ReadResourceResult> ReadAsync(IHttpClientFactory clients, Uri uri, string input, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var client = clients.CreateClient(ClientName);
            using var response = await GetPublicAsync(client, uri, limit.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new McpProtocolException("The upstream resource was not found.", McpErrorCode.ResourceNotFound);
            if (!response.IsSuccessStatusCode) throw Failure($"The public resource returned HTTP {(int)response.StatusCode}.");
            var bytes = await ReadBytesAsync(response.Content, MaxBytes, limit.Token);
            var mime = CsvMediaType(response.Content.Headers, uri) ?? DocumentMediaType(response.Content.Headers, uri) ??
                response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            return new() { Contents = [BlobResourceContents.FromBytes(bytes, input, mime)] };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Failure("The resource read timed out."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { throw Failure("The public resource could not be read."); }
    }

    public static Uri RequirePublicUrl(string? input)
    {
        if (!TryHttps(input, out var uri) || IsDelegatedHost(uri.IdnHost))
            throw new McpProtocolException("This URL is not supported by the public resource reader.", McpErrorCode.InvalidParams);
        return uri;
    }

    public static async Task<HttpResponseMessage> GetPublicAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        RequirePublicUrl(uri.OriginalString);
        for (var redirects = 0; ; redirects++)
        {
            // The named client has no cookie jar, proxy, ambient credentials, or request-header forwarding.
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!IsRedirect(response.StatusCode)) return response;
            using (response)
            {
                if (redirects >= 3 || response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var absolute) ||
                    !TryHttps(absolute.AbsoluteUri, out var next) || next.IdnHost != uri.IdnHost)
                    throw Failure("The public resource returned an unapproved redirect.");
                uri = next;
            }
        }
    }

    public static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
        HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    public static string? CsvMediaType(HttpContentHeaders headers, Uri uri)
    {
        var type = headers.ContentType;
        if (ResourceReadPage.IsCsv(type?.MediaType)) return type!.ToString();
        var name = (headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName)?.Trim('"') ?? uri.AbsolutePath;
        if (type?.MediaType?.ToLowerInvariant() is (null or "application/octet-stream" or "text/plain" or "application/vnd.ms-excel") &&
            name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return new MediaTypeHeaderValue("text/csv") { CharSet = type?.CharSet }.ToString();
        return null;
    }

    public static string? DocumentMediaType(HttpContentHeaders headers, Uri uri)
    {
        var name = (headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName)?.Trim('"') ?? Uri.UnescapeDataString(uri.AbsolutePath);
        return DocumentMediaTypes.InferFromFileName(headers.ContentType?.ToString(), name);
    }

    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5), ConnectCallback = ConnectPublicAsync,
    };

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct);
        // Connect to the vetted address, without a second DNS lookup.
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

    public static bool IsPublic(IPAddress ip)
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

    public static async Task<ReadOnlyMemory<byte>> ReadBytesAsync(HttpContent content, int maximum, CancellationToken ct)
    {
        McpProtocolException TooLarge() => Failure($"The upstream resource exceeds the {maximum / (1024d * 1024):0.##} MiB download limit.");
        if (content.Headers.ContentLength > maximum) throw TooLarge();
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        for (int count; (count = await stream.ReadAsync(chunk, ct)) > 0;)
        {
            if (buffer.Length + count > maximum) throw TooLarge();
            buffer.Write(chunk, 0, count);
        }
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    private static McpProtocolException Failure(string message) => new(message, McpErrorCode.InternalError);
}

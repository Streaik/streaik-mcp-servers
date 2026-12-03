using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal sealed class SkillFileDownloads(IHttpClientFactory clients, DelegatedFiles files, GraphToolSession session)
{
    internal const string ClientName = "StreaikMcpSkillFileDownload";

    internal static void AddServices(IServiceCollection services)
    {
        services.AddScoped<SkillFileDownloads>();
        services.AddHttpClient(ClientName).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectPublicAsync,
        });
    }

    internal async Task<(string Name, string Content)> ReadAsync(string url, string defaultName, CancellationToken ct)
    {
        var file = await ReadFileAsync(url, defaultName, OneDriveSkillFiles.TextLimit, ct);
        return (file.Name, OneDriveSkillFiles.Decode(file.Bytes));
    }

    internal async Task<(string Name, string Mime, byte[] Bytes)> ReadFileAsync(string url, string defaultName, int limit, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsHttpsUrl(uri))
            throw new ValidationException("Provide a direct HTTPS file URL.");
        if (DelegatedFiles.IsMicrosoftHost(uri) || uri.IdnHost == "onedrive.live.com")
            return await files.ReadOutlookFileAsync(url, limit, await session.GetTokenAsync(ct), ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = clients.CreateClient(ClientName);
        try
        {
            for (var redirects = 0; redirects <= 3; redirects++)
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                    HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is { } location && Uri.TryCreate(uri, location, out var next) && IsHttpsUrl(next))
                    { uri = next; continue; }
                    break;
                }
                if (!response.IsSuccessStatusCode) break;
                var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
                return (string.IsNullOrWhiteSpace(name) ? defaultName : name,
                    response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                    await ImageInputs.ReadBoundedAsync(response.Content, limit, timeout.Token));
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (HttpRequestException or OperationCanceledException or IOException))
        { throw new ValidationException("Could not download the requested public file."); }
        throw new ValidationException("Could not download the requested public file.");
    }

    private static bool IsHttpsUrl(Uri uri) => uri.AbsoluteUri.Length <= 4096 && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    // Check the actual socket address, including every redirect, before sending an anonymous request.
    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        foreach (var address in await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct))
        {
            if (!IsPublic(address)) continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new IOException("The file URL did not resolve to a reachable public address.");
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] is not (0 or 10 or 127 or >= 224) && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                !(bytes[0] == 169 && bytes[1] == 254) && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && bytes[1] is 0 or 168) && !(bytes[0] == 198 && (bytes[1] is 18 or 19 || bytes[1] == 51 && bytes[2] == 100)) &&
                !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
            : (bytes[0] & 0xE0) == 0x20 && !(bytes[0] == 0x20 && (bytes[1] == 2 || bytes[1] == 1 &&
                (bytes[2] < 2 || bytes[2] == 0x0D && bytes[3] == 0xB8))) && !(bytes[0] == 0x3F && bytes[1] == 0xFF);
    }
}

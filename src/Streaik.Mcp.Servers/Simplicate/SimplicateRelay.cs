using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Streaik.Mcp.Servers.Simplicate;

internal sealed class SimplicateRelay(IHttpClientFactory clients, IDataProtectionProvider protection, SimplicateOptions options)
{
    private const string Session = "Mcp-Session-Id";
    private const int MaxBody = 16 * 1024 * 1024;
    private const int MaxSessionLength = 8192;
    private readonly ITimeLimitedDataProtector sessions = protection.CreateProtector("Streaik.Simplicate.Relay.v1", options.Upstream.AbsoluteUri)
        .ToTimeLimitedDataProtector();

    internal async Task RelayAsync(HttpContext context)
    {
        var inbound = context.Request;
        var ct = context.RequestAborted;
        if (inbound.QueryString.HasValue || inbound.ContentLength > MaxBody)
        {
            context.Response.StatusCode = inbound.ContentLength > MaxBody ? 413 : 400;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBody;

        var credentials = (SimplicateCredentials)context.Items[SimplicateHosting.AccessKey]!;
        var owner = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            context.User.FindFirst("tid")?.Value, context.User.FindFirst("oid")?.Value, credentials.Key, credentials.Secret,
        })));
        using var request = new HttpRequestMessage(new HttpMethod(inbound.Method), options.Upstream);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{credentials.Key}:{credentials.Secret}");
        foreach (var header in new[] { "Accept", "Mcp-Protocol-Version", "Mcp-Method", "Mcp-Name", "Last-Event-ID" })
            if (inbound.Headers.TryGetValue(header, out var value)) request.Headers.TryAddWithoutValidation(header, value.ToArray());

        if (inbound.Headers.TryGetValue(Session, out var tokens))
        {
            var upstream = tokens.Count == 1 ? ReadSession(tokens[0], owner) : null;
            if (upstream is null) { context.Response.StatusCode = 404; return; }
            request.Headers.Add(Session, upstream);
        }

        if (HttpMethods.IsPost(inbound.Method))
        {
            if (!MediaTypeHeaderValue.TryParse(inbound.ContentType, out var media) || media.MediaType != "application/json")
            {
                context.Response.StatusCode = 415;
                return;
            }
            request.Content = new StreamContent(inbound.Body);
            request.Content.Headers.ContentType = media;
            request.Content.Headers.ContentLength = inbound.ContentLength;
        }

        using var client = clients.CreateClient(SimplicateHosting.RelayClient);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 || status >= 500)
            {
                context.Response.StatusCode = 502;
                return;
            }
            context.Response.StatusCode = status;
            if (status is 401 or 403) return; // No upstream challenge or credential diagnostics through the proxy.
            if (response.IsSuccessStatusCode && response.Headers.TryGetValues(Session, out var values) &&
                values.FirstOrDefault() is { } id && ValidUpstreamSession(id))
                context.Response.Headers[Session] = sessions.Protect(owner + ":" + id, TimeSpan.FromHours(8));
            if (response.Headers.TryGetValues("Mcp-Protocol-Version", out var version))
                context.Response.Headers["Mcp-Protocol-Version"] = version.ToArray();
            if (response.Content.Headers.ContentType is { } contentType)
                context.Response.ContentType = contentType.ToString();
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await response.Content.CopyToAsync(context.Response.Body, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && !context.Response.HasStarted &&
            error is HttpRequestException or OperationCanceledException)
        {
            context.Response.StatusCode = 502;
        }
    }

    private string? ReadSession(string? token, string owner)
    {
        if (token is not { Length: > 0 and <= MaxSessionLength }) return null;
        try
        {
            var payload = sessions.Unprotect(token);
            if (payload.Length <= owner.Length || payload[owner.Length] != ':' ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(payload[..owner.Length]), Encoding.ASCII.GetBytes(owner)))
                return null;
            var id = payload[(owner.Length + 1)..];
            return ValidUpstreamSession(id) ? id : null;
        }
        catch (CryptographicException) { return null; }
    }

    private static bool ValidUpstreamSession(string id) => id is { Length: > 0 and <= 1024 } && id.All(c => c is >= '!' and <= '~' and not ',');
}

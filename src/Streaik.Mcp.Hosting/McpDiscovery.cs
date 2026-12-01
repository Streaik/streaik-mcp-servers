using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace Streaik.Mcp.Hosting;

public static class McpDiscovery
{
    public const string Route = "/v0.1/servers";
    public const string PublicBaseUrlSetting = "Mcp:PublicBaseUrl";
    public const string ServerSchema = "https://static.modelcontextprotocol.io/schemas/2025-10-17/server.schema.json";
    private const string EntraProtectedRemotes = "net.streaik/entra-protected-remotes";

    internal sealed record Export(string Path, JsonElement Server, bool EntraProtected);

    /// <summary>Exports the MCP transports mapped on this host. The public route never requires transport credentials.</summary>
    public static RouteHandlerBuilder MapStreaikMcpDiscovery(this WebApplication app, string? publicBaseUrl = null)
    {
        var configured = publicBaseUrl ?? app.Configuration[PublicBaseUrlSetting];
        var publishedBase = string.IsNullOrWhiteSpace(configured) ? null : ParseBase(configured)
            ?? throw new InvalidOperationException($"{PublicBaseUrlSetting} must be an absolute HTTPS base URL (HTTP on loopback only), with no credentials, query, or fragment.");
        var sources = ((IEndpointRouteBuilder)app).DataSources;

        return app.MapGet(Route, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var origin = publishedBase ?? LocalBase(context.Request);
            if (origin is null)
                return Results.Problem($"Configure {PublicBaseUrlSetting} to export MCP discovery on a non-loopback host.", statusCode: 503);

            var entries = sources.SelectMany(source => source.Endpoints)
                .Select(endpoint => endpoint.Metadata.GetMetadata<Export>()).OfType<Export>()
                .DistinctBy(entry => entry.Path).OrderBy(entry => entry.Path, StringComparer.Ordinal);
            var servers = new JsonArray();
            foreach (var export in entries)
            {
                var server = JsonNode.Parse(export.Server.GetRawText())!.AsObject();
                var name = server["name"]!.GetValue<string>().Split('/')[^1];
                var qualified = $"{origin.Namespace}/{name}";
                if (qualified.Length > 200)
                    return Results.Problem("The configured public URL produces an MCP server name longer than 200 characters.", statusCode: 503);
                server["name"] = qualified;
                var url = origin.Url + export.Path;
                foreach (var node in server["remotes"]!.AsArray())
                {
                    var remote = node!.AsObject();
                    remote["url"] = url;
                    if (export.EntraProtected) remote.Remove("headers");
                }
                if (export.EntraProtected)
                {
                    if (server["_meta"] is not JsonObject meta) server["_meta"] = meta = new JsonObject();
                    meta[EntraProtectedRemotes] = new JsonArray(JsonValue.Create(url));
                }
                servers.Add(new JsonObject { ["server"] = server, ["_meta"] = null });
            }
            return Results.Json(new JsonObject { ["servers"] = servers, ["metadata"] = new JsonObject { ["count"] = servers.Count } });
        }).AllowAnonymous().RequireCors(policy => policy.AllowAnyOrigin().WithMethods("GET").AllowAnyHeader());
    }

    private static PublicBase? LocalBase(HttpRequest request)
    {
        var value = ParseBase($"{request.Scheme}://{request.Host.ToUriComponent()}{request.PathBase.ToUriComponent()}");
        return value is { Loopback: true } ? value : null;
    }

    private static PublicBase? ParseBase(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || !url.IsWellFormedOriginalString() ||
            (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) ||
            url.GetLeftPart(UriPartial.Authority).Contains('@') || url.Query.Length != 0 || url.Fragment.Length != 0)
            return null;

        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        var prefix = url.HostNameType switch
        {
            UriHostNameType.Dns => string.Join('.', host.Split('.').Reverse()),
            UriHostNameType.IPv4 => host,
            UriHostNameType.IPv6 when IPAddress.TryParse(host, out var address) && address.ScopeId == 0 =>
                "ipv6-" + Convert.ToHexStringLower(address.GetAddressBytes()),
            _ => ""
        };
        if (!Regex.IsMatch(prefix, @"\A[a-z0-9-]+(?:\.[a-z0-9-]+)*\z")) return null;
        if (!url.IsDefaultPort) prefix += "-" + url.Port.ToString(CultureInfo.InvariantCulture);
        return new(url.GetLeftPart(UriPartial.Path).TrimEnd('/'), prefix, url.IsLoopback);
    }

    private sealed record PublicBase(string Url, string Namespace, bool Loopback);
}

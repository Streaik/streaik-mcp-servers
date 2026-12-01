using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Streaik.Mcp.Hosting;

public static class McpDiscovery
{
    public const string Route = "/v0.1/servers";
    public const string ServerSchema = "https://static.modelcontextprotocol.io/schemas/2025-10-17/server.schema.json";
    private const string EntraProtectedRemotes = "net.streaik/entra-protected-remotes";

    internal sealed record Export(string Path, JsonElement Server, bool EntraProtected);

    /// <summary>Exports the mapped MCP transports using the current request's base URL. Discovery does not require transport credentials.</summary>
    public static RouteHandlerBuilder MapStreaikMcpDiscovery(this WebApplication app)
    {
        var sources = ((IEndpointRouteBuilder)app).DataSources;

        return app.MapGet(Route, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var origin = RequestBase(context.Request);
            if (origin is null)
                return Results.Problem("MCP discovery requires a valid HTTPS request URL (HTTP is allowed on loopback only).", statusCode: StatusCodes.Status400BadRequest);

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
                    return Results.Problem("The request host produces an MCP server name longer than 200 characters.", statusCode: StatusCodes.Status400BadRequest);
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

    private static DiscoveryBase? RequestBase(HttpRequest request)
    {
        if (!request.Host.HasValue) return null;
        var value = $"{request.Scheme}://{request.Host.ToUriComponent()}{request.PathBase.ToUriComponent()}";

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
        return new(url.GetLeftPart(UriPartial.Path).TrimEnd('/'), prefix);
    }

    private sealed record DiscoveryBase(string Url, string Namespace);
}

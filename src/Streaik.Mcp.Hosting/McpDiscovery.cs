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
    private const string PublisherProvided = "io.modelcontextprotocol.registry/publisher-provided";

    public sealed record OAuthHint(string Resource, string ResourceMetadataUrl, string DiscoveryUrl);

    internal sealed record Export(string Path, JsonElement Server, string? AuthorizationPolicy);
    internal sealed record ExportSource(Func<HttpContext, IAsyncEnumerable<(string Path, JsonElement Server)>> Read, string AuthorizationPolicy);

    /// <summary>Exports the mapped MCP transports using the current request's base URL. Discovery does not require transport credentials.</summary>
    /// <param name="app">The application hosting the MCP transports.</param>
    /// <param name="entraAuthorizationPolicy">The policy whose endpoints accept an Entra-backed bearer token; omit to leave protected remotes headerless.</param>
    public static RouteHandlerBuilder MapStreaikMcpDiscovery(this WebApplication app, string? entraAuthorizationPolicy = null) =>
        MapStreaikMcpDiscovery(app, entraAuthorizationPolicy, null);

    /// <summary>Exports optional, advisory OAuth metadata for routes that actually implement OAuth discovery.</summary>
    public static RouteHandlerBuilder MapStreaikMcpDiscovery(this WebApplication app, string? entraAuthorizationPolicy,
        Func<string, OAuthHint?>? oauthForPath)
    {
        var sources = ((IEndpointRouteBuilder)app).DataSources;

        return app.MapGet(Route, async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var origin = RequestBase(context.Request);
            if (origin is null)
                return Results.Problem("MCP discovery requires a valid HTTPS request URL (HTTP is allowed on loopback only).", statusCode: StatusCodes.Status400BadRequest);

            var endpoints = sources.SelectMany(source => source.Endpoints).ToArray();
            var entries = endpoints.Select(endpoint => endpoint.Metadata.GetMetadata<Export>()).OfType<Export>().ToList();
            foreach (var source in endpoints.Select(endpoint => endpoint.Metadata.GetMetadata<ExportSource>()).OfType<ExportSource>().Distinct())
                await foreach (var (path, server) in source.Read(context))
                    entries.Add(new Export(path, server, source.AuthorizationPolicy));

            var servers = new JsonArray();
            foreach (var export in entries.DistinctBy(entry => entry.Path).OrderBy(entry => entry.Path, StringComparer.Ordinal))
            {
                var server = JsonNode.Parse(export.Server.GetRawText())!.AsObject();
                var name = server["name"]!.GetValue<string>().Split('/')[^1];
                var qualified = $"{origin.Namespace}/{name}";
                if (qualified.Length > 200)
                    return Results.Problem("The request host produces an MCP server name longer than 200 characters.", statusCode: StatusCodes.Status400BadRequest);
                server["name"] = qualified;
                var protectedRemote = export.AuthorizationPolicy is not null;
                var oauth = protectedRemote ? oauthForPath?.Invoke(export.Path) : null;
                var url = origin.Url + export.Path;
                var advertiseBearer = protectedRemote && export.AuthorizationPolicy == entraAuthorizationPolicy;
                foreach (var node in server["remotes"]!.AsArray())
                {
                    var remote = node!.AsObject();
                    remote["url"] = url;
                    if (advertiseBearer) remote["headers"] = EntraBearerHeaders();
                    else if (protectedRemote) remote.Remove("headers");
                }
                if (protectedRemote)
                {
                    if (server["_meta"] is not JsonObject meta) server["_meta"] = meta = new JsonObject();
                    meta[EntraProtectedRemotes] = new JsonArray(JsonValue.Create(url));
                    // Never change an existing remote URL or advertise a different resource's metadata.
                    if (oauth is not null && oauth.Resource == url)
                    {
                        if (meta[PublisherProvided] is not JsonObject publisher) meta[PublisherProvided] = publisher = new JsonObject();
                        publisher["authentication"] = new JsonObject
                        {
                            ["type"] = "oauth2", ["flow"] = "authorization_code", ["resource"] = url,
                            ["resourceMetadataUrl"] = oauth.ResourceMetadataUrl, ["discoveryUrl"] = oauth.DiscoveryUrl,
                        };
                    }
                }
                servers.Add(new JsonObject { ["server"] = server, ["_meta"] = null });
            }
            return Results.Json(new JsonObject { ["servers"] = servers, ["metadata"] = new JsonObject { ["count"] = servers.Count } });
        }).WithTags("Model Context").AllowAnonymous().RequireCors(policy => policy.AllowAnyOrigin().WithMethods("GET").AllowAnyHeader());
    }

    private static JsonArray EntraBearerHeaders() => new(new JsonObject
    {
        ["name"] = "Authorization",
        ["description"] = "Bearer access token accepted by this Microsoft Entra-protected MCP endpoint, not a provider API key.",
        ["isRequired"] = true,
        ["isSecret"] = true,
        ["value"] = "Bearer {access_token}",
        ["variables"] = new JsonObject
        {
            ["access_token"] = new JsonObject
            {
                ["description"] = "Paste the access token for this MCP endpoint, without the Bearer prefix.",
                ["format"] = "string",
                ["isRequired"] = true,
                ["isSecret"] = true,
            },
        },
    });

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

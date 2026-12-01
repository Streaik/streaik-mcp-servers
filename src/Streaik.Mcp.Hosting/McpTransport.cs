using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Hosting;

public static class McpTransport
{
    public const string ProtocolVersion = "2026-07-28";
    public const string VersionHeader = "Mcp-Protocol-Version";

    public static IMcpServerBuilder AddStreaikMcpTransport(this IServiceCollection services) =>
        services.AddMcpServer(options => options.ProtocolVersion = ProtocolVersion)
            .WithHttpTransport(options =>
            {
                options.SessionMode = HttpServerSessionMode.Stateless;
                options.ConfigureSessionOptions = (context, session, _) =>
                {
                    var configure = context.GetEndpoint()?.Metadata.GetMetadata<Action<McpServerOptions>>()
                        ?? throw new InvalidOperationException("No MCP server is mapped for the endpoint.");
                    configure(session);
                    return Task.CompletedTask;
                };
            });

    /// <summary>Maps a stateless MCP transport and associates its server document, if supplied, with runtime discovery.</summary>
    public static IEndpointConventionBuilder MapStreaikMcpTransport(this WebApplication app, string path, JsonElement? server,
        Action<McpServerOptions> configureSession, string? authorizationPolicy = null, string? corsPolicy = null)
    {
        var endpoint = app.MapMcp(path).WithMetadata(configureSession);
        if (corsPolicy is not null) endpoint.RequireCors(corsPolicy);
        if (server is { } document) endpoint.WithMetadata(new McpDiscovery.Export(path, document.Clone(), authorizationPolicy is not null));
        if (authorizationPolicy is null) endpoint.AllowAnonymous();
        else endpoint.RequireAuthorization(authorizationPolicy);

        endpoint.Add(builder =>
        {
            var next = builder.RequestDelegate!;
            builder.RequestDelegate = async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (HttpMethods.IsPost(context.Request.Method) &&
                    (!context.Request.Headers.TryGetValue(VersionHeader, out var values) || values.Count != 1 || values[0] != ProtocolVersion))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        jsonrpc = "2.0", id = (object?)null,
                        error = new { code = -32022, message = $"MCP protocol {ProtocolVersion} is required.", data = new { supported = new[] { ProtocolVersion } } }
                    }, context.RequestAborted);
                    return;
                }
                await next(context);
            };
        });
        return endpoint;
    }
}

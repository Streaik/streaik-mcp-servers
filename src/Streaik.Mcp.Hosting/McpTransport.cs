using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Hosting;

public static class McpTransport
{
    public const string ProtocolVersion = "2026-07-28";
    public const string VersionHeader = "Mcp-Protocol-Version";

    public static IServiceCollection AddStreaikMcpBrowserCors(this IServiceCollection services, string policyName,
        string[] origins, bool allowAnyOrigin = false) => services.AddCors(options => options.AddPolicy(policyName, policy =>
    {
        if (allowAnyOrigin) policy.AllowAnyOrigin();
        else policy.WithOrigins(origins);
        policy.WithMethods("GET", "POST").AllowAnyHeader().WithExposedHeaders(VersionHeader, "WWW-Authenticate");
    }));

    public static IMcpServerBuilder AddStreaikMcpTransport(this IServiceCollection services) =>
        services.AddMcpServer(options => options.ProtocolVersion = ProtocolVersion)
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, ct) =>
            {
                try { return await next(request, ct); }
                catch (InputRequiredException) { throw; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { return ToolError("The MCP tool operation timed out."); }
                catch (McpException error) { return ToolError(error.Message); }
                catch (Exception error)
                {
                    request.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(McpTransport))
                        .LogError("MCP tool execution failed with {ExceptionType}.", error.GetType().Name);
                    return ToolError("The MCP tool failed unexpectedly.");
                }
            }))
            .WithHttpTransport(options =>
            {
                options.SessionMode = HttpServerSessionMode.Stateless;
                options.ConfigureSessionOptions = (context, session, _) =>
                {
                    if (context.GetEndpoint()?.Metadata.GetMetadata<Func<HttpContext, McpServerOptions, CancellationToken, Task>>() is { } configureAsync)
                        return configureAsync(context, session, context.RequestAborted);
                    var configure = context.GetEndpoint()?.Metadata.GetMetadata<Action<McpServerOptions>>()
                        ?? throw new InvalidOperationException("No MCP server is mapped for the endpoint.");
                    configure(session);
                    return Task.CompletedTask;
                };
            });

    private static CallToolResult ToolError(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    /// <summary>Maps a stateless MCP transport and associates its server document, if supplied, with runtime discovery.</summary>
    public static IEndpointConventionBuilder MapStreaikMcpTransport(this WebApplication app, string path, JsonElement? server,
        Action<McpServerOptions> configureSession, string? authorizationPolicy = null, string? corsPolicy = null) =>
        MapTransport(app, path, server, configureSession, authorizationPolicy, corsPolicy);

    /// <summary>Maps a stateless transport configured per request, with optional discovery metadata.</summary>
    public static IEndpointConventionBuilder MapStreaikMcpTransport(this WebApplication app, string path, JsonElement? server,
        Func<HttpContext, McpServerOptions, CancellationToken, Task> configureSession, string? authorizationPolicy = null, string? corsPolicy = null) =>
        MapTransport(app, path, server, configureSession, authorizationPolicy, corsPolicy);

    /// <summary>Maps a fixed upstream transport, without imposing the local SDK's protocol version.</summary>
    public static IEndpointConventionBuilder MapStreaikMcpRelay(this WebApplication app, string path, JsonElement server,
        RequestDelegate relay, string? authorizationPolicy, string corsPolicy)
    {
        var endpoint = app.MapMethods(path, ["POST", "GET", "DELETE"], relay)
            .WithMetadata(new McpDiscovery.Export(path, server.Clone(), authorizationPolicy)).RequireCors(corsPolicy);
        return authorizationPolicy is null ? endpoint.AllowAnonymous() : endpoint.RequireAuthorization(authorizationPolicy);
    }

    public static IEndpointConventionBuilder MapStreaikMcpTransport(this WebApplication app, string path,
        Func<HttpContext, McpServerOptions, CancellationToken, Task> configureSession, string authorizationPolicy, string? corsPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        return MapTransport(app, path, null, configureSession, authorizationPolicy, corsPolicy);
    }

    /// <summary>Maps a protected MCP transport whose concrete paths and server documents are resolved at discovery time.</summary>
    public static IEndpointConventionBuilder MapStreaikMcpTransport(this WebApplication app, string path,
        Func<HttpContext, McpServerOptions, CancellationToken, Task> configureSession, string authorizationPolicy, string? corsPolicy,
        Func<HttpContext, IAsyncEnumerable<(string Path, JsonElement Server)>> discover) =>
        app.MapStreaikMcpTransport(path, configureSession, authorizationPolicy, corsPolicy)
            .WithMetadata(new McpDiscovery.ExportSource(discover, authorizationPolicy));

    private static IEndpointConventionBuilder MapTransport(WebApplication app, string path, JsonElement? server,
        object configureSession, string? authorizationPolicy, string? corsPolicy)
    {
        var endpoint = app.MapMcp(path).WithMetadata(configureSession);
        if (corsPolicy is not null) endpoint.RequireCors(corsPolicy);
        if (server is { } document) endpoint.WithMetadata(new McpDiscovery.Export(path, document.Clone(), authorizationPolicy));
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

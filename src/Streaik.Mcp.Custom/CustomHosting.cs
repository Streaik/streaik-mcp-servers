using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Custom;

public interface ICustomMcpResourceReader
{
    ValueTask<ReadResourceResult> ReadAsync(Uri uri, string input, string? mimeType, CancellationToken cancellationToken);

    async ValueTask<ReadResourceResult> ReadAsync(Uri uri, string input, string? mimeType, ResourceReadPage page, CancellationToken cancellationToken) =>
        page.ApplyToText(await ReadAsync(uri, input, mimeType, cancellationToken));
}

/// <summary>Defines the custom server IDs available in the host's root MCP namespace.</summary>
public sealed class CustomMcpRoutes(IEnumerable<string> reservedIds)
{
    private readonly HashSet<string> _reserved = reservedIds.Concat([
        "custom", "oauth", "v0.1", "custom-mcp-editor", "custom-mcp-security-editor",
        CustomHosting.ContentEditor[1..], CustomHosting.SecurityEditor[1..],
    ]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal bool IsServerId(string? id) => CustomDefinition.IsId(id) && !_reserved.Contains(id!);

    public bool IsResourcePath(string? path) => path is CustomHosting.ContentEditor or CustomHosting.SecurityEditor ||
        path is { Length: > 1 } && path[0] == '/' && IsServerId(path[1..]);

    internal static string ServerPath(string id) => "/" + id;

    internal sealed class Constraint : IRouteConstraint
    {
        public Constraint() { }

        public bool Match(HttpContext? context, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection direction) =>
            context is not null && values.TryGetValue(routeKey, out var value) && value is string id &&
            context.RequestServices.GetRequiredService<CustomMcpRoutes>().IsServerId(id) &&
            (direction != RouteDirection.IncomingRequest || context.Request.Path.Value == ServerPath(id));
    }
}

public static class CustomHosting
{
    public const string ContentEditor = "/modelcontext-editor";
    public const string SecurityEditor = "/modelcontext-security";
    private const string ServerRoute = "/{id:streaikCustomMcpId}";

    public static IServiceCollection AddStreaikCustomMcp(this IServiceCollection services, CustomMcpRoutes routes)
    {
        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.AddSingleton(routes);
        services.Configure<RouteOptions>(options => options.SetParameterPolicy<CustomMcpRoutes.Constraint>("streaikCustomMcpId"));
        services.TryAddScoped<CustomEditors>();
        return services;
    }

    public static void MapStreaikCustomMcp(this WebApplication app, string authorizationPolicy, Uri baseUri,
        Action<IEndpointConventionBuilder>? configureAuthentication = null, string? corsPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        var origin = baseUri.AbsoluteUri.TrimEnd('/');
        var serverEndpoint = app.MapStreaikMcpTransport(ServerRoute, (context, session, _) =>
        {
            ConfigureDefinition(session, (CustomDefinition)context.Items[typeof(CustomDefinition)]!);
            return Task.CompletedTask;
        }, authorizationPolicy, corsPolicy, CustomDiscovery.ReadAsync);
        configureAuthentication?.Invoke(serverEndpoint);
        serverEndpoint.Add(builder =>
        {
            var next = builder.RequestDelegate!;
            builder.RequestDelegate = async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (context.Request.RouteValues["id"] is not string id ||
                    CustomUser.From(context.User) is not { } user ||
                    await context.RequestServices.GetRequiredService<CustomEditors>().ReadCurrentAsync(user, id, context.RequestAborted) is not { } definition)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.Items[typeof(CustomDefinition)] = definition;
                await next(context);
            };
        });

        void MapEditor(string path, string name, string title, string description, string instructions, params Type[] toolTypes)
        {
            var id = path[1..];
            const string iconRoot = "https://registry.npmmirror.com/@lobehub/icons-static-png/latest/files/";
            Icon[] icons = [new() { Source = iconRoot + "dark/mcp.png", Theme = "dark" }, new() { Source = iconRoot + "light/mcp.png", Theme = "light" }];
            var server = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["$schema"] = McpDiscovery.ServerSchema, ["name"] = id, ["title"] = title,
                ["description"] = description, ["icons"] = icons,
                ["version"] = CustomDefinition.InitialVersion, ["remotes"] = new[] { new { type = "streamable-http" } },
            }, McpJsonUtilities.DefaultOptions);
            var tools = CustomEditorTools.Create(toolTypes);
            foreach (var tool in tools)
                if (tool.ProtocolTool.Name.StartsWith("model_context_", StringComparison.Ordinal) && tool.ProtocolTool.Icons is not { Count: > 0 })
                    tool.ProtocolTool.Icons = icons;
            var endpoint = app.MapStreaikMcpTransport(path, server, session =>
            {
                session.ServerInfo = new() { Name = name, Title = title, Description = description, Icons = icons, Version = CustomDefinition.InitialVersion };
                session.ServerInstructions = instructions;
                session.ToolCollection = tools;
            }, authorizationPolicy, corsPolicy).WithMetadata(new CustomEditorTools.EditorOrigin(origin));
            configureAuthentication?.Invoke(endpoint);
            endpoint.Add(builder =>
            {
                var next = builder.RequestDelegate!;
                builder.RequestDelegate = context =>
                {
                    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                        limit.MaxRequestBodySize = CustomDefinition.MaxBytes * 2;
                    return next(context);
                };
            });
        }

        MapEditor(ContentEditor, "ModelContext-Editor", "ModelContext Editor", "Admin tool to browse and edit MCP servers, resources and prompts for governance.",
            "Use the read-only ModelContextEditor list/get/search tools to retrieve servers, resources, resourceTemplates, prompts and statistics. Use mutation tools only when items need to be created, updated or deleted.",
            typeof(CustomContentTools), typeof(CustomPromptTools), typeof(CustomResourceTools), typeof(LegacyContentTools));
        MapEditor(SecurityEditor, "ModelContext-Security", "ModelContext Security", "Manage MCP server security: owners, access groups and protected resource settings.",
            "Only owners can edit servers. Use the read-only ModelContextEditor list/search tools to retrieve editable MCP servers and their metadata. Security groups can grant connection access; custom MCP servers remain protected.",
            typeof(CustomSecurityTools), typeof(LegacySecurityTools));
    }

    internal static void ConfigureDefinition(McpServerOptions session, CustomDefinition definition)
    {
        session.ServerInfo = definition.ServerInfo;
        session.ServerInstructions = definition.Instructions;
        session.ToolCollection = null;
        var handlers = session.Handlers = new();
        if (definition.Prompts.Length > 0)
        {
            handlers.ListPromptsHandler = (_, _) => ValueTask.FromResult(new ListPromptsResult { Prompts = definition.Prompts.Select(item => item.Template).ToArray() });
            handlers.GetPromptHandler = (request, _) => ValueTask.FromResult(Render(definition, request.Params!));
        }
        handlers.ListResourcesHandler = (_, _) => ValueTask.FromResult(new ListResourcesResult { Resources = definition.Resources });
        handlers.ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(new ListResourceTemplatesResult { ResourceTemplates = definition.ResourceTemplates });
        handlers.ReadResourceHandler = (request, ct) =>
        {
            var input = request.Params?.Uri;
            if (!CustomResourceUris.TryHttps(input, out var uri)) throw NotFound();
            var exact = Array.Find(definition.Resources, item => item.Uri == input);
            var template = exact is null ? Array.Find(definition.ResourceTemplates, item => CustomResourceUris.Matches(item.UriTemplate, uri)) : null;
            var page = ResourceReadPage.FromMetadata(request.Params!.Meta);
            return request.Services!.GetRequiredService<ICustomMcpResourceReader>().ReadAsync(uri, input!, exact?.MimeType ?? template?.MimeType, page, ct);
        };
    }

    private static GetPromptResult Render(CustomDefinition definition, GetPromptRequestParams request)
    {
        var prompt = Array.Find(definition.Prompts, item => item.Template.Name == request.Name)
            ?? throw new McpProtocolException("Prompt not found.", McpErrorCode.InvalidParams);
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var argument in prompt.Template.Arguments ?? [])
        {
            if (request.Arguments?.TryGetValue(argument.Name, out var value) == true && value.ValueKind == JsonValueKind.String)
                arguments[argument.Name] = value.GetString()!;
            else if (argument.Required == true)
                throw new McpProtocolException($"Missing prompt argument '{argument.Name}'.", McpErrorCode.InvalidParams);
        }
        var text = Regex.Replace(prompt.Prompt, @"\{([A-Za-z0-9_-]+)\}", match => arguments.GetValueOrDefault(match.Groups[1].Value) ?? "");
        return new() { Description = prompt.Template.Description, Messages = [new() { Role = Role.User, Content = new TextContentBlock { Text = text } }] };
    }

    private static McpProtocolException NotFound() => new("Resource not found in this MCP server.", McpErrorCode.ResourceNotFound);
}

internal sealed record CustomUser(Guid Tenant, Guid Id, IReadOnlySet<Guid> Groups)
{
    internal static CustomUser? From(ClaimsPrincipal claims) => claims.Identity?.IsAuthenticated == true &&
        Guid.TryParse(claims.FindFirst("tid")?.Value, out var tenant) && tenant != Guid.Empty &&
        Guid.TryParse(claims.FindFirst("oid")?.Value, out var id) && id != Guid.Empty
            ? new(tenant, id, claims.FindAll("groups").Select(claim => Guid.TryParse(claim.Value, out var group) ? group : Guid.Empty)
                .Where(group => group != Guid.Empty).ToHashSet()) : null;
}

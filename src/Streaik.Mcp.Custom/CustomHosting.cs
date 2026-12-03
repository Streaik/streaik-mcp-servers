using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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
}

public static class CustomHosting
{
    public const string ContentEditor = "/custom-mcp-editor";
    public const string SecurityEditor = "/custom-mcp-security-editor";
    private const string ReleasePrefix = "/custom";
    public const string ReleaseRoute = ReleasePrefix + "/{id}/{version}";

    internal static string ReleasePath(string id, string version) => $"{ReleasePrefix}/{id}/{version}";

    public static bool IsResourcePath(string? path) => path is ContentEditor or SecurityEditor ||
        (path?.Split('/') is ["", "custom", var id, var version] && CustomDefinition.IsId(id) && CustomDefinition.IsVersion(version));

    public static IServiceCollection AddStreaikCustomMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddScoped<CustomEditors>();
        return services;
    }

    public static void MapStreaikCustomMcp(this WebApplication app, string authorizationPolicy, Uri baseUri,
        Action<IEndpointConventionBuilder>? configureAuthentication = null, string? corsPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        var origin = baseUri.AbsoluteUri.TrimEnd('/');
        var release = app.MapStreaikMcpTransport(ReleaseRoute, (context, session, _) =>
        {
            ConfigureRelease(session, (CustomDefinition)context.Items[typeof(CustomDefinition)]!);
            return Task.CompletedTask;
        }, authorizationPolicy, corsPolicy, CustomDiscovery.ReadAsync);
        configureAuthentication?.Invoke(release);
        release.Add(builder =>
        {
            var next = builder.RequestDelegate!;
            builder.RequestDelegate = async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (context.Request.RouteValues["id"] is not string id || !CustomDefinition.IsId(id) ||
                    context.Request.RouteValues["version"] is not string version || !CustomDefinition.IsVersion(version) ||
                    CustomUser.From(context.User) is not { } user ||
                    await context.RequestServices.GetRequiredService<CustomEditors>().ReadReleaseAsync(user, id, version, context.RequestAborted) is not { } definition)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.Items[typeof(CustomDefinition)] = definition;
                await next(context);
            };
        });

        void MapEditor(string path, string title, bool security)
        {
            var id = path[1..];
            var server = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["$schema"] = McpDiscovery.ServerSchema, ["name"] = id, ["title"] = title,
                ["description"] = security ? "Manage owners and visibility of custom MCP servers." : "Find, edit and publish custom MCP servers.",
                ["version"] = CustomDefinition.InitialVersion, ["remotes"] = new[] { new { type = "streamable-http" } },
            });
            var endpoint = app.MapStreaikMcpTransport(path, server, session =>
            {
                session.ServerInfo = new() { Name = id, Title = title, Version = CustomDefinition.InitialVersion };
                session.ToolCollection = CustomEditorTools.Create(security);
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

        MapEditor(ContentEditor, "Custom MCP Editor", false);
        MapEditor(SecurityEditor, "Custom MCP Security Editor", true);
    }

    internal static void ConfigureRelease(McpServerOptions session, CustomDefinition definition)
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
        if (definition.Resources.Length == 0 && definition.ResourceTemplates.Length == 0) return;
        handlers.ListResourcesHandler = (_, _) => ValueTask.FromResult(new ListResourcesResult { Resources = definition.Resources });
        handlers.ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(new ListResourceTemplatesResult { ResourceTemplates = definition.ResourceTemplates });
        handlers.ReadResourceHandler = (request, ct) =>
        {
            var input = request.Params?.Uri;
            if (!CustomResourceUris.TryHttps(input, out var uri)) throw NotFound();
            var exact = Array.Find(definition.Resources, item => item.Uri == input);
            var template = exact is null ? Array.Find(definition.ResourceTemplates, item => CustomResourceUris.Matches(item.UriTemplate, uri)) : null;
            if (exact is null && template is null) throw NotFound();
            return request.Services!.GetRequiredService<ICustomMcpResourceReader>().ReadAsync(uri, input!, exact?.MimeType ?? template?.MimeType, ct);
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

    private static McpProtocolException NotFound() => new("Resource not found in this MCP version.", McpErrorCode.ResourceNotFound);
}

internal sealed record CustomUser(Guid Tenant, Guid Id, IReadOnlySet<Guid> Groups)
{
    internal static CustomUser? From(ClaimsPrincipal claims) => claims.Identity?.IsAuthenticated == true &&
        Guid.TryParse(claims.FindFirst("tid")?.Value, out var tenant) && tenant != Guid.Empty &&
        Guid.TryParse(claims.FindFirst("oid")?.Value, out var id) && id != Guid.Empty
            ? new(tenant, id, claims.FindAll("groups").Select(claim => Guid.TryParse(claim.Value, out var group) ? group : Guid.Empty)
                .Where(group => group != Guid.Empty).ToHashSet()) : null;
}

using Streaik.Mcp.Custom;
using Streaik.Mcp.Custom.AzureBlob;

namespace Streaik.Mcp.EntraAuth;

internal static class CustomMcpEntra
{
    internal static void AddCustomMcp(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("CustomMcp")!;
        var name = configuration["Mcp:Custom:Container"];
        services.AddSingleton<ICustomMcpStore>(new CustomBlobStore(connection, string.IsNullOrWhiteSpace(name) ? CustomBlobStore.DefaultContainer : name));
        services.AddStreaikCustomMcp(EntraProfiles.CustomRoutes);
        services.AddCustomWebResources<CustomEntraAccess>();
        services.Configure<CustomWebResourceOptions>(configuration.GetSection("Mcp:Custom:Resources"));
    }

    internal static void MapCustomMcp(this WebApplication app, EntraProfiles settings)
    {
        app.MapStreaikCustomMcp(McpOAuth.Policy, new Uri(settings.BaseUrl), endpoint => endpoint.WithMetadata(
            (Func<HttpContext, McpResource?>)(context => settings.CustomResource(context.Request.Path.Value ?? ""))), "StreaikMcp");

        var metadataBase = EntraProfiles.ResourceMetadata + settings.Prefix;
        IResult Metadata(HttpContext context, string path) =>
            context.Request.Path.Value == metadataBase + path && settings.CustomResource(path) is { } resource ? Results.Json(new
            {
                resource = resource.Url, authorization_servers = new[] { settings.Issuer(resource.Profile) },
                scopes_supported = new[] { resource.Profile.Scope }, bearer_methods_supported = new[] { "header" },
            }) : Results.NotFound();

        app.MapGet(metadataBase + "/{id}", (string id, HttpContext context) => Metadata(context, "/" + id))
            .AllowAnonymous().RequireCors("StreaikMcp");
        foreach (var path in new[] { CustomHosting.ContentEditor, CustomHosting.SecurityEditor })
            app.MapGet(metadataBase + path, (HttpContext context) => Metadata(context, path)).AllowAnonymous().RequireCors("StreaikMcp");
    }

    private sealed class CustomEntraAccess(IHttpContextAccessor accessor, IEntraTokens tokens) : ICustomWebAccess
    {
        private ValidatedMcpAccess? Access => accessor.HttpContext?.Features.Get<ValidatedMcpAccess>() is { Resource.Custom: true } access ? access : null;
        public string? SharePointTenant => Access?.Resource.Profile.SharePointTenantName;
        public Task<string?> GetTokenAsync(string scope, CancellationToken ct) => Access is { } access
            ? tokens.ExchangeAsync(access.Resource.Profile, new()
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["requested_token_use"] = "on_behalf_of",
                ["assertion"] = access.Assertion.Token, ["scope"] = scope,
            }, ct) : Task.FromResult<string?>(null);
    }
}

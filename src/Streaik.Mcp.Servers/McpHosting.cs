using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers.Anthropic;
using Streaik.Mcp.Servers.Anthropic.Agents;
using Streaik.Mcp.Servers.Anthropic.Environments;
using Streaik.Mcp.Servers.Anthropic.MemoryStores;
using Streaik.Mcp.Servers.Anthropic.Vaults;
using Streaik.Mcp.Servers.Google.AgentEditor;
using Streaik.Mcp.Servers.Google.Agents;
using Streaik.Mcp.Servers.OpenAI.Agents;
using Streaik.Mcp.Servers.Rijksoverheid;
using Streaik.Providers;
using Streaik.Providers.OpenAI;

namespace Streaik.Mcp.Servers;

public static class McpHosting
{
    public const string ProtocolVersion = McpTransport.ProtocolVersion;
    private static readonly Dictionary<string, ServerDefinition> Implementations = new(StringComparer.Ordinal)
    {
        ["openai-images"] = new(_ => OpenAIImages.CreateTools(), OpenAIProvider.Id, "api.openai.com"),
        ["google-images"] = new(_ => GoogleImages.CreateTools(), "google", "generativelanguage.googleapis.com"),
        ["google-agents"] = new(_ => AgentToolSupport.CreateTools(typeof(GoogleAgents)), "google", "generativelanguage.googleapis.com", ReadResource: AgentApi.Google.ReadAsync),
        ["openai-agents"] = new(_ => AgentToolSupport.CreateTools(typeof(OpenAIAgents)), OpenAIProvider.Id, "api.openai.com", ReadResource: AgentApi.OpenAI.ReadAsync),
        ["google-agent-editor"] = new(_ => AgentToolSupport.CreateTools(typeof(GoogleAgentEditor)), "google", "generativelanguage.googleapis.com",
            DelegatedOnly: true, CentralHeader: "x-goog-api-key"),
        [AzureVault.ServerId] = new(_ => AgentToolSupport.CreateTools(typeof(AzureVault)), ReadResource: AzureVault.ReadAsync, DelegatedOnly: true),
        ["anthropic-skills"] = new(AnthropicSkills.CreateTools, "anthropic", AnthropicApi.Host, ReadResource: AnthropicResources.Reader("skills")),
        ["anthropic-agents"] = AnthropicServer("agents", typeof(AnthropicAgents)),
        ["anthropic-environments"] = AnthropicServer("environments", typeof(AnthropicEnvironments)),
        ["anthropic-memories"] = AnthropicServer("memories", typeof(AnthropicMemories)),
        ["anthropic-memory-stores"] = AnthropicServer("memory-stores", typeof(AnthropicMemoryStores)),
        ["anthropic-memory-versions"] = AnthropicServer("memory-versions", typeof(AnthropicMemoryVersions)),
        ["anthropic-vaults"] = AnthropicServer("vaults", typeof(AnthropicVaults)),
        ["github-rest-countries"] = new(_ => RestCountries.CreateTools(), Complete: RestCountries.Complete),
        ["modelcontext-utils"] = new(_ => ModelContextUtils.CreateTools()),
        ["modelcontext-documentation"] = AdvertisedResourceServer("modelcontext-documentation"),
        ["nederlandwereldwijd"] = AdvertisedResourceServer("nederlandwereldwijd"),
        ["zorgkaartnederland"] = AdvertisedResourceServer("zorgkaartnederland"),
        ["tenderned"] = AdvertisedResourceServer("tenderned"),
        ["zorginzicht"] = AdvertisedResourceServer("zorginzicht"),
        ["agenttools"] = new(_ => LocalToolSupport.CreateTools(typeof(AgentTools))),
        ["http"] = new(_ => LocalToolSupport.CreateTools(typeof(HttpTools))),
        ["calcasa"] = new(_ => LocalToolSupport.CreateTools(typeof(HttpTools)), ReadResource: HttpTools.ReadCalcasaAsync,
            PublicWebFallback: false),
        [OmgevingswetClient.InformationServer] = new(_ => LocalToolSupport.CreateTools(typeof(OmgevingsinformatieTools)),
            OmgevingswetClient.InformationServer, OmgevingswetClient.InformationApi.Host, HeaderOnly: true,
            ReadResource: (request, ct) => OmgevingswetClient.ReadResourceAsync(OmgevingswetClient.InformationServer, request, ct)),
        [OmgevingswetClient.PlansServer] = new(_ => LocalToolSupport.CreateTools(typeof(RuimtelijkePlannenTools)),
            OmgevingswetClient.PlansServer, OmgevingswetClient.PlansApi.Host, HeaderOnly: true,
            ReadResource: (request, ct) => OmgevingswetClient.ReadResourceAsync(OmgevingswetClient.PlansServer, request, ct)),
        ["european-central-bank"] = new(ProviderHost: PublicDataResources.EcbApi.IdnHost, ReadResource: PublicDataResources.ReadFrom(PublicDataResources.EcbApi)),
        [PublicDataResources.EpOnlineServer] = new(Provider: PublicDataResources.EpOnlineServer,
            ProviderHost: PublicDataResources.EpOnlineApi.Host, HeaderOnly: true,
            ReadResource: PublicDataResources.ReadApis([PublicDataResources.EpOnlineApi], new(PublicDataResources.EpOnlineServer,
                "Supply your raw EP Online API key in the Authorization header, without a Bearer prefix.", "Authorization"))),
        ["tweede-kamer"] = new(ProviderHost: PublicDataResources.TweedeKamerApi.IdnHost, ReadResource: PublicDataResources.ReadFrom(PublicDataResources.TweedeKamerApi)),
        ["stedin-eklok"] = new(ProviderHost: PublicDataResources.EKlokApi.IdnHost, ReadResource: PublicDataResources.ReadFrom(PublicDataResources.EKlokApi)),
        ["basisregistratie-adressen-gebouwen"] = ResourceServer("api.bag.kadaster.nl", ["/lvbag/individuelebevragingen/v2/"],
            new("basisregistratie-adressen-gebouwen", "Supply your BAG API key in the X-Api-Key header.", "X-Api-Key", AcceptCrs: "epsg:28992")),
        ["centraal-bureau-statistiek"] = ResourceServer("datasets.cbs.nl", ["/odata/v1/"]),
        ["dienst-uitvoering-onderwijs"] = ResourceServer("onderwijsdata.duo.nl", ["/api/3/action/datastore_search"]),
        ["luchtmeetnet"] = ResourceServer("api.luchtmeetnet.nl", ["/open_api/"]),
        ["pdok"] = ResourceServer("service.pdok.nl", ["/lv/bag/wms/v2_0", "/kadaster/bestuurlijkegebieden/wms/v1_0",
            "/kadaster/kadastralekaart/wms/v5_0", "/brt/top10nl/wms/v1_0"]),
        ["pexels"] = ResourceServer("api.pexels.com", ["/v1/", "/videos/"],
            new("pexels", "Supply your raw Pexels API key in the Authorization header, without a Bearer prefix.", "Authorization")),
        ["pixabay"] = ResourceServer("pixabay.com", ["/api/", "/api/videos/"],
            new("pixabay", "Supply your Pixabay API key in the X-Pixabay-Api-Key header.", PixabayQuery: true)),
        ["unsplash"] = ResourceServer("api.unsplash.com", ["/search/", "/stats/", "/topics", "/topics/"],
            new("unsplash", "Supply your Unsplash access key as Authorization: Client-ID <access key>.", "Authorization", "Client-ID")),
    };

    private static readonly ServerEntry[] Servers = McpCatalog.Servers.Values.Where(entry => !entry.Simplicate && (entry.Obo is null || Implementations.ContainsKey(entry.Id)))
        .Select(entry =>
        {
            if (!Implementations.TryGetValue(entry.Id, out var implementation))
                throw new InvalidOperationException($"No MCP implementation for '{entry.Id}'.");

            ProviderBinding? credentials = null;
            if (implementation.Provider is { } provider)
            {
                if (implementation.CentralHeader is { } centralHeader)
                    credentials = new(entry.Id, provider, implementation.ProviderHost!, centralHeader, null);
                else
                {
                    var header = entry.Server.GetProperty("remotes")[0].GetProperty("headers")[0];
                    var format = header.TryGetProperty("value", out var value) ? value.GetString() : null;
                    var separator = format?.IndexOf(' ') ?? -1;
                    credentials = new(entry.Id, provider, implementation.ProviderHost!, header.GetProperty("name").GetString()!,
                        separator > 0 ? format![..separator] : null, implementation.HeaderOnly);
                }
            }

            return new ServerEntry(entry, implementation, credentials, new CatalogPrompts(entry),
                implementation.ReadResource is null ? null : new CatalogResources(entry, implementation.ReadResource));
        }).ToArray();

    public static IReadOnlyList<string> ServerIds { get; } = Array.AsReadOnly(Servers.Select(server => server.Catalog.Id).ToArray());

    public static McpProviderAccess ResolveProviderAccess(IConfiguration configuration, bool headerAuth = false) =>
        new(configuration, headerAuth, Servers.Select(server => server.Credentials).OfType<ProviderBinding>());

    public static IServiceCollection AddStreaikMcp(this IServiceCollection services, IConfiguration configuration, bool headerAuth) =>
        services.AddStreaikMcp(configuration, ResolveProviderAccess(configuration, headerAuth));

    public static IServiceCollection AddStreaikMcp(this IServiceCollection services, IConfiguration configuration, McpProviderAccess access)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(access);
        services.AddOpenAI();
        services.AddHttpClient(OpenAIProvider.Id).ConfigurePrimaryHttpMessageHandler(ProviderHandler)
            .AddHttpMessageHandler(() => new ProviderErrors("OpenAI"));
        services.Replace(ServiceDescriptor.Scoped<IProviderCredentials, RequestCredentials>());
        services.AddScoped<ImageInputs>();
        DelegatedFiles.AddServices(services);
        services.AddHttpClient("mcp-media", c => c.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false });
        services.AddHttpClient("mcp-google", c => c.BaseAddress = new Uri("https://generativelanguage.googleapis.com/"))
            .ConfigurePrimaryHttpMessageHandler(ProviderHandler).AddHttpMessageHandler(() => new ProviderErrors("Google"));
        services.AddHttpClient("mcp-anthropic", c => c.BaseAddress = new Uri("https://api.anthropic.com/"))
            .ConfigurePrimaryHttpMessageHandler(ProviderHandler).AddHttpMessageHandler(() => new ProviderErrors("Anthropic"));
        services.AddHttpClient(AgentApi.OpenAIClient).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(ProviderHandler);
        services.AddHttpClient(AzureVault.ClientName).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(ProviderHandler);
        services.AddHttpClient(AgentFileInputs.ClientName, c => c.Timeout = TimeSpan.FromSeconds(20)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false });
        services.AddHttpClient(AnthropicInputs.ClientName).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false });
        services.AddScoped<OmgevingswetClient>();
        services.AddHttpClient(OmgevingswetClient.ClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(ProviderHandler).RedactLoggedHeaders(_ => true);
        services.AddHttpClient(PublicDataResources.ClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(ProviderHandler).RedactLoggedHeaders(_ => true);
        services.AddHttpClient(PublicDataResources.PixabayClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            })
            .RemoveAllLoggers().AddHttpMessageHandler(() => new PublicDataResources.PixabayQueryHandler())
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                // This client sends a query secret. Skip HttpClientFactory logging and the runtime HTTP activity handler.
                var handler = PublicWebResources.CreateHandler();
                handler.ActivityHeadersPropagator = null;
                return handler;
            });
        ResourceContentDecoding.AddServices(services);
        PublicWebResources.AddServices(services);
        services.AddStreaikMcpTransport()
            .WithRequestFilters(filters => filters.AddReadResourceFilter(ResourceContentDecoding.Filter));

        var origins = configuration.GetSection("Mcp:BrowserOrigins").Get<string[]>() ?? [];
        services.AddCors(options => options.AddPolicy("StreaikMcp", policy => policy.WithOrigins(origins)
            .WithMethods("GET", "POST")
            .AllowAnyHeader() // SDK routing headers vary by method. CORS remains restricted to configured origins.
            .WithExposedHeaders(McpTransport.VersionHeader, "WWW-Authenticate")));
        return services;
    }

    public static void MapStreaikMcp(this WebApplication app, string? authorizationPolicy = null,
        Action<string, IEndpointConventionBuilder>? configureServer = null) =>
        app.MapStreaikMcp(authorizationPolicy, configureServer, configureRoute: null);

    /// <summary>Maps the fixed servers. Route conventions receive the individual path; server conventions apply to all its paths.</summary>
    public static void MapStreaikMcp(this WebApplication app, string? authorizationPolicy,
        Action<string, IEndpointConventionBuilder>? configureServer, Action<string, IEndpointConventionBuilder>? configureRoute)
    {
        var access = app.Services.GetRequiredService<McpProviderAccess>();
        foreach (var server in Servers)
        {
            var id = server.Catalog.Id;
            if (server.Implementation.DelegatedOnly && string.IsNullOrWhiteSpace(authorizationPolicy)) continue;
            var managed = server.Implementation.DelegatedOnly || access.IsManaged(id);
            if (managed && (string.IsNullOrWhiteSpace(authorizationPolicy) ||
                !app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IMcpOnBehalfOf))))
                throw new InvalidOperationException($"Managed MCP '{id}' requires Microsoft OAuth and delegated OBO configuration.");

            var endpoint = MapFixedRoutes(app, id, server.Catalog, managed ? authorizationPolicy : null, session =>
            {
                session.ServerInfo = server.Catalog.CreateServerInfo();
                session.ServerInstructions = server.Catalog.Instructions;
                if (server.Implementation.CreateTools is { } createTools)
                {
                    session.ToolCollection = createTools(managed);
                    if (server.Credentials is null or { HeaderOnly: true })
                        foreach (var tool in session.ToolCollection)
                            if (tool.ProtocolTool.Icons is not { Count: > 0 }) tool.ProtocolTool.Icons = session.ServerInfo.Icons;
                }
                if (server.Prompts.Any || server.Implementation.Complete is not null || server.Resources is not null)
                {
                    session.Handlers = new McpServerHandlers { CompleteHandler = server.Implementation.Complete };
                    server.Prompts.Configure(session.Handlers);
                    server.Resources?.Configure(session.Handlers);
                }
                if (server.Implementation.PublicWebFallback)
                    PublicWebResources.ConfigureFallback(session, uri => uri.IdnHost == server.Implementation.ProviderHost ||
                        server.Resources?.Advertises(uri.AbsoluteUri) == true || id == AzureVault.ServerId && AzureVault.OwnsResource(uri));
            }, configureRoute).WithMetadata(new ProviderEndpoint(server.Credentials, managed));
            configureServer?.Invoke(id, endpoint);
        }
    }

    public static void MapStreaikMcpAccessMetadata(this WebApplication app, bool graphObo)
    {
        var access = app.Services.GetRequiredService<McpProviderAccess>();
        var modes = Servers.Where(server => server.Credentials is not null && !server.Implementation.DelegatedOnly)
            .SelectMany(server => server.Catalog.RoutePaths.Select(path => (Id: path[1..], Managed: access.IsManaged(server.Catalog.Id))))
            .ToDictionary(route => route.Id, route => route.Managed ? "delegated" : "headers", StringComparer.Ordinal);
        app.MapGet("/.well-known/streaik-mcp-access", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { providerModes = modes, graphObo });
        }).AllowAnonymous();
    }

    // Opt-in transports must supply an authorization policy; the public sample only maps the built-ins above.
    public static IEndpointConventionBuilder MapProtectedStreaikMcp(this WebApplication app, string id,
        string authorizationPolicy, Action<McpServerOptions> configureSession) =>
        app.MapProtectedStreaikMcp(id, authorizationPolicy, configureSession, configureRoute: null);

    public static IEndpointConventionBuilder MapProtectedStreaikMcp(this WebApplication app, string id,
        string authorizationPolicy, Action<McpServerOptions> configureSession, Action<string, IEndpointConventionBuilder>? configureRoute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        return MapFixedRoutes(app, id, McpCatalog.Servers.GetValueOrDefault(id), authorizationPolicy, configureSession, configureRoute);
    }

    private static IEndpointConventionBuilder MapFixedRoutes(WebApplication app, string id, McpCatalog.Entry? entry,
        string? authorizationPolicy, Action<McpServerOptions> configureSession, Action<string, IEndpointConventionBuilder>? configureRoute)
    {
        var canonical = entry?.CanonicalPath ?? $"/{id}";
        var endpoints = (entry?.RoutePaths ?? [canonical]).Select(path =>
        {
            // The alias is a full transport, but discovery must publish only the canonical path.
            var endpoint = app.MapStreaikMcpTransport(path, path == canonical ? entry?.Server : null,
                configureSession, authorizationPolicy, "StreaikMcp").WithMetadata(new McpUsage.EndpointPath(path));
            configureRoute?.Invoke(path, endpoint);
            return endpoint;
        }).ToArray();
        return endpoints.Length == 1 ? endpoints[0] : new FixedRouteEndpoints(endpoints);
    }

    private sealed class FixedRouteEndpoints(IEndpointConventionBuilder[] endpoints) : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
            foreach (var endpoint in endpoints) endpoint.Add(convention);
        }

        public void Finally(Action<EndpointBuilder> convention)
        {
            foreach (var endpoint in endpoints) endpoint.Finally(convention);
        }
    }

    internal static bool IsManagedProviderRequest(HttpContext? context) =>
        context?.GetEndpoint()?.Metadata.GetMetadata<ProviderEndpoint>() is { Managed: true };

    private static SocketsHttpHandler ProviderHandler() => new() { UseCookies = false, AllowAutoRedirect = false };

    private static ServerDefinition AnthropicServer(string resource, Type tools) => new(_ => LocalToolSupport.CreateTools(tools),
        "anthropic", AnthropicApi.Host, ReadResource: AnthropicResources.Reader(resource));

    private static ServerDefinition AdvertisedResourceServer(string id) => new(
        ReadResource: AdvertisedPublicResources.CreateReader(McpCatalog.Servers[id]), PublicWebFallback: false);

    private static ServerDefinition ResourceServer(string host, string[] paths, PublicDataResources.ApiKey? key = null)
        => new(Provider: key?.Provider, ProviderHost: host, HeaderOnly: key is not null,
            ReadResource: PublicDataResources.ReadApis(paths.Select(path => new Uri($"https://{host}{path}")).ToArray(), key),
            PublicWebFallback: key?.PixabayQuery != true);

    private sealed class RequestCredentials(IHttpContextAccessor accessor, McpProviderAccess access) : IProviderCredentials
    {
        public string? GetApiKey(string providerId)
        {
            var context = accessor.HttpContext;
            if (context?.GetEndpoint()?.Metadata.GetMetadata<ProviderEndpoint>() is not { Binding: { } binding } endpoint ||
                binding.Provider != providerId)
                return null;

            if (endpoint.Managed)
                return context.User.Identity?.IsAuthenticated == true ? access.GetKey(binding.ServerId) : null;

            return context.Request.Headers.TryGetValue(binding.Header, out var values) && values.Count == 1 &&
                values[0] is { } value ? binding.ParseHeader(value) : null;
        }
    }

    private sealed record ServerDefinition(Func<bool, McpServerPrimitiveCollection<McpServerTool>>? CreateTools = null, string? Provider = null, string? ProviderHost = null,
        McpRequestHandler<CompleteRequestParams, CompleteResult>? Complete = null, bool HeaderOnly = false,
        McpRequestHandler<ReadResourceRequestParams, ReadResourceResult>? ReadResource = null, bool DelegatedOnly = false, string? CentralHeader = null,
        bool PublicWebFallback = true);

    private sealed record ProviderEndpoint(ProviderBinding? Binding, bool Managed);

    private sealed record ServerEntry(McpCatalog.Entry Catalog, ServerDefinition Implementation, ProviderBinding? Credentials, CatalogPrompts Prompts,
        CatalogResources? Resources);
}

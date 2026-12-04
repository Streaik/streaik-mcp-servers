using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Servers.Simplicate;

public sealed class SimplicateCredentials
{
    public const string KeyHeader = "Authentication-Key";
    public const string SecretHeader = "Authentication-Secret";
    internal string Key { get; }
    internal string Secret { get; }

    private SimplicateCredentials(string key, string secret) => (Key, Secret) = (key, secret);

    public static SimplicateCredentials? Create(string? key, string? secret) =>
        Valid(key) && Valid(secret) ? new(key!, secret!) : null;

    private static bool Valid(string? value) => value is { Length: > 0 and <= 4096 } &&
        value.All(character => character is >= '!' and <= '~' and not (':' or ','));

    internal static ValueTask<SimplicateCredentials?> FromHeaders(HttpContext context, CancellationToken ct)
    {
        return ValueTask.FromResult(Create(SimplicateHosting.SingleHeader(context, KeyHeader), SimplicateHosting.SingleHeader(context, SecretHeader)));
    }
}

public interface ISimplicateUserCredentials
{
    ValueTask<SimplicateCredentials?> GetAsync(HttpContext context, CancellationToken ct);
}

public sealed class SimplicateOptions
{
    public const string OrganizationHeader = "Simplicate-Organization";

    private SimplicateOptions(string organization) => Organization = organization;
    public string Organization { get; }
    internal Uri Api { get; private init; } = null!;
    internal Uri Upstream { get; private init; } = null!;

    public static SimplicateOptions? Read(IConfiguration configuration)
    {
        if (configuration["Simplicate:Organization"] is not { Length: > 0 } organization) return null;
        return FromOrganization(organization) ?? throw new InvalidOperationException("Simplicate:Organization must be one DNS label.");
    }

    internal static SimplicateOptions? FromOrganization(string? organization)
    {
        if (organization is not { Length: > 0 and <= 63 } ||
            !Regex.IsMatch(organization, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)) return null;
        organization = organization.ToLowerInvariant();
        return new(organization)
        {
            Api = new($"https://{organization}.simplicate.app/api/v2/"),
            Upstream = new($"https://{organization}.mcp.simplicate.com/mcp"),
        };
    }
}

internal sealed record SimplicateRequestAccess(SimplicateOptions Target, SimplicateCredentials Credentials);

public static class SimplicateHosting
{
    internal const string RestClient = "simplicate-rest";
    internal const string RelayClient = "simplicate-mcp";
    private static readonly object AccessKey = new();

    internal static string? SingleHeader(HttpContext context, string name) =>
        context.Request.Headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    internal static SimplicateRequestAccess GetSimplicateAccess(this HttpContext? context) =>
        context?.Items[AccessKey] as SimplicateRequestAccess ?? throw new McpException("Valid Simplicate credentials are required.");

    public static void AddSimplicate(this IServiceCollection services, SimplicateOptions options)
    {
        services.AddSingleton(options);
        services.AddSimplicate();
        services.AddHttpClient(SimplicateOutlook.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(Handler);
    }

    public static void AddSimplicate(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.AddScoped<SimplicateApi>();
        services.AddSingleton<SimplicateRelay>();
        services.AddHttpClient(RestClient, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(Handler);
        services.AddHttpClient(RelayClient, client => client.Timeout = TimeSpan.FromSeconds(30))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(Handler);
    }

    private static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10),
        AutomaticDecompression = DecompressionMethods.None,
    };

    public static void MapSimplicateHeaderAuth(this WebApplication app) => app.MapSimplicateCore(null, null, null);

    public static void MapSimplicate(this WebApplication app, SimplicateOptions options, string entraPolicy,
        Action<string, IEndpointConventionBuilder>? bindResource = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(entraPolicy);
        if (!app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ISimplicateUserCredentials)))
            throw new InvalidOperationException("Entra Simplicate requires a per-user credential resolver.");
        app.MapSimplicateCore(options, entraPolicy, bindResource);
    }

    private static void MapSimplicateCore(this WebApplication app, SimplicateOptions? options, string? entraPolicy,
        Action<string, IEndpointConventionBuilder>? bindResource)
    {
        foreach (var entry in McpCatalog.Servers.Values.Where(entry => entry.Simplicate &&
            (!entry.SimplicateEntraOnly || entraPolicy is not null)))
        foreach (var path in entry.RoutePaths)
        {
            var metadata = path == entry.CanonicalPath ? entry.Server : (System.Text.Json.JsonElement?)null;
            var endpoint = entry.Id == "simplicate"
                ? app.MapStreaikMcpRelay(path, entry.Server,
                    app.Services.GetRequiredService<SimplicateRelay>().RelayAsync, entraPolicy, "SimplicateMcp")
                : app.MapStreaikMcpTransport(path, metadata,
                    SimplicateModules.Configure(entry), entraPolicy, "SimplicateMcp");

            bindResource?.Invoke(path, endpoint);
            endpoint.Add(builder =>
            {
                var next = builder.RequestDelegate!;
                builder.RequestDelegate = async context =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    var ct = context.RequestAborted;
                    if (entraPolicy is not null && (context.User.Identity?.IsAuthenticated != true ||
                        context.Request.Headers.ContainsKey(SimplicateOptions.OrganizationHeader) ||
                        context.Request.Headers.ContainsKey(SimplicateCredentials.KeyHeader) ||
                        context.Request.Headers.ContainsKey(SimplicateCredentials.SecretHeader)))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    var credentials = entraPolicy is null
                        ? await SimplicateCredentials.FromHeaders(context, ct)
                        : await context.RequestServices.GetRequiredService<ISimplicateUserCredentials>().GetAsync(context, ct);
                    if (credentials is null)
                    {
                        context.Response.StatusCode = entraPolicy is null ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsJsonAsync(new { error = "Valid Simplicate credentials are required." }, ct);
                        return;
                    }
                    var target = options ?? SimplicateOptions.FromOrganization(SingleHeader(context, SimplicateOptions.OrganizationHeader));
                    if (target is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsJsonAsync(new { error = $"Send one {SimplicateOptions.OrganizationHeader} header containing only the Simplicate subdomain." }, ct);
                        return;
                    }
                    context.Items[AccessKey] = new SimplicateRequestAccess(target, credentials);
                    try { await next(context); }
                    finally { context.Items.Remove(AccessKey); }
                };
            });
        }
    }

    public static void AddSimplicateCors(this IServiceCollection services, IConfiguration configuration) =>
        services.AddCors(options => options.AddPolicy("SimplicateMcp", policy => policy
            .WithOrigins(configuration.GetSection("Mcp:BrowserOrigins").Get<string[]>() ?? [])
            .WithMethods("GET", "POST", "DELETE").AllowAnyHeader()
            .WithExposedHeaders(McpTransport.VersionHeader, "Mcp-Session-Id", "WWW-Authenticate")));
}

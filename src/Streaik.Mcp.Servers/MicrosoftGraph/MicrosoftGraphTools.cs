using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

/// <summary>Tool registrations for the Entra Graph routes. The regular header-auth host does not register these.</summary>
public static class MicrosoftGraphTools
{
    public const string HttpClientName = "StreaikMcpGraphTools";
    internal const string Target = "graph.microsoft.com";
    internal const string Origin = "https://graph.microsoft.com";

    public static void AddServices(IServiceCollection services)
    {
        services.AddScoped<GraphToolSession>();
        services.AddScoped<GraphToolFiles>();
        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        }).RemoveAllLoggers() // Mail queries and object identifiers are private user data.
          .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
          .AddHttpMessageHandler(() => new GraphOriginHandler());
    }

    private static readonly IReadOnlyDictionary<string, MethodInfo[]> Methods = new Dictionary<string, Type[]>
    {
        ["microsoft-outlook-mail"] = [typeof(GraphOutlookMail)],
        ["microsoft-outlook-calendar"] = [typeof(GraphOutlookCalendar)],
        ["microsoft-onenote"] = [typeof(GraphOneNote), typeof(GraphOneNoteCrud)],
    }.ToDictionary(entry => entry.Key, entry => entry.Value.SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
        .Where(method => method.IsDefined(typeof(McpServerToolAttribute))).ToArray(), StringComparer.Ordinal);

    public static McpServerPrimitiveCollection<McpServerTool>? Create(string id, IList<Icon>? icons)
    {
        if (!Methods.TryGetValue(id, out var methods)) return null;
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in methods)
        {
            var tool = McpServerTool.Create(method);
            if (tool.ProtocolTool.Icons is not { Count: > 0 }) tool.ProtocolTool.Icons = icons;
            collection.Add(tool);
        }
        return collection;
    }

    private sealed class GraphOriginHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } uri ||
                uri.IdnHost != Target || !uri.AbsolutePath.StartsWith("/beta/me/", StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid Microsoft Graph tool endpoint.");

            return base.SendAsync(request, cancellationToken);
        }
    }
}

internal sealed class GraphToolSession(IHttpClientFactory clients, IMcpOnBehalfOf obo) : IDisposable
{
    private HttpClient? client;

    internal async Task<HttpClient> GetHttpAsync(CancellationToken ct)
    {
        if (client is not null) return client;
        string token;
        try { token = await obo.GetAccessTokenAsync(MicrosoftGraphTools.Target, ct); }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or HttpRequestException)
        { throw new GraphToolException("Microsoft Graph delegated access was not granted. Check the configured scopes and consent."); }
        client = clients.CreateClient(MicrosoftGraphTools.HttpClientName);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    internal async Task<GraphServiceClient> GetGraphAsync(CancellationToken ct) =>
        new(await GetHttpAsync(ct), baseUrl: MicrosoftGraphTools.Origin + "/beta");

    public void Dispose() => client?.Dispose();
}

internal sealed class GraphToolException(string message) : Exception(message);

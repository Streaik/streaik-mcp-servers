using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers.OpenXml;
using Streaik.Mcp.Servers.OpenXml.ClosedXml;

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
        services.AddScoped<OneDriveCanvasFiles>();
        services.AddScoped<OneDriveSkillFiles>();
        SkillFileDownloads.AddServices(services);
        services.AddScoped<GraphWorkspaceContent>();
        SharePointPromptModel.AddServices(services);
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
        ["microsoft-outlook-mail-folders"] = [typeof(GraphOutlookMailFolders)],
        ["microsoft-outlook-delegated-mail"] = [typeof(GraphOutlookDelegatedMail)],
        ["microsoft-outlook-settings"] = [typeof(GraphOutlookSettings)],
        ["microsoft-outlook-utils"] = [typeof(GraphOutlookUtils)],
        ["microsoft-device-management"] = [typeof(GraphDevices)],
        ["microsoft-security"] = [typeof(GraphAudit)],
        ["microsoft-licensing"] = [typeof(GraphLicensing)],
        ["microsoft-my-authentication-methods"] = [typeof(GraphAuthenticationMethodsMe)],
        ["microsoft-authentication-methods"] = [typeof(GraphAuthenticationMethodsAdmin)],
        ["microsoft-copilot"] = [typeof(GraphCopilot)],
        ["microsoft-copilot-sharepoint"] = [typeof(GraphCopilotSharePointRetrieval)],
        ["microsoft-outlook-automatic-replies"] = [typeof(GraphOutlookAutomaticReplies)],
        ["microsoft-outlook-calendar"] = [typeof(GraphOutlookCalendar)],
        ["microsoft-outlook-calendar-groups"] = [typeof(GraphOutlookCalendarGroups)],
        ["microsoft-outlook-calendar-permissions"] = [typeof(GraphOutlookCalendarPermissions)],
        ["microsoft-outlook-categories"] = [typeof(GraphOutlookMasterCategories)],
        ["microsoft-onedrive-sharing"] = [typeof(GraphOneDriveSharing)],
        ["microsoft-online-meetings"] = [typeof(GraphOnlineMeetings)],
        ["microsoft-planner"] = [typeof(GraphPlanner)],
        ["microsoft-profile-card"] = [typeof(GraphProfileCardProperties)],
        ["microsoft-search-configuration"] = [typeof(GraphSearchBookmarks), typeof(GraphSearchAnswers)],
        ["microsoft-purview-ediscovery"] = [typeof(GraphEdiscoveryCases)],
        ["microsoft-records-management"] = [typeof(GraphRetentionLabels)],
        ["microsoft-taxonomy"] = [typeof(GraphTaxonomy)],
        ["microsoft-todo"] = [typeof(GraphToDo)],
        ["microsoft-workbooks"] = [typeof(GraphWorkbooks)],
        ["microsoft-onenote"] = [typeof(GraphOneNote), typeof(GraphOneNoteCrud)],
        ["microsoft-onedrive"] = [typeof(GraphOneDrive)],
        ["microsoft-users"] = [typeof(GraphUsers)],
        ["microsoft-user-management"] = [typeof(GraphUserManagement)],
        ["microsoft-user-photo"] = [typeof(GraphUserPhotos)],
        ["microsoft-teams"] = [typeof(GraphTeams)],
        ["microsoft-lists"] = [typeof(GraphLists)],
        ["microsoft-list-items"] = [typeof(GraphListItems)],
        ["microsoft-sites"] = [typeof(GraphSites)],
        ["microsoft-sharepoint-pages"] = [typeof(GraphSharePointPages)],
        ["microsoft-contacts"] = [typeof(GraphContacts)],
        ["microsoft-bookings"] = [typeof(GraphBookings)],
        ["onedrive-canvas"] = [typeof(OneDriveCanvas)],
        ["onedrive-html-canvas"] = [typeof(OneDriveHtmlCanvas)],
        ["onedrive-skills"] = [typeof(OneDriveOpenSkills)],
        ["onedrive-skills-editor"] = [typeof(OneDriveSkillsEditor)],
        ["onedrive-memory"] = [typeof(OneDriveMemory)],
        ["github-closedxml"] = [typeof(ClosedXmlTools)],
        ["sharepoint"] = [typeof(SharePointSearch)],
    }.ToDictionary(entry => entry.Key, entry => entry.Value.SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
        .Where(method => method.IsDefined(typeof(McpServerToolAttribute))).ToArray(), StringComparer.Ordinal);

    public static McpServerPrimitiveCollection<McpServerTool>? Create(string id, IList<Icon>? icons)
    {
        if (!Methods.TryGetValue(id, out var methods)) return OpenXmlTools.Create(id, icons);
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in methods)
        {
            var tool = McpServerTool.Create(method);
            if (tool.ProtocolTool.Icons is not { Count: > 0 }) tool.ProtocolTool.Icons = icons;
            collection.Add(tool);
        }
        return collection;
    }

    public static async ValueTask<ReadResourceResult> ReadWorkspaceResourceAsync(string id, RequestContext<ReadResourceRequestParams> request, CancellationToken ct)
    {
        var input = request.Params?.Uri ?? "";
        // Canvas tool results link to workspace files. Restrict delegated reads on these routes to workspace links.
        var canvasLink = (id is "onedrive-canvas" or "onedrive-html-canvas") &&
            PublicWebResources.TryHttps(input, out var uri) && PublicWebResources.IsWorkspaceHost(uri.IdnHost);
        if (id is not ("microsoft-onedrive" or "sharepoint") && !canvasLink)
            throw new McpProtocolException("Resource not found in this MCP catalog.", McpErrorCode.ResourceNotFound);
        try { return await request.Services!.GetRequiredService<GraphWorkspaceContent>().ReadAsync(input, id == "sharepoint", ct); }
        catch (Exception e) when (e is GraphToolException or DelegatedFileException or ArgumentException or System.Text.Json.JsonException or HttpRequestException)
        { throw new McpProtocolException("Microsoft Graph could not read this resource. Check the URL and the signed-in user's access.", McpErrorCode.InternalError); }
    }

    private sealed class GraphOriginHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } uri ||
                uri.IdnHost != Target || !AllowedPath(request.Method, uri.AbsolutePath))
                throw new InvalidOperationException("Invalid Microsoft Graph tool endpoint.");

            return base.SendAsync(request, cancellationToken);
        }

        private static bool AllowedPath(HttpMethod method, string path) => path == "/beta/search/query" && method == HttpMethod.Post ||
            path.StartsWith("/beta/me/", StringComparison.Ordinal) || path.StartsWith("/beta/drives/", StringComparison.Ordinal) ||
            path.StartsWith("/beta/sites/", StringComparison.Ordinal) || method == HttpMethod.Get &&
            (path.StartsWith("/beta/", StringComparison.Ordinal) || path.StartsWith("/v1.0/", StringComparison.Ordinal)) ||
            path == "/beta/security/auditLog/queries" && method == HttpMethod.Post ||
            AllowedDelegatedMailWrite(method, path) || AllowedDirectoryWrite(method, path) || AllowedTeamsWrite(method, path) ||
            AllowedPlannerWrite(method, path) || AllowedDeviceWrite(method, path) || AllowedProfileCardWrite(method, path) ||
            AllowedSearchConfigurationWrite(method, path) || AllowedTaxonomyWrite(method, path) || AllowedBookingsWrite(method, path) ||
            AllowedPurviewWrite(method, path) || AllowedAuthenticationWrite(method, path) || AllowedCopilotPost(method, path);

        private static bool AllowedAuthenticationWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "users", { Length: > 0 }, "authentication", "emailMethods" or "phoneMethods" or "temporaryAccessPassMethods"]) => true,
            ("PATCH", ["", "beta", "users", { Length: > 0 }, "authentication", "phoneMethods", { Length: > 0 }]) => true,
            ("POST", ["", "beta", "users", { Length: > 0 }, "authentication", "phoneMethods", { Length: > 0 }, "enableSmsSignIn" or "disableSmsSignIn"]) => true,
            ("POST", ["", "beta", "users", { Length: > 0 }, "authentication", "passwordMethods", { Length: > 0 }, "resetPassword"]) => true,
            ("DELETE", ["", "beta", "users", { Length: > 0 }, "authentication", "emailMethods" or "phoneMethods" or "fido2Methods" or
                "softwareOathMethods" or "temporaryAccessPassMethods" or "windowsHelloForBusinessMethods" or "platformCredentialMethods" or
                "microsoftAuthenticatorMethods", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedCopilotPost(HttpMethod method, string path) => method == HttpMethod.Post &&
            (path is "/beta/copilot/conversations" or "/beta/copilot/retrieval" or "/beta/copilot/search" ||
                path.Split('/') is ["", "beta", "copilot", "conversations", { Length: > 0 }, "chatOverStream"]);

        private static bool AllowedPurviewWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "v1.0", "security", "cases", "ediscoveryCases"] or ["", "v1.0", "security", "labels", "retentionLabels"]) => true,
            ("PATCH" or "DELETE", ["", "v1.0", "security", "cases", "ediscoveryCases", { Length: > 0 }] or
                ["", "v1.0", "security", "labels", "retentionLabels", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedBookingsWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "solutions", "bookingBusinesses", { Length: > 0 }, "appointments" or "services" or "customers"]) => true,
            ("PATCH" or "DELETE", ["", "beta", "solutions", "bookingBusinesses", { Length: > 0 }, "appointments" or "services" or "customers", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedSearchConfigurationWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "search", "bookmarks" or "acronyms" or "qnas"]) => true,
            ("PATCH" or "DELETE", ["", "beta", "search", "bookmarks" or "acronyms" or "qnas", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedTaxonomyWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "termStore", "groups", { Length: > 0 }, "sets"]) => true,
            ("POST", ["", "beta", "termStore", "sets", { Length: > 0 }, "terms"]) => true,
            ("PATCH" or "DELETE", ["", "beta", "termStore", "sets", { Length: > 0 }]) => true,
            ("PATCH" or "DELETE", ["", "beta", "termStore", "sets", { Length: > 0 }, "terms", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedProfileCardWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "admin", "people", "profileCardProperties"]) => true,
            ("PATCH" or "DELETE", ["", "beta", "admin", "people", "profileCardProperties", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedDeviceWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "deviceManagement", "managedDevices", { Length: > 0 }, "retire"]) => true,
            ("DELETE", ["", "beta", "deviceManagement", "managedDevices", { Length: > 0 }]) => true,
            ("DELETE", ["", "beta", "devices", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedPlannerWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "planner", "plans" or "buckets" or "tasks"]) => true,
            ("PATCH" or "DELETE", ["", "beta", "planner", "buckets" or "tasks", { Length: > 0 }]) => true,
            ("PATCH", ["", "beta", "planner", "tasks", { Length: > 0 }, "details"]) => true,
            _ => false,
        };

        private static bool AllowedDelegatedMailWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "users", { Length: > 0 }, "messages" or "sendMail"]) => true,
            ("POST", ["", "beta", "users", { Length: > 0 }, "messages", { Length: > 0 },
                "move" or "reply" or "replyAll" or "createReply" or "createReplyAll" or "createForward" or "send" or "attachments"]) => true,
            ("PATCH" or "DELETE", ["", "beta", "users", { Length: > 0 }, "messages", { Length: > 0 }]) => true,
            ("DELETE", ["", "beta", "users", { Length: > 0 }, "messages", { Length: > 0 }, "attachments", { Length: > 0 }]) => true,
            _ => false,
        };

        private static bool AllowedTeamsWrite(HttpMethod method, string path) => (method.Method, path.Split('/')) switch
        {
            ("POST", ["", "beta", "teams"]) => true,
            ("POST", ["", "beta", "teams", { Length: > 0 }, "channels" or "members"]) => true,
            ("POST", ["", "beta", "teams", { Length: > 0 }, "channels", { Length: > 0 }, "messages"]) => true,
            ("POST", ["", "beta", "teams", { Length: > 0 }, "channels", { Length: > 0 }, "messages", { Length: > 0 }, "replies"]) => true,
            ("POST", ["", "beta", "groups", { Length: > 0 }, "events"]) => true,
            ("PATCH", ["", "beta", "teams", { Length: > 0 }]) => true,
            ("PATCH" or "DELETE", ["", "beta", "teams", { Length: > 0 }, "channels" or "members", { Length: > 0 }]) => true,
            ("DELETE", ["", "beta", "groups", { Length: > 0 }]) => true,
            ("PUT", ["", "beta", "teams", { Length: > 0 }, "photo", "$value" or "%24value"]) => true,
            _ => false,
        };

        private static bool AllowedDirectoryWrite(HttpMethod method, string path) => method.Method switch
        {
            "POST" => path == "/beta/users" || path.Split('/') is ["", "beta", "groups", { Length: > 0 }, "members", "$ref"]
                or ["", "beta", "users", { Length: > 0 }, "assignLicense"],
            "PATCH" or "DELETE" => path.Split('/') is ["", "beta", "users", { Length: > 0 }],
            _ => false,
        };
    }
}

internal sealed class GraphToolSession(IHttpClientFactory clients, IMcpOnBehalfOf obo) : IDisposable
{
    private HttpClient? client;
    private string? token;

    internal async Task<string> GetTokenAsync(CancellationToken ct)
    {
        try { return token ??= await obo.GetAccessTokenAsync(MicrosoftGraphTools.Target, ct); }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or HttpRequestException)
        { throw new GraphToolException("Microsoft Graph delegated access was not granted. Check the configured scopes and consent."); }
    }

    internal async Task<HttpClient> GetHttpAsync(CancellationToken ct)
    {
        if (client is not null) return client;
        var accessToken = await GetTokenAsync(ct);
        client = clients.CreateClient(MicrosoftGraphTools.HttpClientName);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    internal async Task<GraphServiceClient> GetGraphAsync(CancellationToken ct) =>
        new(await GetHttpAsync(ct), baseUrl: MicrosoftGraphTools.Origin + "/beta");

    public void Dispose() => client?.Dispose();
}

internal sealed class GraphToolException(string message) : Exception(message);

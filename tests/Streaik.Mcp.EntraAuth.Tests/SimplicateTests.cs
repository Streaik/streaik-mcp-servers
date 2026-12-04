using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Servers.Simplicate;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private static readonly Dictionary<string, string?> SimplicateConfig = new() { ["Simplicate:Organization"] = "example" };
    private static readonly Dictionary<string, string> SimplicateHeaders = new()
    {
        ["Authentication-Key"] = "caller-key",
        ["Authentication-Secret"] = "caller-secret",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimplicateDiscoveryAndAccessUseOnlyTheHostCredentialMode(bool headerAuth)
    {
        var vault = new SimplicateFixtureVault();
        using var upstream = new SimplicateUpstream(_ => Json("""{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}"""));
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, overrides: SimplicateConfig, forwardScheme: !headerAuth,
            configureServices: services => AddSimplicateFixture(services, vault, upstream, upstream));
        var origin = headerAuth ? "http://localhost" : Base;
        using var discoveryRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(origin + "/v0.1/servers").PathAndQuery);
        if (!headerAuth)
        {
            discoveryRequest.Headers.Host = new Uri(Base).Authority;
            discoveryRequest.Headers.Add("X-Forwarded-Proto", "https");
        }
        using var discovery = await host.Client.SendAsync(discoveryRequest);
        var catalog = await discovery.Content.ReadFromJsonAsync<JsonElement>();
        var remotes = catalog.GetProperty("servers").EnumerateArray().Select(item => item.GetProperty("server").GetProperty("remotes")[0])
            .ToDictionary(remote => new Uri(remote.GetProperty("url").GetString()!).AbsolutePath);

        foreach (var path in new[] { "/simplicate", "/simplicate-projects", "/simplicate-workflows" })
        {
            var endpoint = origin + path;
            var advertised = remotes[new Uri(endpoint).AbsolutePath];
            Assert.Equal(headerAuth ? ["Authentication-Key", "Authentication-Secret"] : new[] { "Authorization" },
                advertised.GetProperty("headers").EnumerateArray().Select(header => header.GetProperty("name").GetString()));
            using var anonymous = await host.McpAsync(endpoint);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(headerAuth ? 0 : 1, anonymous.Headers.WwwAuthenticate.Count);

            if (!headerAuth)
            {
                using var direct = await host.McpAsync(endpoint, headers: SimplicateHeaders);
                Assert.Equal(HttpStatusCode.Unauthorized, direct.StatusCode);
                using var exchange = await host.TokenAsync("default", Exchange(host.Jwt(DefaultApp, Spa), endpoint));
                var token = await ReadWrapped(exchange);
                using var mixed = await host.McpAsync(endpoint, token, headers: SimplicateHeaders);
                Assert.Equal(HttpStatusCode.Forbidden, mixed.StatusCode);
                using var signedIn = await host.McpAsync(endpoint, token);
                signedIn.EnsureSuccessStatusCode();
            }
            else
            {
                using var missing = await host.McpAsync(endpoint, headers: new Dictionary<string, string> { ["Authentication-Key"] = "only-key" });
                Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
                using var valid = await host.McpAsync(endpoint, headers: SimplicateHeaders);
                valid.EnsureSuccessStatusCode();
            }
        }
        Assert.Equal(headerAuth ? 0 : 3, vault.Calls);
        if (!headerAuth) Assert.Equal(User, vault.LastOid);
        var sent = Assert.Single(upstream.Requests);
        Assert.Equal(new Uri("https://example.mcp.simplicate.com/mcp"), sent.Uri);
        Assert.Equal(headerAuth ? "Bearer caller-key:caller-secret" : "Bearer vault-key:vault-secret", sent.Authorization);
        Assert.Null(sent.ApiKey);
        Assert.Null(sent.ApiSecret);
    }

    [Fact]
    public async Task SimplicateRelayPreservesOfficialTransportAndBindsSessionToCredentials()
    {
        using var relay = new SimplicateUpstream(request =>
        {
            var original = Json("""{"jsonrpc":"2.0","id":1,"result":{"serverInfo":{"name":"Simplicate"}}}""");
            if (!request.Headers.Contains("Mcp-Session-Id")) original.Headers.Add("Mcp-Session-Id", "official-session");
            return original;
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), relay, relay));
        using var initialize = await host.McpAsync("http://localhost/simplicate", method: "initialize", headers: SimplicateHeaders);
        Assert.Contains("serverInfo", await initialize.Content.ReadAsStringAsync());
        var session = Assert.Single(initialize.Headers.GetValues("Mcp-Session-Id"));
        Assert.NotEqual("official-session", session);
        var headers = new Dictionary<string, string>(SimplicateHeaders) { ["Mcp-Session-Id"] = session };
        using var followup = await host.McpAsync("http://localhost/simplicate", headers: headers);
        followup.EnsureSuccessStatusCode();
        Assert.Equal("official-session", relay.Requests.Last().Session);

        headers["Authentication-Secret"] = "another-caller";
        using var denied = await host.McpAsync("http://localhost/simplicate", headers: headers);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(2, relay.Requests.Count);
    }

    [Fact]
    public async Task SimplicateResourcesAndLegacyToolsStayAtCanonicalPaths()
    {
        using var upstream = new SimplicateUpstream(_ => Json("""{"data":{"id":"project:p1"}}"""));
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        const string projects = "http://localhost/simplicate-projects";
        const string workflows = "http://localhost/simplicate-workflows";
        var tools = (await Rpc(projects, "tools/list")).GetProperty("tools");
        var read = Assert.Single(tools.EnumerateArray(), tool => tool.GetProperty("name").GetString() == "simplicate_projects_get_projects");
        Assert.Equal(new[] { "projectStatusLabel", "projectName", "projectManagerName", "limit", "offset" },
            read.GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(property => property.Name));
        Assert.Contains(tools.EnumerateArray(), tool => tool.GetProperty("name").GetString() == "simplicate_projects_create_project");
        Assert.Contains((await Rpc(workflows, "tools/list")).GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("name").GetString() == "simplicate_workflows_execute_workflow_action");
        Assert.Contains((await Rpc(workflows, "resources/list")).GetProperty("resources").EnumerateArray(),
            resource => resource.GetProperty("uri").GetString() == "https://example.simplicate.app/api/v2/workflows/defaultworkflow");
        Assert.Empty(upstream.Requests); // Listing tools/resources does not read Simplicate data.

        var uri = "https://example.simplicate.app/api/v2/projects/project/project:p1?select=id";
        var readResource = await ReadRpc(await host.McpAsync(projects, method: "resources/read", name: uri,
            parameters: new() { ["uri"] = uri }, headers: SimplicateHeaders));
        Assert.Contains("project:p1", readResource.GetRawText());
        var sent = Assert.Single(upstream.Requests);
        Assert.Equal(new Uri(uri), sent.Uri);
        Assert.Equal("caller-key", sent.ApiKey);
        Assert.Equal("caller-secret", sent.ApiSecret);
        Assert.Null(sent.Authorization);
        const string unrelated = "https://unrelated.simplicate.app/api/v2/projects/project";
        var rejection = await ReadRpc(await host.McpAsync(projects, method: "resources/read", name: unrelated,
            parameters: new() { ["uri"] = unrelated }, headers: SimplicateHeaders));
        Assert.True(rejection.TryGetProperty("error", out _));
        Assert.Single(upstream.Requests);

        async Task<JsonElement> Rpc(string endpoint, string method) => Result(await ReadRpc(await host.McpAsync(endpoint, method: method, headers: SimplicateHeaders)));
    }

    [Fact]
    public async Task SimplicateProjectFormsSkipLookupsWithoutCapabilityAndDoNotWriteOnDecline()
    {
        using var upstream = new SimplicateUpstream(request => request.Method == HttpMethod.Post
            ? Json("""{"data":{"id":"project:created"}}""")
            : request.RequestUri!.AbsolutePath.EndsWith("/hrm/employee", StringComparison.Ordinal)
                ? Json("""{"data":[{"id":"employee:manager","name":"Project Manager"}]}""")
                : request.RequestUri.AbsolutePath.EndsWith("/crm/person", StringComparison.Ordinal)
                    ? Json("""{"data":[{"id":"person:partial","name":"Partial result"}],"metadata":{"count":8000}}""")
                    : Json("""{"data":[]}"""));
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        const string tool = "simplicate_projects_create_project";
        var args = new { name = "New project", projectManagerId = "employee:manager" };
        var call = new Dictionary<string, object> { ["name"] = tool, ["arguments"] = args };
        var result = await Call();
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean());
        Assert.Equal(HttpMethod.Post, Assert.Single(upstream.Requests).Method);

        var form = new { elicitation = new { form = new { } } };
        var pending = await Call(form);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        var input = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject());
        var fields = input.Value.GetProperty("params").GetProperty("requestedSchema").GetProperty("properties");
        Assert.Contains("Project Manager", fields.GetProperty("project_manager_id").GetRawText());
        Assert.Equal("string", fields.GetProperty("person_id").GetProperty("type").GetString());
        Assert.Single(upstream.Requests, item => item.Uri.AbsolutePath.EndsWith("/crm/person", StringComparison.Ordinal));
        var count = upstream.Requests.Count;
        call["requestState"] = pending.GetProperty("requestState").GetString()!;
        call["inputResponses"] = new Dictionary<string, object> { [input.Name] = new { action = "decline" } };
        Assert.True((await Call(form)).GetProperty("isError").GetBoolean());
        Assert.Equal(count, upstream.Requests.Count);
        call["inputResponses"] = new Dictionary<string, object> { [input.Name] = new { action = "accept", content = new { name = "Reviewed", project_manager_id = "employee:manager" } } };
        await Call(form);
        Assert.Equal(count + 1, upstream.Requests.Count);
        Assert.Contains("Reviewed", upstream.Requests.Last().Body);

        async Task<JsonElement> Call(object? capabilities = null) => Result(await ReadRpc(await host.McpAsync(
            "http://localhost/simplicate-projects", method: "tools/call", name: tool, parameters: call, clientCapabilities: capabilities,
            headers: SimplicateHeaders)));
    }

    [Fact]
    public async Task SimplicateWorkflowFormUsesCurrentActionIdsAndSkipsEmployeeLookupOnResume()
    {
        using var upstream = new SimplicateUpstream(request => request.Method == HttpMethod.Put
            ? Json("""{"data":{"id":"workflow:w1"}}""")
            : request.RequestUri!.AbsolutePath.EndsWith("/hrm/team", StringComparison.Ordinal)
                ? Json("""{"data":[{"id":"team:test","employees":[{"name":"Next Employee","id":"employee:next"}]}]}""")
                : Json("""{"data":{"actions":[{"id":"defaultaction:forward","name":"Forward to reviewer","is_response_required":true}]}}"""));
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        const string tool = "simplicate_workflows_execute_workflow_action";
        var call = new Dictionary<string, object>
        {
            ["name"] = tool,
            ["arguments"] = new { workflowId = "workflow:w1", actionId = "defaultaction:forward", reaction = "Original" },
        };
        var pending = await Call();
        var input = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject());
        var fields = input.Value.GetProperty("params").GetProperty("requestedSchema").GetProperty("properties");
        Assert.Contains("Forward to reviewer", fields.GetProperty("id").GetRawText());
        Assert.Equal(2, upstream.Requests.Count);
        Assert.All(upstream.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));

        call["requestState"] = pending.GetProperty("requestState").GetString()!;
        call["inputResponses"] = new Dictionary<string, object> { [input.Name] = new { action = "cancel" } };
        Assert.True((await Call()).GetProperty("isError").GetBoolean());
        Assert.Equal(2, upstream.Requests.Count);

        call["inputResponses"] = new Dictionary<string, object>
        {
            [input.Name] = new { action = "accept", content = new { id = "defaultaction:forward", reaction = "Reviewed" } },
        };
        var completed = await Call();
        Assert.False(completed.TryGetProperty("isError", out var error) && error.GetBoolean());
        Assert.Equal(4, upstream.Requests.Count); // Resume rechecks the record, but does not fetch teams again.
        Assert.Equal(HttpMethod.Put, upstream.Requests.Last().Method);
        Assert.Contains("Reviewed", upstream.Requests.Last().Body);

        async Task<JsonElement> Call() => Result(await ReadRpc(await host.McpAsync("http://localhost/simplicate-workflows", method: "tools/call",
            name: tool, parameters: call, clientCapabilities: new { elicitation = new { form = new { } } }, headers: SimplicateHeaders)));
    }

    private static void AddSimplicateFixture(IServiceCollection services, SimplicateFixtureVault vault, SimplicateUpstream relay, SimplicateUpstream rest)
    {
        services.AddSingleton<ISimplicateUserCredentials>(new SimplicateVault(vault, Tenant));
        services.AddHttpClient("simplicate-mcp").ConfigurePrimaryHttpMessageHandler(() => relay);
        services.AddHttpClient("simplicate-rest").ConfigurePrimaryHttpMessageHandler(() => rest);
    }

    private sealed class SimplicateFixtureVault : SecretClient
    {
        internal int Calls { get; private set; }
        internal string? LastOid { get; private set; }
        public override Task<Response<KeyVaultSecret>> GetSecretAsync(string name, string? version = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastOid = name;
            var record = new KeyVaultSecret(name, "vault-secret");
            record.Properties.ContentType = "vault-key";
            return Task.FromResult(Response.FromValue(record, null!));
        }
    }

    private sealed class SimplicateUpstream(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<Outbound> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var value) ? value.Single() : null;
            Requests.Add(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), Header("Authentication-Key"),
                Header("Authentication-Secret"), Header("Mcp-Session-Id"), request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return respond(request);
        }
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    private sealed record Outbound(HttpMethod Method, Uri Uri, string? Authorization, string? ApiKey, string? ApiSecret, string? Session, string? Body);
}

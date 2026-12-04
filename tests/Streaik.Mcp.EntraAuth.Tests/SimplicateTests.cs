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
        [SimplicateOptions.OrganizationHeader] = "example",
        ["Authentication-Key"] = "caller-key",
        ["Authentication-Secret"] = "caller-secret",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimplicateDiscoveryAndAccessUseOnlyTheHostCredentialMode(bool headerAuth)
    {
        var vault = new SimplicateFixtureVault();
        using var upstream = new SimplicateUpstream(request => request.RequestUri!.Host == "example.simplicate.app"
            ? Json("""{"data":[]}""") : Json("""{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}"""));
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, overrides: headerAuth ? null : SimplicateConfig, forwardScheme: !headerAuth,
            configureServices: services => AddSimplicateFixture(services, vault, upstream, upstream));
        var origin = headerAuth ? "http://localhost" : Base;
        using var discoveryRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(origin + "/v0.1/servers").PathAndQuery);
        if (!headerAuth)
        {
            discoveryRequest.Headers.Host = new Uri(Base).Authority;
            discoveryRequest.Headers.Add("X-Forwarded-Proto", "https");
        }
        using var discovery = await host.Client.SendAsync(discoveryRequest);
        discovery.EnsureSuccessStatusCode();
        var catalog = await discovery.Content.ReadFromJsonAsync<JsonElement>();
        var remotes = catalog.GetProperty("servers").EnumerateArray().Select(item => item.GetProperty("server").GetProperty("remotes")[0])
            .ToDictionary(remote => new Uri(remote.GetProperty("url").GetString()!).AbsolutePath);

        foreach (var path in new[] { "/simplicate-crm", "/simplicate-hrm", "/simplicate-timeline", "/simplicate-documents", "/simplicate-projectsettings" })
            Assert.Contains(new Uri(origin + path).AbsolutePath, remotes.Keys);
        Assert.DoesNotContain(new Uri(origin + "/simplicate-project-settings").AbsolutePath, remotes.Keys);
        var syncPath = new Uri(origin + "/simplicate-contact-sync").AbsolutePath;
        if (headerAuth) Assert.DoesNotContain(syncPath, remotes.Keys);
        else Assert.Equal("Authorization", Assert.Single(remotes[syncPath].GetProperty("headers").EnumerateArray()).GetProperty("name").GetString());

        var reads = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/simplicate-hours"] = "simplicate_hours_get_hours",
            ["/simplicate-sales"] = "simplicate_sales_get_sales",
            ["/simplicate-invoices"] = "simplicate_invoices_get_invoices",
        };
        foreach (var path in new[] { "/simplicate", "/simplicate-projects", "/simplicate-workflows" }.Concat(reads.Keys))
        {
            var endpoint = origin + path;
            var advertised = remotes[new Uri(endpoint).AbsolutePath];
            var discoveryOrigin = headerAuth ? host.Client.BaseAddress!.GetLeftPart(UriPartial.Authority) : origin;
            Assert.Equal(discoveryOrigin + path, advertised.GetProperty("url").GetString());
            var headers = advertised.GetProperty("headers").EnumerateArray().ToArray();
            Assert.Equal(headerAuth ? ["Simplicate-Organization", "Authentication-Key", "Authentication-Secret"] : new[] { "Authorization" },
                headers.Select(header => header.GetProperty("name").GetString()));
            var variableNames = headerAuth ? new[] { "simplicate_organization", "simplicate_api_key", "simplicate_api_secret" } : ["access_token"];
            for (var i = 0; i < headers.Length; i++)
            {
                var spec = headers[i];
                var name = variableNames[i];
                Assert.True(spec.GetProperty("isRequired").GetBoolean());
                var secret = !headerAuth || i > 0;
                Assert.Equal(secret, spec.GetProperty("isSecret").GetBoolean());
                Assert.Equal($"{(headerAuth ? "" : "Bearer ")}{{{name}}}", spec.GetProperty("value").GetString());
                var variable = Assert.Single(spec.GetProperty("variables").EnumerateObject());
                Assert.Equal(name, variable.Name);
                Assert.True(variable.Value.GetProperty("isRequired").GetBoolean());
                Assert.Equal(secret, variable.Value.GetProperty("isSecret").GetBoolean());
                Assert.Equal("string", variable.Value.GetProperty("format").GetString());
                if (!secret) Assert.Equal("my-company", variable.Value.GetProperty("placeholder").GetString());
                Assert.False(variable.Value.TryGetProperty("value", out _));
            }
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
                using var organizationOverride = await host.McpAsync(endpoint, token,
                    headers: new Dictionary<string, string> { [SimplicateOptions.OrganizationHeader] = "other" });
                Assert.Equal(HttpStatusCode.Forbidden, organizationOverride.StatusCode);
                using var signedIn = await host.McpAsync(endpoint, token);
                signedIn.EnsureSuccessStatusCode();
                if (reads.TryGetValue(path, out var tool)) await CheckRead(endpoint, tool, token);
            }
            else
            {
                using var missing = await host.McpAsync(endpoint, headers: new Dictionary<string, string> { ["Authentication-Key"] = "only-key" });
                Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
                using var valid = await host.McpAsync(endpoint, headers: SimplicateHeaders);
                valid.EnsureSuccessStatusCode();
                if (reads.TryGetValue(path, out var tool)) await CheckRead(endpoint, tool, null);
            }
        }
        Assert.Equal(headerAuth ? 0 : 9, vault.Calls);
        if (!headerAuth) Assert.Equal(User, vault.LastOid);
        var sent = Assert.Single(upstream.Requests, request => request.Uri.Host == "example.mcp.simplicate.com");
        Assert.Equal(new Uri("https://example.mcp.simplicate.com/mcp"), sent.Uri);
        Assert.Equal(headerAuth ? "Bearer caller-key:caller-secret" : "Bearer vault-key:vault-secret", sent.Authorization);
        Assert.Null(sent.ApiKey);
        Assert.Null(sent.ApiSecret);
        var rest = upstream.Requests.Where(request => request.Uri.Host == "example.simplicate.app").ToArray();
        Assert.Equal(3, rest.Length);
        Assert.All(rest, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(headerAuth ? "caller-key" : "vault-key", request.ApiKey);
            Assert.Equal(headerAuth ? "caller-secret" : "vault-secret", request.ApiSecret);
            Assert.Null(request.Authorization);
        });

        async Task CheckRead(string endpoint, string tool, string? token)
        {
            var result = Result(await ReadRpc(await host.McpAsync(endpoint, token, method: "tools/call", name: tool,
                parameters: new() { ["name"] = tool, ["arguments"] = new { limit = 1 } }, headers: headerAuth ? SimplicateHeaders : null)));
            Assert.Empty(result.GetProperty("structuredContent").GetProperty("data").EnumerateArray());
        }
    }

    [Fact]
    public async Task SimplicateEntraDiscoveryDoesNotAdvertiseUnmountedRoutes()
    {
        await using var host = await Fixture.StartAsync(forwardScheme: true,
            overrides: new() { ["Simplicate:Organization"] = null });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v0.1/servers");
        request.Headers.Host = new Uri(Base).Authority;
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var discovery = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(discovery.GetProperty("servers").EnumerateArray(), item =>
            (item.GetProperty("server").GetProperty("name").GetString() ?? "").Split('/')[^1].StartsWith("Simplicate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SimplicateHeaderAuthRequiresOneSubdomainOnEveryRoute()
    {
        using var upstream = new SimplicateUpstream(_ => Json("""{"data":[]}"""));
        await using var host = await Fixture.StartAsync(headerAuth: true,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        foreach (var path in new[] { "/simplicate", "/simplicate-projects" })
        {
            foreach (var organization in new[] { null, "", "https://example.simplicate.app", "example.simplicate.app", "a,b", "-example", "example-", new string('a', 64) })
            {
                var headers = new Dictionary<string, string>(SimplicateHeaders);
                if (organization is null) headers.Remove(SimplicateOptions.OrganizationHeader);
                else headers[SimplicateOptions.OrganizationHeader] = organization;
                using var response = await host.McpAsync("http://localhost" + path, headers: headers);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains(SimplicateOptions.OrganizationHeader, await response.Content.ReadAsStringAsync());
            }
        }
        using var duplicate = new HttpRequestMessage(HttpMethod.Get, "/simplicate");
        duplicate.Headers.Add("Authentication-Key", "caller-key");
        duplicate.Headers.Add("Authentication-Secret", "caller-secret");
        duplicate.Headers.Add(SimplicateOptions.OrganizationHeader, new[] { "example", "example" });
        using var duplicateResponse = await host.Client.SendAsync(duplicate);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateResponse.StatusCode);
        Assert.Empty(upstream.Requests);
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

        headers[SimplicateOptions.OrganizationHeader] = "other";
        using var wrongOrganization = await host.McpAsync("http://localhost/simplicate", headers: headers);
        Assert.Equal(HttpStatusCode.NotFound, wrongOrganization.StatusCode);
        headers[SimplicateOptions.OrganizationHeader] = "example";
        headers["Authentication-Secret"] = "another-caller";
        using var denied = await host.McpAsync("http://localhost/simplicate", headers: headers);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(2, relay.Requests.Count);

        var other = new Dictionary<string, string>(SimplicateHeaders) { [SimplicateOptions.OrganizationHeader] = "Other-Co" };
        using var otherInitialize = await host.McpAsync("http://localhost/simplicate", method: "initialize", headers: other);
        otherInitialize.EnsureSuccessStatusCode();
        Assert.Equal(new Uri("https://other-co.mcp.simplicate.com/mcp"), relay.Requests.Last().Uri);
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

        var second = new Dictionary<string, string>(SimplicateHeaders) { [SimplicateOptions.OrganizationHeader] = "Another-Co" };
        var listed = (await Rpc(workflows, "resources/list", second)).GetProperty("resources");
        Assert.Contains(listed.EnumerateArray(), resource => resource.GetProperty("uri").GetString() == "https://another-co.simplicate.app/api/v2/workflows/defaultworkflow");
        var acrossOrganizations = await ReadRpc(await host.McpAsync(projects, method: "resources/read", name: uri,
            parameters: new() { ["uri"] = uri }, headers: second));
        Assert.True(acrossOrganizations.TryGetProperty("error", out _));
        Assert.Single(upstream.Requests);
        var sameOrganization = uri.Replace("example", "another-co", StringComparison.Ordinal);
        var secondRead = await ReadRpc(await host.McpAsync(projects, method: "resources/read", name: sameOrganization,
            parameters: new() { ["uri"] = sameOrganization }, headers: second));
        Assert.Contains("project:p1", secondRead.GetRawText());
        Assert.Equal(new Uri(sameOrganization), upstream.Requests.Last().Uri);

        async Task<JsonElement> Rpc(string endpoint, string method, Dictionary<string, string>? headers = null) =>
            Result(await ReadRpc(await host.McpAsync(endpoint, method: method, headers: headers ?? SimplicateHeaders)));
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
        var other = new Dictionary<string, string>(SimplicateHeaders) { [SimplicateOptions.OrganizationHeader] = "other" };
        Assert.True((await Call(form, other)).GetProperty("isError").GetBoolean());
        Assert.Equal(count, upstream.Requests.Count);
        await Call(form);
        Assert.Equal(count + 1, upstream.Requests.Count);
        Assert.Contains("Reviewed", upstream.Requests.Last().Body);

        async Task<JsonElement> Call(object? capabilities = null, Dictionary<string, string>? headers = null) => Result(await ReadRpc(await host.McpAsync(
            "http://localhost/simplicate-projects", method: "tools/call", name: tool, parameters: call, clientCapabilities: capabilities,
            headers: headers ?? SimplicateHeaders)));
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

    [Fact]
    public async Task SimplicateNewModulesExposeOnlyTheirLegacyToolsAndNonWidgetCapabilities()
    {
        using var upstream = new SimplicateUpstream(_ => Json("""{"data":[]}"""));
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));

        await Check("hours", true, "get_hours", "create_hour_registration", "update_hour_registration", "delete_hour_registration",
            "submit_hours", "submit_employee_hours", "create_absence", "update_absence", "create_leave", "update_leave",
            "create_hour_type", "update_hour_type", "create_timesheet_row", "delete_timesheet_row");
        await Check("sales", true, "get_sales", "get_sales_quotes", "create_sales", "update_sales", "create_service", "update_service", "delete_service");
        await Check("invoices", false, "get_invoices", "get_payments");
        Assert.Empty(upstream.Requests);

        async Task Check(string module, bool currentUser, params string[] suffixes)
        {
            var endpoint = $"http://localhost/simplicate-{module}";
            var tools = (await Rpc("tools/list")).GetProperty("tools").EnumerateArray().ToArray();
            var expected = suffixes.Select(suffix => $"simplicate_{module}_{suffix}")
                .Concat(currentUser ? ["simplicate_get_current_user"] : []);
            Assert.Equal(expected.Order(StringComparer.Ordinal), tools.Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
            Assert.All(tools, tool => Assert.DoesNotContain("ui://", tool.GetRawText()));
            var resources = (await Rpc("resources/list")).GetProperty("resources");
            var templates = (await Rpc("resources/templates/list")).GetProperty("resourceTemplates");
            Assert.NotEmpty(templates.EnumerateArray());
            Assert.All(resources.EnumerateArray().Concat(templates.EnumerateArray()), item =>
                Assert.StartsWith("https://example.simplicate.app/api/v2/", item.GetProperty(item.TryGetProperty("uri", out _) ? "uri" : "uriTemplate").GetString()));
            Assert.NotEmpty((await Rpc("prompts/list")).GetProperty("prompts").EnumerateArray());
            async Task<JsonElement> Rpc(string method) => Result(await ReadRpc(await host.McpAsync(endpoint, method: method, headers: SimplicateHeaders)));
        }
    }

    [Fact]
    public async Task SimplicateInvoicesPreservePaginationFiltersAndPaymentResults()
    {
        using var upstream = new SimplicateUpstream(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/payment", StringComparison.Ordinal))
                return Json("""{"data":[{"invoice_id":"invoice:123","date":"2026-12-04","amount":18.50}]}""");
            var size = uri.Query.Contains("limit=100", StringComparison.Ordinal) ? 100 : 1;
            return Json(JsonSerializer.Serialize(new { data = Enumerable.Repeat(new { id = "invoice:123" }, size), metadata = new { count = 200 } }));
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        var invoices = await SimplicatePortCall(host, "invoices", "get_invoices", new { limit = 101, offset = 6, organizationName = "A & B" });
        var content = invoices.GetProperty("structuredContent");
        Assert.Equal(101, content.GetProperty("data").GetArrayLength());
        Assert.Equal(200, content.GetProperty("metadata").GetProperty("count").GetInt32());
        Assert.Equal(2, upstream.Requests.Count);
        Assert.Contains("offset=6", upstream.Requests[0].Uri.Query);
        Assert.Contains("offset=106", upstream.Requests[1].Uri.Query);
        Assert.All(upstream.Requests, request => Assert.Contains("A%20%26%20B", request.Uri.Query));
        var payments = await SimplicatePortCall(host, "invoices", "get_payments", new { paymentDate = "2026-12-04" });
        var payment = Assert.Single(payments.GetProperty("structuredContent").GetProperty("data").EnumerateArray());
        Assert.Equal(18.50m, payment.GetProperty("amount").GetDecimal());
        Assert.Equal("invoice:123", payment.GetProperty("invoice_id").GetString());
        Assert.EndsWith("/invoices/payment", upstream.Requests.Last().Uri.AbsolutePath);
        Assert.Contains("q[date]=2026-12-04", Uri.UnescapeDataString(upstream.Requests.Last().Uri.Query));
    }

    [Fact]
    public async Task SimplicateHoursSupportsBothSubmissionPathsAndSparseUpdates()
    {
        using var upstream = new SimplicateUpstream(request => request.Method != HttpMethod.Get ? Json("{}") : Uri.UnescapeDataString(request.RequestUri!.AbsolutePath) switch
        {
            "/api/v2/hrm/employee" => Json("""{"data":[{"id":"employee:one","name":"First Employee"}]}"""),
            "/api/v2/hours/hours/hours:one" => Json("""{"data":{"hours":3,"billable":true,"note":"Preserve this"}}"""),
            _ => Json("""{"data":[]}"""),
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        var args = new { employeeId = "employee:one", startDate = "2026-12-01", endDate = "2026-12-04" };
        AssertToolSucceeded(await SimplicatePortCall(host, "hours", "submit_hours", args));
        AssertToolSucceeded(await SimplicatePortCall(host, "hours", "submit_employee_hours", args));
        Assert.Equal(new[] { "/api/v2/hours/submit", "/api/v2/hours/submission" }, upstream.Requests.Select(request => request.Uri.AbsolutePath));
        Assert.All(upstream.Requests, request => Assert.Equal(HttpMethod.Post, request.Method));

        var pending = await SimplicatePortCall(host, "hours", "submit_hours", args, form: true);
        Assert.Contains("First Employee", ReviewFields(pending).GetProperty("employee_id").GetRawText());
        var before = upstream.Requests.Count;
        var reviewed = new { employee_id = "employee:one", start_date = "2026-12-01", end_date = "2026-12-05" };
        AssertToolSucceeded(await SimplicatePortCall(host, "hours", "submit_hours", args, form: true, pending, reviewed));
        Assert.Equal(before + 1, upstream.Requests.Count);
        Assert.Contains("2026-12-05", upstream.Requests.Last().Body);

        AssertToolSucceeded(await SimplicatePortCall(host, "hours", "update_hour_registration", new { hourRegistrationId = "hours:one", hours = 0, billable = false }));
        var write = upstream.Requests.Last();
        Assert.Equal(HttpMethod.Put, write.Method);
        using var body = JsonDocument.Parse(write.Body!);
        Assert.Equal(0, body.RootElement.GetProperty("hours").GetInt32());
        Assert.False(body.RootElement.GetProperty("billable").GetBoolean());
        Assert.Equal(2, body.RootElement.EnumerateObject().Count());

        var deleteArgs = new { hourRegistrationId = "hours:one" };
        pending = await SimplicatePortCall(host, "hours", "delete_hour_registration", deleteArgs, form: true);
        Assert.True((await SimplicatePortCall(host, "hours", "delete_hour_registration", deleteArgs, form: true, pending,
            new { name = "hours:other" })).GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(upstream.Requests, request => request.Method == HttpMethod.Delete);
        AssertToolSucceeded(await SimplicatePortCall(host, "hours", "delete_hour_registration", deleteArgs, form: true, pending,
            new { name = "hours:one" }));
        Assert.Equal(HttpMethod.Delete, upstream.Requests.Last().Method);
    }

    [Fact]
    public async Task SimplicateSalesFormsPreserveTeamAndCustomFieldsAndValidateBeforeWriting()
    {
        using var upstream = new SimplicateUpstream(request => request.Method != HttpMethod.Get ? Json("{}") : Uri.UnescapeDataString(request.RequestUri!.AbsolutePath) switch
        {
            "/api/v2/crm/organization" => Json("""{"data":[{"id":"organization:one","name":"Acme"}]}"""),
            "/api/v2/crm/person" => Json("""{"data":[{"id":"person:partial","full_name":"Incomplete"}],"metadata":{"count":1350}}"""),
            "/api/v2/hrm/team" => Json("""{"data":[{"id":"team:one","name":"First team","employees":[{"name":"Responsible Employee","id":"employee:one"}]},{"id":"team:two","name":"Second team"}]}"""),
            "/api/v2/sales/salescustomfields" => Json("""{"data":[{"name":"external_ref","label":"Reference","value_type":"text","render_type":"text"}]}"""),
            "/api/v2/sales/sales/sales:one" => Json("""{"data":{"subject":"Existing","chance_to_score":20,"person":{"id":"person:existing"},"teams":[{"id":"team:one"}],"custom_fields":[{"name":"external_ref","value":"Before"},{"name":"other","value":"Untouched"}]}}"""),
            _ => Json("""{"data":[]}"""),
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        var args = new { salesId = "sales:one", chanceToScore = 0 };
        var pending = await SimplicatePortCall(host, "sales", "update_sales", args, form: true);
        var fields = ReviewFields(pending);
        Assert.Contains("Acme", fields.GetProperty("organization_id").GetRawText());
        Assert.DoesNotContain("Incomplete", fields.GetProperty("person_id").GetRawText());
        Assert.Equal("string", fields.GetProperty("person_id").GetProperty("type").GetString());
        Assert.False(fields.GetProperty("person_id").TryGetProperty("oneOf", out _));
        Assert.Equal("person:existing", fields.GetProperty("person_id").GetProperty("default").GetString());
        Assert.Contains("Responsible Employee", fields.GetProperty("responsible_employee_id").GetRawText());
        Assert.Contains("Second team", fields.GetProperty("team_ids").GetRawText());
        Assert.Contains("Before", fields.GetProperty("custom_field:external_ref").GetRawText());
        var count = upstream.Requests.Count;
        Assert.True((await SimplicatePortCall(host, "sales", "update_sales", args, form: true, pending, action: "decline"))
            .GetProperty("isError").GetBoolean());
        Assert.Equal(count, upstream.Requests.Count);

        var invalid = new Dictionary<string, object> { ["custom_field:external_ref"] = 42 };
        Assert.True((await SimplicatePortCall(host, "sales", "update_sales", args, form: true, pending, invalid)).GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(upstream.Requests, request => request.Method != HttpMethod.Get);

        var reviewed = new Dictionary<string, object> { ["subject"] = "Existing", ["team_ids"] = new[] { "team:two" }, ["custom_field:external_ref"] = "After" };
        AssertToolSucceeded(await SimplicatePortCall(host, "sales", "update_sales", args, form: true, pending, reviewed));
        Assert.Single(upstream.Requests, request => request.Uri.AbsolutePath == "/api/v2/hrm/team");
        var write = upstream.Requests.Last();
        Assert.Equal(HttpMethod.Put, write.Method);
        using var body = JsonDocument.Parse(write.Body!);
        Assert.False(body.RootElement.TryGetProperty("subject", out _));
        Assert.Equal(0, body.RootElement.GetProperty("chance_to_score").GetInt32());
        Assert.Contains(body.RootElement.GetProperty("teams").EnumerateArray(), team =>
            team.GetProperty("id").GetString() == "team:one" && !team.GetProperty("value").GetBoolean());
        Assert.Contains("After", write.Body);
        Assert.Contains("Untouched", write.Body);
    }

    private static JsonElement ReviewFields(JsonElement pending)
    {
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        return Assert.Single(pending.GetProperty("inputRequests").EnumerateObject()).Value
            .GetProperty("params").GetProperty("requestedSchema").GetProperty("properties");
    }

    private static async Task<JsonElement> SimplicatePortCall(Fixture host, string module, string suffix, object args,
        bool form = false, JsonElement? pending = null, object? reviewed = null, string action = "accept")
    {
        var tool = $"simplicate_{module}_{suffix}";
        var call = new Dictionary<string, object> { ["name"] = tool, ["arguments"] = args };
        if (pending is { } result)
        {
            var input = Assert.Single(result.GetProperty("inputRequests").EnumerateObject());
            call["requestState"] = result.GetProperty("requestState").GetString()!;
            call["inputResponses"] = new Dictionary<string, object> { [input.Name] = new { action, content = reviewed } };
        }
        return Result(await ReadRpc(await host.McpAsync($"http://localhost/simplicate-{module}", method: "tools/call", name: tool,
            parameters: call, clientCapabilities: form ? new { elicitation = new { form = new { } } } : null, headers: SimplicateHeaders)));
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

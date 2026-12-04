using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string SyncPath = "/simplicate-contact-sync";
    private const string SyncTool = "simplicate_crm_sync_contacts_to_outlook";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SimplicateRemainingModulesSupportBothCredentialModes(bool headerAuth)
    {
        var vault = new SimplicateFixtureVault();
        using var rest = new SimplicateUpstream(request => request.RequestUri!.AbsolutePath.EndsWith("/storage/loadfile", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 128, 255]) { Headers = { ContentType = new("application/pdf") } } }
            : Json("""{"data":[]}"""));
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, overrides: headerAuth ? null : SimplicateConfig,
            configureServices: services => AddSimplicateFixture(services, vault, rest, rest));
        var paths = new (string Path, string Resource, string? Tool)[]
        {
            ("/simplicate-crm", "/crm/interests", "simplicate_crm_get_persons"),
            ("/simplicate-hrm", "/hrm/leavetype?limit=2&offset=0", "simplicate_hrm_get_employees"),
            ("/simplicate-timeline", "/timeline/messagetype", null),
            ("/simplicate-documents", "/storage/loadfile?filename=example.pdf", null),
            ("/simplicate-projectsettings", "/projects/projectstatus", null),
            ("/simplicate-project-settings", "/projects/projectstatus", null),
        };
        foreach (var (path, resource, tool) in paths)
        {
            var endpoint = (headerAuth ? "http://localhost" : Base) + path;
            var token = headerAuth ? null : await SimplicateToken(host, path);
            var headers = headerAuth ? SimplicateHeaders : null;
            if (tool is not null)
            {
                var tools = Result(await ReadRpc(await host.McpAsync(endpoint, token, headers: headers))).GetProperty("tools");
                Assert.Contains(tool, tools.EnumerateArray().Select(item => item.GetProperty("name").GetString()));
                Assert.DoesNotContain(SyncTool, tools.GetRawText());
                Assert.DoesNotContain("ui://", tools.GetRawText());
            }
            var uri = "https://example.simplicate.app/api/v2" + resource;
            var read = Result(await ReadRpc(await host.McpAsync(endpoint, token, method: "resources/read", name: uri,
                parameters: new() { ["uri"] = uri }, headers: headers)));
            var content = Assert.Single(read.GetProperty("contents").EnumerateArray());
            if (path == "/simplicate-documents")
            {
                Assert.Equal("application/pdf", content.GetProperty("mimeType").GetString());
                Assert.Equal("AID/", content.GetProperty("blob").GetString());
            }
            else Assert.Contains("data", content.GetProperty("text").GetString());
        }
        Assert.Equal(paths.Length, rest.Requests.Count);
        Assert.All(rest.Requests, request =>
        {
            Assert.Equal(headerAuth ? "caller-key" : "vault-key", request.ApiKey);
            Assert.Equal(headerAuth ? "caller-secret" : "vault-secret", request.ApiSecret);
            Assert.Null(request.Authorization);
        });

        using var sync = await host.McpAsync((headerAuth ? "http://localhost" : Base) + SyncPath, headers: headerAuth ? SimplicateHeaders : null);
        Assert.Equal(headerAuth ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized, sync.StatusCode);
        if (!headerAuth)
        {
            using var crmToken = await host.McpAsync(Base + SyncPath, await SimplicateToken(host, "/simplicate-crm"));
            Assert.Equal(HttpStatusCode.Unauthorized, crmToken.StatusCode);
            using var canonicalToken = await host.McpAsync(Base + "/simplicate-project-settings", await SimplicateToken(host, "/simplicate-projectsettings"));
            Assert.Equal(HttpStatusCode.Unauthorized, canonicalToken.StatusCode);
            var tools = Result(await ReadRpc(await host.McpAsync(Base + SyncPath, await SimplicateToken(host, SyncPath)))).GetProperty("tools");
            Assert.Equal(SyncTool, Assert.Single(tools.EnumerateArray()).GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task SimplicateCrmAndHrmKeepLookupReviewAndSparseMutation()
    {
        using var upstream = new SimplicateUpstream(request => Uri.UnescapeDataString(request.RequestUri!.AbsolutePath) switch
        {
            "/api/v2/hrm/employee" => Json("""{"data":[{"id":"employee:one","name":"Jane Manager"}]}"""),
            "/api/v2/hrm/absencetype" => Json("""{"data":[{"id":"absencetype:one","label":"Sick leave"}]}"""),
            "/api/v2/crm/person/person:one" when request.Method == HttpMethod.Get =>
                Json("""{"data":{"id":"person:one","initials":"A","first_name":"Alice","family_name":"Tester","note":"old","is_active":true}}"""),
            _ => Json(request.Method == HttpMethod.Get ? """{"data":[]}""" : "{}"),
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, configureServices: services => AddSimplicateFixture(services, new(), upstream, upstream));
        var crmArgs = new { personId = "person:one", initials = "A", firstName = "Alice", familyName = "Tester", note = "new" };
        var crmForm = await SimplicatePortCall(host, "crm", "update_person", crmArgs, form: true);
        Assert.True(crmForm.GetProperty("resultType").GetString() == "input_required", crmForm.GetRawText());
        Assert.Contains("Jane Manager", ReviewFields(crmForm).GetProperty("relation_manager.id").GetRawText());
        Assert.DoesNotContain(upstream.Requests, request => request.Method != HttpMethod.Get);
        AssertToolSucceeded(await SimplicatePortCall(host, "crm", "update_person", crmArgs, form: true, crmForm, new { note = "reviewed" }));
        Assert.Equal("{\"note\":\"reviewed\"}", upstream.Requests.Last().Body);

        var hrmArgs = new { employeeId = "employee:one", absenceTypeId = "absencetype:one", startDate = "2026-12-01", endDate = "2026-12-02", year = 2026 };
        var hrmForm = await SimplicatePortCall(host, "hrm", "create_absence", hrmArgs, form: true);
        Assert.Contains("Sick leave", ReviewFields(hrmForm).GetProperty("absence_type_id").GetRawText());
        var writes = upstream.Requests.Count(request => request.Method != HttpMethod.Get);
        await SimplicatePortCall(host, "hrm", "create_absence", hrmArgs, form: true, hrmForm, action: "decline");
        Assert.Equal(writes, upstream.Requests.Count(request => request.Method != HttpMethod.Get));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SimplicateOutlookWritesOnlyInOwnFolderAndPrunesOnlyAfterReviewAndSuccessfulWrites(bool prune, bool failWrite)
    {
        using var rest = new SimplicateUpstream(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v2/hrm/employee" => Json("""{"data":[{"id":"employee:one","work_email":"me@example.com"}],"metadata":{"count":1}}"""),
            "/api/v2/crm/person" => Json("""{"data":[{"id":"person:one","first_name":"Alice","linked_as_contact_to_organization":[{"id":"contactperson:one","work_email":"alice@example.com"}]}],"metadata":{"count":1}}"""),
            _ => new(HttpStatusCode.NotFound),
        });
        using var graph = new SimplicateUpstream(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/v1.0/me") => Json("""{"mail":"me@example.com"}"""),
            ("GET", "/v1.0/me/contactFolders") => Json("""{"value":[{"id":"folder","displayName":"Simplicate"}]}"""),
            ("GET", "/v1.0/me/contactFolders/folder/contacts") => Json("""{"value":[{"id":"stale","personalNotes":"SimplicateContactpersonId:contactperson:old"},{"id":"manual","personalNotes":"Manually created"}]}"""),
            ("POST", "/v1.0/me/contactFolders/folder/contacts") => new(failWrite ? HttpStatusCode.BadRequest : HttpStatusCode.Created),
            ("DELETE", "/v1.0/me/contactFolders/folder/contacts/stale") => new(HttpStatusCode.NoContent),
            _ => new(HttpStatusCode.NotFound),
        });
        var vault = new SimplicateFixtureVault();
        await using var host = await Fixture.StartAsync(overrides: SimplicateConfig, configureServices: services =>
        {
            AddSimplicateFixture(services, vault, rest, rest);
            services.AddHttpClient("simplicate-outlook-graph").ConfigurePrimaryHttpMessageHandler(() => graph);
        });
        var token = await SimplicateToken(host, SyncPath);
        var call = new Dictionary<string, object> { ["name"] = SyncTool, ["arguments"] = new { teamNamesCsv = "Sales & Support", pruneStale = prune } };
        var result = await CallSync();
        if (prune)
        {
            Assert.Equal("input_required", result.GetProperty("resultType").GetString());
            Assert.All(graph.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
            var input = Assert.Single(result.GetProperty("inputRequests").EnumerateObject());
            var phrase = Regex.Match(input.Value.GetProperty("params").GetProperty("message").GetString()!, "PRUNE 1 [0-9A-F]{12}").Value;
            Assert.NotEmpty(phrase);
            call["requestState"] = result.GetProperty("requestState").GetString()!;
            call["inputResponses"] = new Dictionary<string, object> { [input.Name] = new { action = "accept", content = new { confirmation = phrase } } };
            result = await CallSync();
        }
        Assert.True(result.TryGetProperty("structuredContent", out var content), result.GetRawText());
        var summary = content.GetProperty("summary");
        Assert.Equal(failWrite ? 0 : 1, summary.GetProperty("created").GetInt32());
        Assert.Equal(prune && !failWrite ? 1 : 0, summary.GetProperty("deleted").GetInt32());
        Assert.DoesNotContain(graph.Requests, request => request.Uri.AbsolutePath.EndsWith("/manual", StringComparison.Ordinal));
        Assert.Contains("SimplicateContactpersonId:contactperson:one", Assert.Single(graph.Requests, request => request.Method == HttpMethod.Post).Body);
        Assert.All(rest.Requests, request => { Assert.Equal("vault-key", request.ApiKey); Assert.Null(request.Authorization); });
        Assert.All(graph.Requests, request => { Assert.Equal("Bearer downstream-token", request.Authorization); Assert.Null(request.ApiKey); });
        Assert.Contains(rest.Requests, request => request.Uri.Query.Contains("Sales%20%26%20Support", StringComparison.Ordinal));
        Assert.Equal("https://graph.microsoft.com/User.Read https://graph.microsoft.com/Contacts.ReadWrite", host.Entra.LastForm["scope"].ToString());

        async Task<JsonElement> CallSync() => Result(await ReadRpc(await host.McpAsync(Base + SyncPath, token, method: "tools/call", name: SyncTool,
            parameters: call, clientCapabilities: new { elicitation = new { form = new { } } })));
    }

    private static async Task<string> SimplicateToken(Fixture host, string path)
    {
        using var exchange = await host.TokenAsync("default", Exchange(host.Jwt(DefaultApp, Spa), Base + path));
        return await ReadWrapped(exchange);
    }
}

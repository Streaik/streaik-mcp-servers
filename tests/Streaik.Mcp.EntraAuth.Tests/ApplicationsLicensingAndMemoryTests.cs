using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string ApplicationsEndpoint = Base + "/microsoft-applications";
    private const string LicensingEndpoint = Base + "/microsoft-licensing";
    private const string MyAuthEndpoint = Base + "/microsoft-my-authentication-methods";
    private const string MemoryEndpoint = Base + "/onedrive-memory";

    [Fact]
    public async Task NewRoutesExposeTheirCatalogAndToolParameters()
    {
        await using var host = await Fixture.StartAsync();
        foreach (var (endpoint, resources, templates, prompts) in new[]
        {
            (ApplicationsEndpoint, 1, 4, 0), (LicensingEndpoint, 5, 2, 4), (MyAuthEndpoint, 11, 11, 4),
        })
        {
            var token = await GraphToken(host, endpoint);
            foreach (var (method, key, count) in new[]
            {
                ("resources/list", "resources", resources), ("resources/templates/list", "resourceTemplates", templates),
                ("prompts/list", "prompts", prompts),
            }.Where(item => item.Item3 != 0))
            {
                var rpc = await ReadRpc(await host.McpAsync(endpoint, token, method));
                var result = rpc.GetProperty("result").GetProperty(key);
                Assert.Equal(count, result.GetArrayLength());
                Assert.DoesNotContain("ui://", result.GetRawText());
            }
        }

        await CheckTools(LicensingEndpoint, new()
        {
            ["graph_users_assign_license"] = ["userId", "skuId"],
            ["graph_users_revoke_license"] = ["userId", "skuId"],
            ["graph_users_get_user_skus_per_department"] = ["departmentName"],
            ["graph_users_render_user_skus_per_department_widget"] = ["departmentName"],
        });
        await CheckTools(MyAuthEndpoint, new()
        {
            ["graph_auth_me_add_email_method"] = ["emailAddress"],
            ["graph_auth_me_add_phone_method"] = ["phoneNumber", "phoneType"],
            ["graph_auth_me_update_phone_method"] = ["phoneMethodId", "phoneNumber", "phoneType"],
            ["graph_auth_me_add_tap_method"] = ["lifetimeInMinutes", "isUsableOnce", "startDateTime"],
            ["graph_auth_me_set_phone_sms_signin"] = ["phoneMethodId", "enableSmsSignIn"],
            ["graph_auth_me_reset_password_method"] = ["passwordMethodId", "newPassword"],
            ["graph_auth_me_delete_method"] = ["methodType", "methodId"],
        });
        await CheckTools(MemoryEndpoint, new()
        {
            ["onedrive_memory_view"] = ["path", "view_range"],
            ["onedrive_memory_create"] = ["path", "file_text"],
            ["onedrive_memory_str_replace"] = ["path", "old_str", "new_str"],
            ["onedrive_memory_insert"] = ["path", "insert_line", "insert_text"],
            ["onedrive_memory_delete"] = ["path"],
            ["onedrive_memory_rename"] = ["old_path", "new_path"],
        });

        async Task CheckTools(string endpoint, Dictionary<string, string[]> expected)
        {
            var rpc = await ReadRpc(await host.McpAsync(endpoint, await GraphToken(host, endpoint), "tools/list"));
            var tools = rpc.GetProperty("result").GetProperty("tools");
            Assert.Equal(expected.Count, tools.GetArrayLength());
            foreach (var tool in tools.EnumerateArray())
            {
                var name = tool.GetProperty("name").GetString()!;
                var schema = tool.GetProperty("inputSchema");
                Assert.Equal(expected[name], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
                var required = schema.TryGetProperty("required", out var props)
                    ? props.EnumerateArray().Select(p => p.GetString()).ToArray() : [];
                Assert.Equal(expected[name].Where(p => p is not ("view_range" or "departmentName")), required);
                Assert.DoesNotContain("ui://", tool.GetRawText());
            }
        }
    }

    [Fact]
    public async Task LicensingReviewsAssignmentAndUsesOriginalArgsWithoutForms()
    {
        const string skuId = "d7ee05a1-2acb-4305-80c5-30067ffbb502";
        using var graph = new ToolGraphStub(_ => GraphJson(new { id = "licensing-user" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, LicensingEndpoint);
        const string assign = "graph_users_assign_license";
        var args = Tool(assign, new { userId = "before", skuId });
        var pending = await CallReviewedAsync(host, LicensingEndpoint, token, assign, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new Dictionary<string, object> { ["UserId"] = "after", ["SkuId"] = skuId });
        AssertToolSucceeded(await CallReviewedAsync(host, LicensingEndpoint, token, assign, args));
        AssertToolSucceeded(await GraphCall(host, LicensingEndpoint, token, "graph_users_revoke_license", new { userId = "without-form", skuId }));

        var posts = graph.Calls.ToArray();
        Assert.Equal(new[] { "/beta/users/after/assignLicense", "/beta/users/without-form/assignLicense" }, posts.Select(call => call.Uri.AbsolutePath));
        Assert.All(posts, call => Assert.Equal("POST", call.Method));
        Assert.Equal(skuId, JsonSerializer.Deserialize<JsonElement>(posts[0].Body!).GetProperty("addLicenses")[0].GetProperty("skuId").GetString());
        Assert.Equal(skuId, JsonSerializer.Deserialize<JsonElement>(posts[1].Body!).GetProperty("removeLicenses")[0].GetString());
    }

    [Fact]
    public async Task MyAuthRegistrationUsesOnlyTheDelegatedIdentity()
    {
        const string id = "30ca0dad-6967-4298-a776-14079defdc89";
        const string reportPath = "/beta/reports/authenticationMethods/userRegistrationDetails";
        using var graph = new ToolGraphStub(call => call.Uri.AbsolutePath switch
        {
            "/beta/me" => GraphJson(new { id }),
            reportPath + "/" + id => GraphJson(new { id, isMfaRegistered = true }),
            _ => throw new InvalidOperationException("Unexpected registration report request."),
        });
        await using var host = await Fixture.StartAsync(graphReads: graph);
        var token = await GraphToken(host, MyAuthEndpoint);
        var listing = await ReadRpc(await host.McpAsync(MyAuthEndpoint, token, "resources/templates/list"));
        var uri = listing.GetProperty("result").GetProperty("resourceTemplates")[0].GetProperty("uriTemplate").GetString()!;
        var rpc = await ReadRpc(await host.McpAsync(MyAuthEndpoint, token, "resources/read", uri, new() { ["uri"] = uri }));
        var content = rpc.GetProperty("result").GetProperty("contents")[0];
        Assert.Equal(uri, content.GetProperty("uri").GetString());
        var record = JsonSerializer.Deserialize<JsonElement>(content.GetProperty("text").GetString()!).GetProperty("value")[0];
        Assert.Equal(id, record.GetProperty("userId").GetString());
        Assert.True(record.GetProperty("isMfaRegistered").GetBoolean());
        Assert.Equal(new[] { "/beta/me", reportPath + "/" + id }, graph.Calls.Select(call => call.Uri.AbsolutePath));
    }

    [Fact]
    public async Task MyAuthDeleteRequiresExactConfirmationOnlyWhenFormsAreSupported()
    {
        using var graph = new ToolGraphStub(_ => new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, MyAuthEndpoint);
        const string delete = "graph_auth_me_delete_method";
        var target = new { methodType = "emailMethods", methodId = "email-id" };
        var args = Tool(delete, target);
        var pending = await CallReviewedAsync(host, MyAuthEndpoint, token, delete, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "accept", new { confirmation = "EMAIL-ID" });
        Assert.True((await CallReviewedAsync(host, MyAuthEndpoint, token, delete, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new { confirmation = target.methodId });
        AssertToolSucceeded(await CallReviewedAsync(host, MyAuthEndpoint, token, delete, args));
        AssertToolSucceeded(await GraphCall(host, MyAuthEndpoint, token, delete, new { methodType = "phoneMethods", methodId = "without-form" }));
        Assert.Equal(new[] { "/beta/me/authentication/emailMethods/email-id", "/beta/me/authentication/phoneMethods/without-form" },
            graph.Calls.Select(call => call.Uri.AbsolutePath));
        Assert.All(graph.Calls, call => Assert.Equal("DELETE", call.Method));
    }

    [Fact]
    public async Task MemoryReviewsWritesAndScopeChecksDeletes()
    {
        const string path = "/memories/note.txt";
        using var graph = new ToolGraphStub(call => (call.Method, Uri.UnescapeDataString(call.Uri.AbsolutePath)) switch
        {
            ("GET", "/beta/me/drive") => GraphJson(new { id = "drive" }),
            ("GET", "/beta/drives/drive/root:/memories:") => GraphJson(new { id = "memories", folder = new { } }),
            ("GET", "/beta/drives/drive/root:/memories/note.txt:") => GraphJson(new { id = "note", file = new { }, eTag = "\"tag\"" }),
            ("GET", "/v1.0/drives/drive/items/note/content") => new(HttpStatusCode.OK) { Content = new StringContent("first\nsecond\nthird") },
            ("PUT", "/beta/drives/drive/items/note/content") => GraphJson(new { id = "note" }),
            ("DELETE", "/beta/drives/drive/items/note") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException("Unexpected OneDrive memory request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services => services.AddHttpClient("mcp-graph-files")
            .ConfigurePrimaryHttpMessageHandler(() => graph));
        var token = await GraphToken(host, MemoryEndpoint);
        var view = await GraphCall(host, MemoryEndpoint, token, "onedrive_memory_view", new { path, view_range = new[] { 2, 2 } });
        AssertToolSucceeded(view);
        Assert.Equal("second", view.GetProperty("content")[0].GetProperty("text").GetString());

        const string create = "onedrive_memory_create";
        var args = Tool(create, new { path, file_text = "before" });
        var pending = await CallReviewedAsync(host, MemoryEndpoint, token, create, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, MemoryEndpoint, token, create, args)).GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(graph.Calls, call => call.Method != "GET");
        ResumeReview(args, pending, "accept", new { text = "after" });
        AssertToolSucceeded(await CallReviewedAsync(host, MemoryEndpoint, token, create, args));
        var write = Assert.Single(graph.Calls, call => call.Method == "PUT");
        Assert.Equal("after", write.Body);
        Assert.Equal("\"tag\"", write.IfMatch);

        const string delete = "onedrive_memory_delete";
        args = Tool(delete, new { path });
        pending = await CallReviewedAsync(host, MemoryEndpoint, token, delete, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "accept", new { name = "/memories/other.txt" });
        Assert.True((await CallReviewedAsync(host, MemoryEndpoint, token, delete, args)).GetProperty("isError").GetBoolean());
        var invalid = await GraphCall(host, MemoryEndpoint, token, delete, new { path = "/memories/../other.txt" });
        Assert.True(invalid.GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(graph.Calls, call => call.Method == "DELETE");
        AssertToolSucceeded(await GraphCall(host, MemoryEndpoint, token, delete, new { path }));
        Assert.Single(graph.Calls, call => call.Method == "DELETE");
    }

    private static void AssertToolSucceeded(JsonElement result) =>
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
}

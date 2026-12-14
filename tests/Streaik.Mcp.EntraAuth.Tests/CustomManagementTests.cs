using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Mcp.Custom;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    [Fact]
    public async Task CustomManagementReplacementsAreProtectedToolsOnlyServersWithFlatSchemas()
    {
        await using var host = await StartCustomManagement(new(), forwardScheme: true);
        using var listing = new HttpRequestMessage(HttpMethod.Get, "/team/mcp/v0.1/servers");
        listing.Headers.Host = new Uri(Base).Authority;
        listing.Headers.Add("X-Forwarded-Proto", "https");
        using var listed = await host.Client.SendAsync(listing);
        listed.EnsureSuccessStatusCode();
        var registry = await listed.Content.ReadFromJsonAsync<JsonElement>();
        var remotes = registry.GetProperty("servers").EnumerateArray()
            .Select(item => item.GetProperty("server").GetProperty("remotes")[0].GetProperty("url").GetString()).ToArray();
        foreach (var (path, count) in new[] { ("/modelcontext-editor", 50), ("/modelcontext-security", 13) })
        {
            var endpoint = Base + path;
            Assert.Contains(endpoint, remotes);
            var metadata = await host.Client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/team/mcp" + path);
            Assert.Equal(endpoint, metadata.GetProperty("resource").GetString());
            using var anonymous = await host.McpAsync(endpoint, method: "tools/list");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            var token = await ManagementToken(host, endpoint);
            var discovery = Result(await ReadRpc(await host.McpAsync(endpoint, token, "server/discover")));
            Assert.Equal("tools", Assert.Single(discovery.GetProperty("capabilities").EnumerateObject()).Name);
            var tools = Result(await ReadRpc(await host.McpAsync(endpoint, token, "tools/list"))).GetProperty("tools");
            Assert.Equal(count, tools.GetArrayLength());
            foreach (var tool in tools.EnumerateArray())
            {
                var name = tool.GetProperty("name").GetString();
                Assert.DoesNotContain("draft", name);
                Assert.DoesNotContain("version", name);
                foreach (var property in tool.GetProperty("inputSchema").GetProperty("properties").EnumerateObject())
                {
                    Assert.DoesNotContain(property.Name, new[] { "etag", "request", "ct" });
                    var type = property.Value.GetProperty("type");
                    var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(value => value.GetString()).ToArray() : [type.GetString()];
                    Assert.All(types, value => Assert.Contains(value, new[] { "string", "boolean", "null", "number" }));
                }
            }
        }

        foreach (var path in new[] { "/custom-mcp-editor", "/custom-mcp-security-editor", "/custom/editor", "/custom/security" })
        {
            Assert.DoesNotContain(Base + path, remotes);
            using var obsolete = await host.McpAsync(Base + path);
            Assert.Equal(HttpStatusCode.NotFound, obsolete.StatusCode);
            using var obsoleteMetadata = await host.Client.GetAsync("/.well-known/oauth-protected-resource/team/mcp" + path);
            Assert.Equal(HttpStatusCode.NotFound, obsoleteMetadata.StatusCode);
        }
    }

    [Fact]
    public async Task LegacyManagementContractsOperateOnTheCurrentCustomStore()
    {
        await using var host = await StartCustomManagement(new());
        var editor = Base + CustomHosting.ContentEditor;
        var security = Base + CustomHosting.SecurityEditor;
        var edit = await ManagementToken(host, editor);
        var secure = await ManagementToken(host, security);
        const string serverName = "legacy-editor-test";
        const string promptName = "greet";
        const string uri = "https://files.example.test/report.json";
        const string uriTemplate = "https://files.example.test/{report}.json";
        var ownerUserId = Guid.NewGuid().ToString("D");
        var securityGroupId = Guid.NewGuid().ToString("D");
        var listed = Result(await ReadRpc(await host.McpAsync(security, secure, "tools/list"))).GetProperty("tools");
        var addOwner = Assert.Single(listed.EnumerateArray(), tool => tool.GetProperty("name").GetString() == "model_context_security_editor_add_owner");
        Assert.Equal("Adds an owner to a MCP-server", addOwner.GetProperty("description").GetString());
        Assert.EndsWith("/dark/mcp.png", addOwner.GetProperty("icons")[0].GetProperty("src").GetString());
        Assert.Equal(new[] { "serverName", "ownerUserId" }, addOwner.GetProperty("inputSchema").GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()));

        var created = AssertSuccess(await ManagementCall(host, editor, edit, "model_context_editor_create_server",
            new { serverName, serverTitle = "Legacy", serverDescription = "Legacy MCP", hidden = true }));
        Assert.Equal(serverName, created.GetProperty("name").GetString());
        Assert.True(created.GetProperty("secured").GetBoolean());

        var prompt = AssertSuccess(await ManagementCall(host, editor, edit, "model_context_editor_add_prompt",
            new { serverName, promptName, prompt = "Hello {name}" }));
        Assert.Equal("Hello {name}", prompt.GetProperty("prompt").GetString());
        Assert.Equal("name", prompt.GetProperty("template").GetProperty("arguments")[0].GetProperty("name").GetString());
        var current = AssertSuccess(await ManagementCall(host, editor, edit, "get_custom_mcp_prompt", new { id = serverName, promptName }));
        Assert.Contains("Hello {name}", current.GetRawText());

        var resource = AssertSuccess(await ManagementCall(host, editor, edit, "model_context_editor_add_resource",
            new { serverName, uri, name = "report", mimeType = "application/json", priority = 0.5 }));
        Assert.Equal(uri, resource.GetProperty("uri").GetString());
        Assert.Equal(0.5, resource.GetProperty("annotations").GetProperty("priority").GetDouble());
        var template = AssertSuccess(await ManagementCall(host, editor, edit, "model_context_editor_add_resource_template",
            new { serverName, uriTemplate, name = "reports" }));
        Assert.Equal(uriTemplate, template.GetProperty("uriTemplate").GetString());

        var last = await ManagementCall(host, security, secure, "model_context_security_editor_remove_owner", new { serverName, ownerUserId = User });
        Assert.True(IsError(last));
        var added = await ManagementCall(host, security, secure, "model_context_security_editor_add_owner", new { serverName, ownerUserId });
        Assert.False(IsError(added), added.GetRawText());
        var group = await ManagementCall(host, security, secure, "model_context_security_editor_add_security_group", new { serverName, securityGroupId });
        Assert.False(IsError(group), group.GetRawText());
        var access = AssertSuccess(await ManagementCall(host, security, secure, "get_custom_mcp_access", new { id = serverName }));
        Assert.Contains(ownerUserId, access.GetProperty("owners").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(securityGroupId, Assert.Single(access.GetProperty("groups").EnumerateArray()).GetString());
        Assert.False(access.GetProperty("tenantVisible").GetBoolean());
    }

    [Fact]
    public async Task CustomManagementContentChangesAreLiveAndCloneDoesNotCopyPolicy()
    {
        await using var host = await StartCustomManagement(new());
        var editor = Base + CustomHosting.ContentEditor;
        var security = Base + CustomHosting.SecurityEditor;
        var token = await ManagementToken(host, editor);
        var securityToken = await ManagementToken(host, security);
        const string id = "example";
        const string newId = "example-copy";
        const string promptName = "welcome";
        const string argumentName = "name";
        const string uri = "https://files.example.test/report.csv";
        const string newUri = "https://files.example.test/new.csv";
        const string uriTemplate = "https://files.example.test/{name}.csv";

        await Edit("create_custom_mcp", new { id, title = "First" });
        await Edit("add_custom_mcp_prompt", new { id, promptName, body = "Hello {name}" });
        await Edit("add_custom_mcp_prompt_argument", new { id, promptName, argumentName });
        await Edit("update_custom_mcp_prompt_argument", new { id, promptName, argumentName, required = true });
        var argument = await Edit("get_custom_mcp_prompt_argument", new { id, promptName, argumentName });
        Assert.True(argument.GetProperty("required").GetBoolean());
        await Edit("update_custom_mcp_prompt", new { id, promptName, body = "Hi {name}" });
        Assert.True(IsError(await ManagementCall(host, editor, token, "add_custom_mcp_prompt", new { id, promptName, body = "duplicate" })));

        var live = Base + "/" + id;
        var liveToken = await ManagementToken(host, live);
        var prompt = Result(await ReadRpc(await host.McpAsync(live, liveToken, "prompts/get", promptName, parameters: new()
        { ["name"] = promptName, ["arguments"] = new { name = "Robin" } })));
        Assert.Equal("Hi Robin", prompt.GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString());

        await Edit("add_custom_mcp_resource", new { id, uri, name = "report", mimeType = "text/csv" });
        await Edit("update_custom_mcp_resource", new { id, uri, newUri });
        Assert.Equal("text/csv", (await Edit("get_custom_mcp_resource", new { id, uri = newUri })).GetProperty("mimeType").GetString());
        await Edit("add_custom_mcp_resource_template", new { id, uriTemplate, name = "files" });
        await Edit("update_custom_mcp_resource_template", new { id, uriTemplate, title = "Reports" });
        Assert.Equal("Reports", (await Edit("get_custom_mcp_resource_template", new { id, uriTemplate })).GetProperty("title").GetString());
        Assert.True(IsError(await ManagementCall(host, editor, token, "add_custom_mcp_resource_template",
            new { id, uriTemplate = "https://{host}/files", name = "invalid" })));

        AssertSuccess(await ManagementCall(host, security, securityToken, "set_custom_mcp_tenant_access", new { id, tenantVisible = true }));
        AssertSuccess(await ManagementCall(host, security, securityToken, "set_custom_mcp_discovery", new { id, hidden = false }));
        await Edit("clone_custom_mcp", new { id, newId });
        var clonePolicy = AssertSuccess(await ManagementCall(host, security, securityToken, "get_custom_mcp_access", new { id = newId }));
        Assert.False(clonePolicy.GetProperty("tenantVisible").GetBoolean());
        Assert.True(clonePolicy.GetProperty("hidden").GetBoolean());
        Assert.Equal(User, Assert.Single(clonePolicy.GetProperty("owners").EnumerateArray()).GetString());
        Assert.Single((await Edit("list_custom_mcp_prompts", new { id = newId })).EnumerateArray());

        await Edit("remove_custom_mcp_prompt_argument", new { id, promptName, argumentName });
        Assert.Empty((await Edit("list_custom_mcp_prompt_arguments", new { id, promptName })).EnumerateArray());
        await Edit("remove_custom_mcp_prompt", new { id, promptName });
        await Edit("remove_custom_mcp_resource", new { id, uri = newUri });
        await Edit("remove_custom_mcp_resource_template", new { id, uriTemplate });
        Assert.Empty((await Edit("list_custom_mcp_resources", new { id })).EnumerateArray());
        Assert.Empty((await Edit("list_custom_mcp_resource_templates", new { id })).EnumerateArray());
        await Edit("delete_custom_mcp", new { id });
        using var deleted = await host.McpAsync(live, liveToken, "server/discover");
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.Single((await Edit("list_owned_custom_mcps", new { })).EnumerateArray());

        async Task<JsonElement> Edit(string tool, object args) => AssertSuccess(await ManagementCall(host, editor, token, tool, args));
    }

    [Fact]
    public async Task CustomManagementSeparatesOwnersFromConnectAndDiscoveryPolicy()
    {
        var store = new MemoryCustomStore();
        var otherTenant = Guid.NewGuid();
        const string otherTenantId = "different-tenant";
        var otherHash = await store.PutDefinitionAsync(otherTenantId, "1.0.0", new(new() { Name = otherTenantId, Version = "1.0.0" }, null, [], [], []), default);
        await store.SaveAsync(otherTenantId, new(otherTenant, [Guid.Parse(User)], [], true, false, new("1.0.0", otherHash)), null, default);
        await using var host = await StartCustomManagement(store);
        var editor = Base + CustomHosting.ContentEditor;
        var security = Base + CustomHosting.SecurityEditor;
        const string id = "policy";
        var live = Base + "/" + id;
        var ownerToken = await ManagementToken(host, security);
        var memberId = Guid.NewGuid().ToString();
        var member = host.Entra.Jwt(DefaultApp, Spa, user: memberId);
        var memberToken = await ManagementToken(host, security, member);
        var memberEditor = await ManagementToken(host, editor, member);
        var memberLive = await ManagementToken(host, live, member);
        AssertSuccess(await ManagementCall(host, editor, await ManagementToken(host, editor), "create_custom_mcp", new { id }));
        await Status(HttpStatusCode.NotFound);

        Assert.True(IsError(await Security("remove_custom_mcp_owner", new { id, ownerId = User })));
        Assert.True(IsError(await Security("add_custom_mcp_owner", new { id, ownerId = Guid.Empty })));
        Assert.True(IsError(await Security("get_custom_mcp_access", new { id = otherTenantId })));
        Assert.Single(AssertSuccess(await Security("list_owned_custom_mcps", new { })).EnumerateArray());

        AssertSuccess(await Security("set_custom_mcp_tenant_access", new { id, tenantVisible = true }));
        await Status(HttpStatusCode.OK);
        Assert.Empty(AssertSuccess(await Security("list_owned_custom_mcps", new { }, memberToken)).EnumerateArray());
        Assert.True(IsError(await Security("get_custom_mcp_access", new { id }, memberToken)));
        Assert.True(IsError(await Security("add_custom_mcp_owner", new { id, ownerId = memberId }, memberToken)));
        Assert.True(IsError(await ManagementCall(host, editor, memberEditor, "update_custom_mcp", new { id, title = "denied" }, FormCapability)));

        AssertSuccess(await Security("set_custom_mcp_discovery", new { id, hidden = false }));
        AssertSuccess(await Security("set_custom_mcp_tenant_access", new { id, tenantVisible = false }));
        await Status(HttpStatusCode.NotFound); // Being in the public catalog grants no access.
        AssertSuccess(await Security("add_custom_mcp_owner", new { id, ownerId = memberId }));
        await Status(HttpStatusCode.OK);
        Assert.Single(AssertSuccess(await Security("list_owned_custom_mcps", new { }, memberToken)).EnumerateArray());
        AssertSuccess(await ManagementCall(host, editor, memberEditor, "update_custom_mcp", new { id, title = "Allowed" }));
        AssertSuccess(await Security("remove_custom_mcp_owner", new { id, ownerId = User }, memberToken));
        Assert.True(IsError(await Security("get_custom_mcp_access", new { id })));
        Assert.True(IsError(await Security("remove_custom_mcp_owner", new { id, ownerId = memberId }, memberToken)));

        Task<JsonElement> Security(string tool, object args, string? token = null) => ManagementCall(host, security, token ?? ownerToken, tool, args);
        async Task Status(HttpStatusCode code)
        {
            using var response = await host.McpAsync(live, memberLive, "server/discover");
            Assert.Equal(code, response.StatusCode);
        }
    }

    [Fact]
    public async Task CustomManagementConfirmationBindsPropertiesIdentityAndRevision()
    {
        var store = new MemoryCustomStore();
        await using var host = await StartCustomManagement(store);
        var editor = Base + CustomHosting.ContentEditor;
        var security = Base + CustomHosting.SecurityEditor;
        var editorToken = await ManagementToken(host, editor);
        var securityToken = await ManagementToken(host, security);
        const string id = "review";

        var proposed = new { id, title = "Review", instructions = "First instruction\nSecond instruction" };
        var create = await ManagementCall(host, editor, editorToken, "create_custom_mcp", proposed, FormCapability);
        Assert.Equal("input_required", create.GetProperty("resultType").GetString());
        Assert.Null(await store.GetAsync(id, default));
        var createFields = ReviewFields(create);
        Assert.Equal(CustomDefinition.MaxBytes, createFields.GetProperty("instructions").GetProperty("maxLength").GetInt32());
        Assert.Equal(proposed.instructions, createFields.GetProperty("instructions").GetProperty("default").GetString());
        Assert.False(createFields.GetProperty("title").TryGetProperty("maxLength", out _));
        AssertSuccess(await ManagementCall(host, editor, editorToken, "create_custom_mcp", proposed,
            FormCapability, create, new { action = "accept", content = proposed }));

        const string addPrompt = "add_custom_mcp_prompt";
        var prompt = new { id, promptName = "review-note", body = "First line\nSecond line" };
        var promptReview = await ManagementCall(host, editor, editorToken, addPrompt, prompt, FormCapability);
        var body = ReviewFields(promptReview).GetProperty("body");
        Assert.Equal(CustomDefinition.MaxBytes, body.GetProperty("maxLength").GetInt32());
        Assert.Equal(prompt.body, body.GetProperty("default").GetString());
        Assert.True(IsError(await ManagementCall(host, editor, editorToken, addPrompt, prompt, FormCapability, promptReview,
            new { action = "accept", content = new { id, prompt.promptName, body = "Changed text" } })));
        AssertSuccess(await ManagementCall(host, editor, editorToken, addPrompt, prompt, FormCapability, promptReview,
            new { action = "accept", content = prompt }));

        // Refuse altered arguments, altered replies and decline/cancel, even though they refer to a real prompt.
        const string tool = "set_custom_mcp_tenant_access";
        var args = new { id, tenantVisible = true };
        var coOwnerId = Guid.NewGuid().ToString();
        var secondOwner = await ManagementToken(host, security, host.Entra.Jwt(DefaultApp, Spa, user: coOwnerId));
        AssertSuccess(await ManagementCall(host, security, securityToken, "add_custom_mcp_owner", new { id, ownerId = coOwnerId }));
        var pending = await ManagementCall(host, security, securityToken, tool, args, FormCapability);
        var form = pending.GetProperty("inputRequests").GetProperty("confirmChange").GetProperty("params");
        Assert.Equal("form", form.GetProperty("mode").GetString());
        var props = form.GetProperty("requestedSchema").GetProperty("properties");
        Assert.Equal(id, props.GetProperty("id").GetProperty("default").GetString());
        Assert.True(props.GetProperty("tenantVisible").GetProperty("default").GetBoolean());
        Assert.False((await store.GetAsync(id, default))!.Value.Manifest.TenantVisible);

        Assert.True(IsError(await Continue(new { action = "decline" })));
        Assert.True(IsError(await Continue(new { action = "cancel" })));
        Assert.True(IsError(await Continue(new { action = "accept", content = new { id } })));
        Assert.True(IsError(await Continue(new { action = "accept", content = new { id, tenantVisible = false } })));
        Assert.True(IsError(await Continue(new { action = "accept", content = args }, token: secondOwner)));
        Assert.True(IsError(await Continue(new { action = "accept", content = new { id, tenantVisible = false } }, changed: new { id, tenantVisible = false })));
        Assert.False((await store.GetAsync(id, default))!.Value.Manifest.TenantVisible);

        AssertSuccess(await ManagementCall(host, editor, editorToken, "update_custom_mcp", new { id, title = "Concurrent edit" }));
        Assert.True(IsError(await Continue(new { action = "accept", content = args })));
        Assert.False((await store.GetAsync(id, default))!.Value.Manifest.TenantVisible);
        pending = await ManagementCall(host, security, securityToken, tool, args, FormCapability);
        AssertSuccess(await Continue(new { action = "accept", content = args }));
        Assert.True((await store.GetAsync(id, default))!.Value.Manifest.TenantVisible);
        Assert.True(IsError(await Continue(new { action = "accept", content = args })));

        var deletion = await ManagementCall(host, editor, editorToken, "delete_custom_mcp", new { id }, FormCapability);
        Assert.True(IsError(await ManagementCall(host, editor, editorToken, "delete_custom_mcp", new { id }, FormCapability,
            deletion, new { action = "accept", content = new { id = "different" } })));
        Assert.NotNull(await store.GetAsync(id, default));
        AssertSuccess(await ManagementCall(host, editor, editorToken, "delete_custom_mcp", new { id }, FormCapability,
            deletion, new { action = "accept", content = new { id } }));
        Assert.Null(await store.GetAsync(id, default));

        Task<JsonElement> Continue(object response, object? changed = null, string? token = null) =>
            ManagementCall(host, security, token ?? securityToken, tool, changed ?? args, FormCapability, pending, response);

        static JsonElement ReviewFields(JsonElement pending) => pending.GetProperty("inputRequests").GetProperty("confirmChange")
            .GetProperty("params").GetProperty("requestedSchema").GetProperty("properties");
    }

    private static Task<Fixture> StartCustomManagement(MemoryCustomStore store, bool forwardScheme = false) => Fixture.StartAsync(
        forwardScheme: forwardScheme, customStore: store, overrides: new() { ["ConnectionStrings:CustomMcp"] = "UseDevelopmentStorage=true" });

    private static async Task<string> ManagementToken(Fixture host, string endpoint, string? identity = null) =>
        await ReadWrapped(await host.TokenAsync("default", Exchange(identity ?? host.Jwt(DefaultApp, Spa), endpoint)));

    private static async Task<JsonElement> ManagementCall(Fixture host, string endpoint, string token, string tool, object args,
        object? capabilities = null, JsonElement? pending = null, object? response = null)
    {
        var call = Tool(tool, args);
        if (pending is { } previous)
        {
            call["requestState"] = previous.GetProperty("requestState").GetString()!;
            call["inputResponses"] = new Dictionary<string, object?> { ["confirmChange"] = response };
        }
        return Result(await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, parameters: call, clientCapabilities: capabilities)));
    }

    private static JsonElement AssertSuccess(JsonElement result)
    {
        Assert.False(IsError(result), result.GetRawText());
        return result.GetProperty("structuredContent");
    }
}

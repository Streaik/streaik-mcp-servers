using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;
using Streaik.Mcp.Custom;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    [Fact]
    public async Task Discovery_exports_current_custom_releases_without_changing_transport_access()
    {
        const string listingPath = "/team/mcp/v0.1/servers";
        const string authority = "tools.example.test";
        const string origin = "https://" + authority + "/team/mcp";
        const string marker = "net.streaik/entra-protected-remotes";
        const string ownerOnly = "sales-images";
        const string iconUrl = "https://assets.example.test/custom.png";
        const string privateInstructions = "Not catalog metadata.";
        var store = new MemoryCustomStore();
        var owner = Guid.Parse(User);
        var tenant = Guid.Parse(Tenant);
        var group = Guid.NewGuid();
        var first = await Put(ownerOnly, "1.0.0");
        var next = await Put(ownerOnly, "1.1.0");
        await store.SaveAsync(ownerOnly, new(tenant, [owner], [], false, false, new("1.1.0", next), "1.0.0", new() { ["1.0.0"] = first }), null, default);
        var groupHash = await Put("group-only", "1.0.0");
        await store.SaveAsync("group-only", new(tenant, [owner], [group], false, false, null, "1.0.0", new() { ["1.0.0"] = groupHash }), null, default);
        var hiddenHash = await Put("hidden-release", "1.0.0");
        await store.SaveAsync("hidden-release", new(tenant, [owner], [], true, true, null, "1.0.0", new() { ["1.0.0"] = hiddenHash }), null, default);
        var draftHash = await Put("draft-only", "1.0.0");
        await store.SaveAsync("draft-only", new(tenant, [owner], [], true, false, new("1.0.0", draftHash), null, []), null, default);
        // A preexisting custom publication must not replace a built-in that shares its ID.
        var collision = await Put("modelcontext-utils", "1.0.0");
        await store.SaveAsync("modelcontext-utils", new(tenant, [owner], [], true, false, null, "1.0.0", new() { ["1.0.0"] = collision }), null, default);

        await using var host = await Fixture.StartAsync(forwardScheme: true, customStore: store,
            overrides: new() { ["ConnectionStrings:CustomMcp"] = "UseDevelopmentStorage=true" });
        var initial = await ReadCatalog();
        var path = $"/{ownerOnly}";
        var server = initial[origin + path];
        Assert.Equal("test.example.tools/custom.sales-images", server.GetProperty("name").GetString());
        Assert.Equal("Custom images", server.GetProperty("title").GetString());
        Assert.Equal("Custom MCP server.", server.GetProperty("description").GetString());
        Assert.Equal("1.0.0", server.GetProperty("version").GetString());
        Assert.Equal(iconUrl, Assert.Single(server.GetProperty("icons").EnumerateArray()).GetProperty("src").GetString());
        Assert.False(server.TryGetProperty("websiteUrl", out _));
        var remote = Assert.Single(server.GetProperty("remotes").EnumerateArray());
        Assert.Equal("streamable-http", remote.GetProperty("type").GetString());
        Assert.True(JsonElement.DeepEquals(initial[origin + "/openai-images"].GetProperty("remotes")[0].GetProperty("headers"), remote.GetProperty("headers")));
        Assert.Equal(origin + path, Assert.Single(server.GetProperty("_meta").GetProperty(marker).EnumerateArray()).GetString());
        Assert.False(initial[origin + "/modelcontext-utils"].GetProperty("remotes")[0].TryGetProperty("headers", out _));
        Assert.False(initial[origin + "/modelcontext-utils"].TryGetProperty("_meta", out _));
        Assert.Equal(new[] { origin + "/group-only", origin + path }, CustomUrls(initial));
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/.well-known/oauth-protected-resource/team/mcp/modelcontext-utils")).StatusCode);

        using var anonymous = await host.McpAsync(Base + path, method: "server/discover");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var otherUser = host.Entra.Jwt(DefaultApp, Spa, user: Guid.NewGuid().ToString(), groups: [group.ToString()]);
        var wrapped = await ReadWrapped(await host.TokenAsync("default", Exchange(otherUser, Base + path)));
        using var rejected = await host.McpAsync(Base + path, wrapped, "server/discover");
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);

        var (manifest, etag) = (await store.GetAsync(ownerOnly, default))!.Value;
        await store.SaveAsync(ownerOnly, manifest with
        {
            Current = "1.1.0", Draft = null, Releases = new(manifest.Releases) { ["1.1.0"] = next },
        }, etag, default);
        var updated = await ReadCatalog();
        Assert.Equal(new[] { origin + "/group-only", origin + path }, CustomUrls(updated));
        Assert.Equal("1.1.0", updated[origin + path].GetProperty("version").GetString());
        Assert.Equal(new string('x', 99) + "😀", updated[origin + path].GetProperty("description").GetString());

        Task<string> Put(string id, string version) => store.PutDefinitionAsync(id, version, new(new()
        {
            Name = id, Title = "Custom images", Version = version, Description = version == "1.1.0" ? new string('x', 99) + "😀more" : null,
            WebsiteUrl = "https://assets.example.test/?sig=not-public",
            Icons = [new() { Source = iconUrl, MimeType = "image/png", Sizes = ["32x32"] }, new() { Source = iconUrl + "?sig=not-public" }],
        }, privateInstructions, [], [], []), default);

        async Task<Dictionary<string, JsonElement>> ReadCatalog()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, listingPath);
            request.Headers.Host = authority;
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("Origin", "https://registry.example.test");
            using var response = await host.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            var catalog = await response.Content.ReadFromJsonAsync<JsonElement>();
            var raw = catalog.GetRawText();
            foreach (var value in new[] { privateInstructions, owner.ToString(), group.ToString(), tenant.ToString(), "not-public" })
                Assert.DoesNotContain(value, raw);
            var servers = catalog.GetProperty("servers").EnumerateArray().Select(entry => entry.GetProperty("server"))
                .ToDictionary(item => item.GetProperty("remotes")[0].GetProperty("url").GetString()!);
            Assert.Equal(servers.Count, catalog.GetProperty("metadata").GetProperty("count").GetInt32());
            return servers;
        }

        static IEnumerable<string> CustomUrls(Dictionary<string, JsonElement> servers) =>
            servers.Where(pair => pair.Value.GetProperty("name").GetString()!.StartsWith("test.example.tools/custom.", StringComparison.Ordinal))
                .Select(pair => pair.Key);
    }

    [Fact]
    public async Task CustomEditorsPublishFrozenVersionsAtOneStableUrlAndReadsUseTheExactDynamicsAudience()
    {
        const string dynamics = "https://contoso.crm4.dynamics.com/api/data/v9.2/accounts";
        const string sharePoint = "https://contoso.sharepoint.com/sites/project/Shared%20Documents/report.csv";
        const string publicCsv = "https://files.example.test/report.csv";
        var store = new MemoryCustomStore();
        var upstreamCalls = 0;
        using var upstream = new ToolGraphStub(request =>
        {
            upstreamCalls++;
            Assert.Equal("GET", request.Method);
            if (request.Uri.AbsoluteUri == publicCsv)
            {
                Assert.Null(request.Bearer);
                return new(HttpStatusCode.OK) { Content = new StringContent("name,note\nrow,\"one\ntwo\"", System.Text.Encoding.UTF8, "text/csv") };
            }
            Assert.Equal("downstream-token", request.Bearer);
            if (request.Uri.Host == "graph.microsoft.com")
            {
                Assert.StartsWith("/v1.0/shares/u!", request.Uri.AbsolutePath);
                Assert.EndsWith("/driveItem/content", request.Uri.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = new StringContent("file,status\nreport,ok", System.Text.Encoding.UTF8, "text/csv") };
            }
            Assert.StartsWith(dynamics, request.Uri.AbsoluteUri);
            if (request.Uri.AbsolutePath.EndsWith("/denied", StringComparison.Ordinal)) return new(HttpStatusCode.Forbidden);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"value\":[]}", System.Text.Encoding.UTF8, "application/json") };
        });
        await using var host = await Fixture.StartAsync(overrides: new() { ["ConnectionStrings:CustomMcp"] = "UseDevelopmentStorage=true",
            ["Mcp:OAuth:Profiles:default:SharePointTenantName"] = "contoso" },
            customStore: store, customReads: upstream);
        var editor = Base + CustomHosting.ContentEditor;
        var security = Base + CustomHosting.SecurityEditor;
        const string name = "sales.example";
        var release = Base + $"/{name}";
        var legacy = Base + $"/custom/{name}/1.0.0";
        const string metadataPath = "/.well-known/oauth-protected-resource/team/mcp";
        var identity = host.Jwt(DefaultApp, Spa);
        async Task<string> Token(string endpoint, string jwt) => await ReadWrapped(await host.TokenAsync("default", Exchange(jwt, endpoint)));
        var editorialToken = await Token(editor, identity);
        var securityToken = await Token(security, identity);
        var releaseToken = await Token(release, identity);
        using var unauthenticated = await host.McpAsync(release, method: "server/discover");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal($"Bearer resource_metadata=\"https://tools.example.test{metadataPath}/{name}\"", unauthenticated.Headers.WwwAuthenticate.ToString());
        var metadata = await host.Client.GetFromJsonAsync<JsonElement>($"{metadataPath}/{name}");
        Assert.Equal(release, metadata.GetProperty("resource").GetString());
        Assert.Equal(Base + "/oauth/default", metadata.GetProperty("authorization_servers")[0].GetString());
        Assert.Contains("access_as_user", metadata.GetProperty("scopes_supported")[0].GetString());
        Assert.DoesNotContain("dynamics.com", metadata.GetRawText());
        using var rejectedExchange = await host.TokenAsync("default", Exchange(identity, legacy));
        Assert.Equal(HttpStatusCode.BadRequest, rejectedExchange.StatusCode);
        Assert.Equal("invalid_target", (await rejectedExchange.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(metadataPath + $"/custom/{name}/1.0.0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.McpAsync(legacy, releaseToken, "server/discover")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.McpAsync(release + "/", releaseToken, "server/discover")).StatusCode);

        foreach (var reserved in new[] { "modelcontext-utils", "openai-images", "oauth", "v0.1", "custom", "custom-mcp-editor" })
            Assert.True((await RpcTool(editor, editorialToken, "create_custom_mcp", new { id = reserved })).GetProperty("isError").GetBoolean());
        var created = await Tool(editor, editorialToken, "create_custom_mcp", new { id = name, title = "Sales" });
        Assert.Equal("1.0.0", created.GetProperty("version").GetString());
        using var draftUnavailable = await host.McpAsync(release, releaseToken, "server/discover");
        Assert.Equal(HttpStatusCode.NotFound, draftUnavailable.StatusCode);

        var definition = new
        {
            serverInfo = new { name, version = "1.0.0", title = "Sales" }, prompts = Array.Empty<object>(),
            resources = new[] { new { uri = dynamics, name = "accounts", mimeType = "application/json" } }, resourceTemplates = Array.Empty<object>(),
        };
        var saved = await Tool(editor, editorialToken, "save_custom_mcp_draft", new { id = name, etag = ETag(created), definition });
        var stale = await RpcTool(editor, editorialToken, "publish_custom_mcp_version", new { id = name, etag = ETag(created) });
        Assert.True(stale.GetProperty("isError").GetBoolean());
        var publish = await Tool(editor, editorialToken, "publish_custom_mcp_version", new { id = name, etag = ETag(saved) });
        Assert.Equal(release, publish.GetProperty("url").GetString());
        var discovered = (await ReadRpc(await host.McpAsync(release, releaseToken, "server/discover"))).GetProperty("result");
        Assert.Equal("1.0.0", Version(discovered));
        Assert.DoesNotContain("\"tools\"", discovered.GetProperty("capabilities").GetRawText());
        Assert.DoesNotContain("owners", discovered.GetRawText());
        using var wrongResource = await host.McpAsync(Base + "/other-sales", releaseToken, "server/discover");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResource.StatusCode);

        var invalidPage = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", dynamics,
            new() { ["uri"] = dynamics, ["_meta"] = new Dictionary<string, object> { ["limit"] = 0 } }));
        Assert.Equal((int)McpErrorCode.InvalidParams, invalidPage.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, upstreamCalls);
        var read = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", dynamics,
            new() { ["uri"] = dynamics, ["_meta"] = new Dictionary<string, object> { ["limit"] = 1 } }));
        Assert.Contains("value", read.GetProperty("result").GetRawText());
        Assert.Equal("https://contoso.crm4.dynamics.com/.default", host.Entra.LastForm["scope"].ToString());
        Assert.Equal(1, upstreamCalls);
        var listedResources = (await ReadRpc(await host.McpAsync(release, releaseToken, "resources/list"))).GetProperty("result").GetProperty("resources");
        Assert.Equal(dynamics, Assert.Single(listedResources.EnumerateArray()).GetProperty("uri").GetString());
        var workspace = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", sharePoint, new() { ["uri"] = sharePoint }));
        Assert.Contains("report,ok", workspace.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString());
        Assert.Equal("https://graph.microsoft.com/Files.ReadWrite", host.Entra.LastForm["scope"].ToString());
        var publicPage = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", publicCsv,
            new() { ["uri"] = publicCsv, ["_meta"] = new Dictionary<string, object> { ["limit"] = 1 } }));
        var page = publicPage.GetProperty("result").GetProperty("contents")[0];
        Assert.Equal("name,note\n", page.GetProperty("text").GetString());
        Assert.Equal("csv:1", page.GetProperty("_meta").GetProperty("nextCursor").GetString());
        var deniedUri = dynamics + "/denied";
        Assert.True((await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", deniedUri, new() { ["uri"] = deniedUri }))).TryGetProperty("error", out _));
        Assert.Equal(4, upstreamCalls);

        host.Entra.DenyObo = true;
        var consent = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", dynamics, new() { ["uri"] = dynamics }));
        Assert.Contains("delegated access", consent.GetProperty("error").GetRawText());
        Assert.Equal(4, upstreamCalls);

        var publishedState = await Tool(editor, editorialToken, "get_custom_mcp_draft", new { id = name });
        var forked = await Tool(editor, editorialToken, "fork_custom_mcp_version", new { id = name, fromVersion = "1.0.0", version = "1.1.0", etag = ETag(publishedState) });
        Assert.Equal("1.0.0", await CurrentVersion());
        var second = await Tool(editor, editorialToken, "publish_custom_mcp_version", new { id = name, etag = ETag(forked) });
        Assert.Equal(release, second.GetProperty("url").GetString());
        Assert.Equal("1.1.0", await CurrentVersion());
        var manifest = (await store.GetAsync(name, default))!.Value.Manifest;
        Assert.Equal("1.1.0", manifest.Current);
        Assert.Equal("1.0.0", (await store.ReadAsync(name, manifest.Releases["1.0.0"], default))!.ServerInfo.Version);

        var access = await Tool(security, securityToken, "get_custom_mcp_access", new { id = name });
        var group = Guid.NewGuid();
        var member = host.Entra.Jwt(DefaultApp, Spa, user: Guid.NewGuid().ToString(), groups: [group.ToString()]);
        var memberToken = await Token(release, member);
        var memberEditorToken = await Token(editor, member);
        var denied = await host.McpAsync(release, memberToken, "server/discover");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        await Tool(security, securityToken, "set_custom_mcp_access", new { id = name, etag = ETag(access), owners = new[] { User }, groups = new[] { group }, tenantVisible = false, hidden = false });
        Assert.True((await ReadRpc(await host.McpAsync(release, memberToken, "server/discover"))).TryGetProperty("result", out _));
        var visible = await Tool(editor, memberEditorToken, "list_custom_mcps", new { });
        var listed = Assert.Single(visible.EnumerateArray());
        Assert.Equal(release, listed.GetProperty("url").GetString());
        Assert.Equal("1.1.0", listed.GetProperty("current").GetString());
        var history = listed.GetProperty("releases").EnumerateArray().ToArray();
        Assert.Equal(new[] { "1.0.0", "1.1.0" }, history.Select(item => item.GetProperty("version").GetString()));
        Assert.All(history, item => Assert.False(item.TryGetProperty("url", out _)));
        Assert.DoesNotContain("owners", visible.GetRawText());
        Assert.True((await RpcTool(editor, memberEditorToken, "get_custom_mcp_draft", new { id = name })).GetProperty("isError").GetBoolean());
        access = await Tool(security, securityToken, "get_custom_mcp_access", new { id = name });
        await Tool(security, securityToken, "set_custom_mcp_access", new { id = name, etag = ETag(access), owners = new[] { User }, groups = Array.Empty<Guid>(), tenantVisible = false, hidden = false });
        Assert.Equal(HttpStatusCode.NotFound, (await host.McpAsync(release, memberToken, "server/discover")).StatusCode);

        async Task<string?> CurrentVersion() => Version((await ReadRpc(await host.McpAsync(release, releaseToken, "server/discover"))).GetProperty("result"));
        static string? Version(JsonElement result) => result.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo")
            .GetProperty("version").GetString();
        async Task<JsonElement> RpcTool(string endpoint, string token, string tool, object arguments) =>
            (await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, new() { ["name"] = tool, ["arguments"] = arguments }))).GetProperty("result");
        async Task<JsonElement> Tool(string endpoint, string token, string tool, object arguments)
        {
            var result = await RpcTool(endpoint, token, tool, arguments);
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
            return result.GetProperty("structuredContent");
        }
        static string ETag(JsonElement value) => value.GetProperty("etag").GetString()!;
    }

    [Theory]
    [InlineData("https://graph.microsoft.com/v1.0/me/messages", "https://graph.microsoft.com/Mail.Read")]
    [InlineData("https://graph.microsoft.com/v1.0/me/drive/root", "https://graph.microsoft.com/Files.Read")]
    [InlineData("https://northwind.sharepoint.com/sites/dev/_api/web", "https://northwind.sharepoint.com/.default")]
    [InlineData("https://northwind.sharepoint.com/sites/dev/report.xlsx", "https://graph.microsoft.com/Files.ReadWrite")]
    [InlineData("https://contoso.crm.dynamics.com/api/data/v9.2/contacts", "https://contoso.crm.dynamics.com/.default")]
    [InlineData("https://api.applicationinsights.azure.com/v1/apps/synthetic/query", "https://api.applicationinsights.io/.default")]
    [InlineData("https://example.com/public.json", null)]
    public void ProtectedResourcesSelectOnlyTheRelevantAudience(string url, string? expected) =>
        Assert.Equal(expected, MicrosoftResourceTarget.Resolve(new Uri(url), "northwind").Scope);

    [Fact]
    public void ResourceTemplatesRequireMatchingPathAndHost()
    {
        const string template = "https://contoso.crm.dynamics.com/api/data/{version}/accounts{?top,filter}";
        Assert.True(CustomResourceUris.IsSupported(template, true));
        Assert.True(CustomResourceUris.Matches(template, new("https://contoso.crm.dynamics.com/api/data/v9.2/accounts?filter=name%20eq%20ref")));
        Assert.False(CustomResourceUris.Matches(template, new("https://contoso.crm.dynamics.com/api/data/v9.2/contacts")));
        Assert.False(CustomResourceUris.Matches(template, new("https://another.crm.dynamics.com/api/data/v9.2/accounts?top=5")));
        Assert.False(CustomResourceUris.IsSupported("https://{tenant}.sharepoint.com/library", true));
        Assert.False(Streaik.Mcp.Hosting.PublicWebResources.IsPublic(IPAddress.Parse("169.254.169.254")));
        Assert.False(Streaik.Mcp.Hosting.PublicWebResources.IsPublic(IPAddress.Parse("::ffff:10.4.8.1")));
        Assert.Throws<McpProtocolException>(() => MicrosoftResourceTarget.Resolve(new("https://outside.sharepoint.com/_api/web"), "northwind"));
    }

    private sealed class MemoryCustomStore : ICustomMcpStore
    {
        private readonly Dictionary<string, (CustomManifest Manifest, string ETag)> _manifests = new();
        private readonly Dictionary<(string Id, string Hash), byte[]> _definitions = new();
        private int _revision;

        public Task<(CustomManifest Manifest, string ETag)?> GetAsync(string id, CancellationToken ct) =>
            Task.FromResult<(CustomManifest, string)?>(_manifests.TryGetValue(id, out var entry) ? entry : null);

        public async IAsyncEnumerable<string> ListAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var name in _manifests.Keys.ToArray()) { ct.ThrowIfCancellationRequested(); yield return name; }
            await Task.CompletedTask;
        }

        public Task<CustomDefinition?> ReadAsync(string id, string hash, CancellationToken ct) => Task.FromResult(
            _definitions.TryGetValue((id, hash), out var bytes) ? JsonSerializer.Deserialize<CustomDefinition>(bytes, CustomDefinition.Json) : null);

        public Task<string> PutDefinitionAsync(string id, string version, CustomDefinition definition, CancellationToken ct)
        {
            definition.Validate(id, version);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(definition, CustomDefinition.Json);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            _definitions.TryAdd((id, hash), bytes);
            return Task.FromResult(hash);
        }

        public Task SaveAsync(string id, CustomManifest manifest, string? expectedETag, CancellationToken ct)
        {
            if (_manifests.GetValueOrDefault(id).ETag != expectedETag) throw new CustomMcpConflict();
            _manifests[id] = (manifest, (++_revision).ToString());
            return Task.CompletedTask;
        }
    }
}

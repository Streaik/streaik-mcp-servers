using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;
using Streaik.Mcp.Custom;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    [Fact]
    public async Task CustomEditorsPublishFrozenVersionsAndProtectedReadsUseTheExactDynamicsAudience()
    {
        const string dynamics = "https://contoso.crm4.dynamics.com/api/data/v9.2/accounts";
        var store = new MemoryCustomStore();
        var upstreamCalls = 0;
        using var upstream = new ToolGraphStub(request =>
        {
            upstreamCalls++;
            Assert.Equal("GET", request.Method);
            Assert.Equal(dynamics, request.Uri.AbsoluteUri);
            Assert.Equal("downstream-token", request.Bearer);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"value\":[]}", System.Text.Encoding.UTF8, "application/json") };
        });
        await using var host = await Fixture.StartAsync(overrides: new() { ["ConnectionStrings:CustomMcp"] = "UseDevelopmentStorage=true" },
            customStore: store, customReads: upstream);
        var editor = Base + CustomHosting.ContentEditor;
        var security = Base + CustomHosting.SecurityEditor;
        const string name = "sales.example";
        var release = Base + $"/custom/{name}/1.0.0";
        var latest = Base + $"/custom/{name}/1.1.0";
        var identity = host.Jwt(DefaultApp, Spa);
        async Task<string> Token(string endpoint, string jwt) => await ReadWrapped(await host.TokenAsync("default", Exchange(jwt, endpoint)));
        var editorialToken = await Token(editor, identity);
        var securityToken = await Token(security, identity);
        var releaseToken = await Token(release, identity);
        using var unauthenticated = await host.McpAsync(release, method: "server/discover");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Contains("/team/mcp/custom/sales.example/1.0.0", unauthenticated.Headers.WwwAuthenticate.ToString());
        var metadata = await host.Client.GetStringAsync("/.well-known/oauth-protected-resource/team/mcp/custom/sales.example/1.0.0");
        Assert.Contains("access_as_user", metadata);
        Assert.DoesNotContain("dynamics.com", metadata);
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
        Assert.DoesNotContain("\"tools\"", discovered.GetProperty("capabilities").GetRawText());
        Assert.DoesNotContain("owners", discovered.GetRawText());
        using var wrongResource = await host.McpAsync(latest, releaseToken, "server/discover");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResource.StatusCode);

        var read = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", dynamics, new() { ["uri"] = dynamics }));
        Assert.Contains("value", read.GetProperty("result").GetRawText());
        Assert.Equal("https://contoso.crm4.dynamics.com/.default", host.Entra.LastForm["scope"].ToString());
        Assert.Equal(1, upstreamCalls);
        var unlisted = dynamics + "/example";
        Assert.True((await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", unlisted, new() { ["uri"] = unlisted }))).TryGetProperty("error", out _));
        Assert.Equal(1, upstreamCalls);

        host.Entra.DenyObo = true;
        var consent = await ReadRpc(await host.McpAsync(release, releaseToken, "resources/read", dynamics, new() { ["uri"] = dynamics }));
        Assert.Contains("delegated access", consent.GetProperty("error").GetRawText());
        Assert.Equal(1, upstreamCalls);

        var publishedState = await Tool(editor, editorialToken, "get_custom_mcp_draft", new { id = name });
        var forked = await Tool(editor, editorialToken, "fork_custom_mcp_version", new { id = name, fromVersion = "1.0.0", version = "1.1.0", etag = ETag(publishedState) });
        await Tool(editor, editorialToken, "publish_custom_mcp_version", new { id = name, etag = ETag(forked) });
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
        Assert.Contains(release, visible.GetRawText());
        Assert.DoesNotContain("owners", visible.GetRawText());
        Assert.True((await RpcTool(editor, memberEditorToken, "get_custom_mcp_draft", new { id = name })).GetProperty("isError").GetBoolean());
        access = await Tool(security, securityToken, "get_custom_mcp_access", new { id = name });
        await Tool(security, securityToken, "set_custom_mcp_access", new { id = name, etag = ETag(access), owners = new[] { User }, groups = Array.Empty<Guid>(), tenantVisible = false, hidden = false });
        Assert.Equal(HttpStatusCode.NotFound, (await host.McpAsync(release, memberToken, "server/discover")).StatusCode);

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
        Assert.False(CustomWebResources.IsPublic(IPAddress.Parse("169.254.169.254")));
        Assert.False(CustomWebResources.IsPublic(IPAddress.Parse("::ffff:10.4.8.1")));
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

using System.Net;
using System.Text.Json;
using Streaik.Mcp.Servers;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    [Fact]
    public async Task HeaderAuthKeepsTheSameCallerKeyOnCanonicalAndAliasRoutes()
    {
        const string canonical = "/anthropic-memorystores";
        const string alias = "/anthropic-memory-stores";
        const string resource = "https://api.anthropic.com/v1/memory_stores";
        using var anthropic = new ProviderStub((request, _) =>
        {
            Assert.Equal(resource, request.RequestUri!.AbsoluteUri);
            Assert.Equal("caller-anthropic", Assert.Single(request.Headers.GetValues("x-api-key")));
            return Task.FromResult(JsonResponse(new { data = Array.Empty<object>() }));
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, configureServices: services => UseStub(services, "mcp-anthropic", anthropic));
        var catalog = await host.Client.GetFromJsonAsync<JsonElement>("/v0.1/servers");
        var remotes = catalog.GetProperty("servers").EnumerateArray().Select(item => item.GetProperty("server").GetProperty("remotes")[0]);
        var remote = Assert.Single(remotes, item => new Uri(item.GetProperty("url").GetString()!).AbsolutePath == canonical);
        Assert.Equal("x-api-key", Assert.Single(remote.GetProperty("headers").EnumerateArray()).GetProperty("name").GetString());
        Assert.DoesNotContain(remotes, item => new Uri(item.GetProperty("url").GetString()!).AbsolutePath == alias);
        var access = await host.Client.GetFromJsonAsync<JsonElement>("/.well-known/streaik-mcp-access");

        foreach (var path in new[] { canonical, alias })
        {
            Assert.Equal("headers", access.GetProperty("providerModes").GetProperty(path[1..]).GetString());
            var read = await ReadRpc(await host.McpAsync("https://localhost" + path, method: "resources/read", name: resource,
                parameters: new() { ["uri"] = resource }, headers: AnthropicCallerKey));
            Assert.True(read.TryGetProperty("result", out _), read.GetRawText());
        }
        Assert.Equal(2, anthropic.Calls);
    }

    [Fact]
    public async Task AllAliasesServeTheSameFixedMcpWithoutSharingOAuthTokensOrAppearingInDiscovery()
    {
        const string prefix = "/team/mcp";
        const string marker = "net.streaik/entra-protected-remotes";
        const string alternateProfileServer = "google-agent-editor";
        await using var host = await Fixture.StartAsync(forwardScheme: true, customStore: new MemoryCustomStore(), overrides: new()
        {
            ["ConnectionStrings:CustomMcp"] = "UseDevelopmentStorage=true",
            [$"Mcp:OAuth:ServerProfiles:{alternateProfileServer}"] = "images",
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, prefix + "/v0.1/servers");
        request.Headers.Host = new Uri(Base).Authority;
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var catalog = await response.Content.ReadFromJsonAsync<JsonElement>();
        var remotes = catalog.GetProperty("servers").EnumerateArray().Select(item => item.GetProperty("server"))
            .ToDictionary(server => server.GetProperty("remotes")[0].GetProperty("url").GetString()!);

        // Simplicate aliases require the optional Vault-backed host configuration and are covered separately.
        var migrations = McpCatalog.Servers.Values.Where(entry => !entry.Simplicate && entry.CanonicalPath != "/" + entry.Id).ToArray();
        Assert.Equal(39, migrations.Length);
        var todo = McpCatalog.Servers["microsoft-todo"];
        Assert.Equal("/microsoft-todo", Assert.Single(todo.RoutePaths));
        var defaultAssertion = host.Jwt(DefaultApp, Spa);
        var alternateAssertion = host.Jwt(ImagesApp, Spa);

        foreach (var entry in migrations.Append(todo))
        {
            var canonical = entry.CanonicalPath;
            var alias = "/" + entry.Id;
            var protectedRoute = entry.Obo is not null || entry.Id.StartsWith("anthropic-", StringComparison.Ordinal);
            var alternate = entry.Id == alternateProfileServer;
            var profile = alternate ? "images" : "default";
            var scope = alternate ? $"api://{ImagesApp}/access_as_user" : LegacyAudience + "/access_as_user";
            Assert.True(remotes.TryGetValue(Base + canonical, out var advertised), canonical);
            if (alias != canonical) Assert.DoesNotContain(Base + alias, remotes.Keys);
            Assert.Equal(protectedRoute, advertised.TryGetProperty("_meta", out var meta));
            if (protectedRoute) Assert.Equal(Base + canonical, Assert.Single(meta.GetProperty(marker).EnumerateArray()).GetString());

            JsonElement? canonicalResult = null;
            foreach (var path in new[] { canonical, alias }.Distinct())
            {
                Assert.False(EntraProfiles.CustomRoutes.IsResourcePath(path), path);
                var endpoint = Base + path;
                var metadataPath = EntraProfiles.ResourceMetadata + prefix + path;
                string? token = null;
                using var anonymous = await host.McpAsync(endpoint, method: "server/discover");
                if (protectedRoute)
                {
                    Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
                    Assert.Equal($"resource_metadata=\"{new Uri(Base).GetLeftPart(UriPartial.Authority)}{metadataPath}\"",
                        Assert.Single(anonymous.Headers.WwwAuthenticate).Parameter);
                    var metadata = await host.Client.GetFromJsonAsync<JsonElement>(metadataPath);
                    Assert.Equal(endpoint, metadata.GetProperty("resource").GetString());
                    Assert.Equal(Base + "/oauth/" + profile, Assert.Single(metadata.GetProperty("authorization_servers").EnumerateArray()).GetString());
                    Assert.Equal(scope, Assert.Single(metadata.GetProperty("scopes_supported").EnumerateArray()).GetString());
                    using var exchange = await host.TokenAsync(profile, Exchange(alternate ? alternateAssertion : defaultAssertion, endpoint));
                    token = await ReadWrapped(exchange);
                    if (canonical != alias)
                    {
                        using var otherUrl = await host.McpAsync(Base + (path == canonical ? alias : canonical), token, "server/discover");
                        Assert.Equal(HttpStatusCode.Unauthorized, otherUrl.StatusCode);
                    }
                }
                else
                {
                    Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
                    using var metadata = await host.Client.GetAsync(metadataPath);
                    Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
                }

                var result = (await ReadRpc(token is null ? anonymous : await host.McpAsync(endpoint, token, "server/discover"))).GetProperty("result");
                var info = result.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo");
                Assert.Equal(entry.CreateServerInfo().Name, info.GetProperty("name").GetString());
                if (canonicalResult is { } first)
                    Assert.True(JsonElement.DeepEquals(first.GetProperty("capabilities"), result.GetProperty("capabilities")), path);
                else canonicalResult = result;
            }
        }
    }
}

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeyedResourcePortsRequireTheClientKeyEvenWhenTheHostHasCentralKeys(bool headerAuth)
    {
        var servers = new[]
        {
            (Id: "basisregistratie-adressen-gebouwen", Path: "/basisregistratieadressengebouwen", Header: "X-Api-Key", Prefix: "",
                Uri: "https://api.bag.kadaster.nl/lvbag/individuelebevragingen/v2/panden/0123456789012345", Counts: (0, 6, 0)),
            (Id: "pexels", Path: "/pexels", Header: "Authorization", Prefix: "",
                Uri: "https://api.pexels.com/v1/curated", Counts: (2, 2, 5)),
            (Id: "pixabay", Path: "/pixabay", Header: "X-Pixabay-Api-Key", Prefix: "",
                Uri: "https://pixabay.com/api/?q=house", Counts: (2, 2, 0)),
            (Id: "unsplash", Path: "/unsplash", Header: "Authorization", Prefix: "Client-ID ",
                Uri: "https://api.unsplash.com/topics", Counts: (3, 5, 0)),
        };
        var upstreamKeys = new List<string>();
        using var provider = new ProviderStub((request, _) =>
        {
            var uri = request.RequestUri!;
            var spec = Assert.Single(servers, item => new Uri(item.Uri).Host == uri.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.False(request.Headers.Contains("X-Unrelated-Header"));
            if (spec.Id == "pixabay")
            {
                Assert.Equal("house", QueryHelpers.ParseQuery(uri.Query)["q"].ToString());
                upstreamKeys.Add(Assert.Single(QueryHelpers.ParseQuery(uri.Query)["key"])!);
                Assert.False(request.Headers.Contains(spec.Header));
            }
            else
            {
                Assert.Equal(spec.Uri, uri.AbsoluteUri);
                var header = Assert.Single(request.Headers.GetValues(spec.Header));
                Assert.StartsWith(spec.Prefix, header);
                upstreamKeys.Add(header[spec.Prefix.Length..]);
                if (spec.Id == "basisregistratie-adressen-gebouwen")
                    Assert.Equal("epsg:28992", Assert.Single(request.Headers.GetValues("Accept-Crs")));
            }
            return Task.FromResult(JsonResponse(new { ok = true }));
        });
        var overrides = servers.ToDictionary(item => $"Providers:{item.Id}:ApiKey", _ => (string?)"unused-central-key");
        overrides["DomainHeaders:api.bag.kadaster.nl:X-Api-Key"] = "unused-domain-key";
        overrides["DomainQueryStrings:pixabay.com:key"] = "unused-domain-query-key";
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, overrides: overrides, configureServices: services =>
        {
            UseStub(services, "mcp-public-data", provider);
            UseStub(services, "mcp-pixabay", provider);
        });
        var access = await host.Client.GetFromJsonAsync<JsonElement>("/.well-known/streaik-mcp-access");
        Assert.Equal(!headerAuth, access.GetProperty("graphObo").GetBoolean());
        var catalog = await host.Client.GetFromJsonAsync<JsonElement>("/v0.1/servers");
        var remotes = catalog.GetProperty("servers").EnumerateArray().Select(item => item.GetProperty("server"));
        foreach (var spec in servers)
        {
            Assert.Equal("headers", access.GetProperty("providerModes").GetProperty(spec.Path[1..]).GetString());
            Assert.Equal("headers", access.GetProperty("providerModes").GetProperty(spec.Id).GetString());
            var entry = Assert.Single(remotes, item => new Uri(item.GetProperty("remotes")[0].GetProperty("url").GetString()!).AbsolutePath.EndsWith(spec.Path));
            Assert.False(entry.TryGetProperty("_meta", out _));
            var declared = Assert.Single(entry.GetProperty("remotes")[0].GetProperty("headers").EnumerateArray());
            Assert.Equal(spec.Header, declared.GetProperty("name").GetString());
            Assert.True(declared.GetProperty("isSecret").GetBoolean());
            var endpoint = (headerAuth ? "https://localhost" : Base) + spec.Path;
            foreach (var (method, property, count) in new[]
            {
                ("resources/list", "resources", spec.Counts.Item1), ("resources/templates/list", "resourceTemplates", spec.Counts.Item2),
            })
            {
                var listing = await ReadRpc(await host.McpAsync(endpoint, method: method));
                Assert.Equal(count, listing.GetProperty("result").GetProperty(property).GetArrayLength());
            }
            if (spec.Counts.Item3 != 0)
            {
                var prompts = await ReadRpc(await host.McpAsync(endpoint, method: "prompts/list"));
                Assert.Equal(spec.Counts.Item3, prompts.GetProperty("result").GetProperty("prompts").GetArrayLength());
            }

            var calls = provider.Calls;
            async Task<JsonElement> ReadResource(IReadOnlyDictionary<string, string>? headers = null) => await ReadRpc(await host.McpAsync(endpoint,
                method: "resources/read", name: spec.Uri, parameters: new() { ["uri"] = spec.Uri }, headers: headers));

            foreach (var invalid in new IReadOnlyDictionary<string, string>?[] { null, new Dictionary<string, string> { [spec.Header] = "Bearer wrong-format" } })
                Assert.Equal(-32602, (await ReadResource(invalid)).GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(calls, provider.Calls);

            foreach (var key in new[] { "fixture-caller-one", "fixture-caller-two" })
            {
                var read = await ReadResource(new Dictionary<string, string> { [spec.Header] = spec.Prefix + key, ["X-Unrelated-Header"] = "not-for-upstream" });
                Assert.Equal(spec.Uri, read.GetProperty("result").GetProperty("contents")[0].GetProperty("uri").GetString());
                Assert.Equal(key, upstreamKeys[^1]);
                Assert.DoesNotContain(key, read.GetRawText());
            }
            Assert.Equal(calls + 2, provider.Calls);
        }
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
        Assert.Equal(42, migrations.Length);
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
            if (protectedRoute)
            {
                Assert.Equal(Base + canonical, Assert.Single(meta.GetProperty(marker).EnumerateArray()).GetString());
                var hint = meta.GetProperty("io.modelcontextprotocol.registry/publisher-provided").GetProperty("authentication");
                var origin = new Uri(Base).GetLeftPart(UriPartial.Authority);
                Assert.Equal("oauth2", hint.GetProperty("type").GetString());
                Assert.Equal("authorization_code", hint.GetProperty("flow").GetString());
                Assert.Equal(Base + canonical, hint.GetProperty("resource").GetString());
                Assert.Equal(origin + EntraProfiles.ResourceMetadata + prefix + canonical, hint.GetProperty("resourceMetadataUrl").GetString());
                Assert.Equal(origin + EntraProfiles.IssuerMetadata + prefix + "/oauth/" + profile, hint.GetProperty("discoveryUrl").GetString());
            }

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
                    Assert.Equal($"resource_metadata=\"{new Uri(Base).GetLeftPart(UriPartial.Authority)}{metadataPath}\", scope=\"{scope}\"",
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

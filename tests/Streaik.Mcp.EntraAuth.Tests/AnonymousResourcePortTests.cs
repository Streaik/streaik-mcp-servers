using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnonymousResourcePortsPublishTheirCanonicalRoutesAndLists(bool headerAuth)
    {
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, forwardScheme: !headerAuth);
        var origin = headerAuth ? "http://localhost" : Base;
        using var discovery = new HttpRequestMessage(HttpMethod.Get, new Uri(origin + McpDiscovery.Route).PathAndQuery);
        discovery.Headers.Host = new Uri(origin).Authority;
        if (!headerAuth) discovery.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await host.Client.SendAsync(discovery);
        response.EnsureSuccessStatusCode();
        var listing = await response.Content.ReadFromJsonAsync<JsonElement>();
        var servers = listing.GetProperty("servers").EnumerateArray().Select(entry => entry.GetProperty("server")).ToArray();

        foreach (var (name, resources, templates) in new[]
        {
            ("ModelContext-Documentation", 4, 0), ("NederlandWereldwijd", 1, 6), ("ZorgkaartNederland", 1, 10),
            ("TenderNed", 0, 1), ("Zorginzicht", 9, 0),
        })
        {
            var id = name.ToLowerInvariant();
            var endpoint = origin + "/" + id;
            var catalog = McpCatalog.Servers[id];
            var advertised = Assert.Single(servers, server => server.GetProperty("name").GetString()!.EndsWith("/" + name, StringComparison.Ordinal));
            var remote = Assert.Single(advertised.GetProperty("remotes").EnumerateArray());
            Assert.Equal(endpoint, remote.GetProperty("url").GetString());
            Assert.False(remote.TryGetProperty("headers", out _));
            Assert.False(advertised.TryGetProperty("_meta", out _));
            foreach (var field in new[] { "title", "description", "websiteUrl", "version", "icons" })
                Assert.True(JsonElement.DeepEquals(catalog.Server.GetProperty(field), advertised.GetProperty(field)), $"{name}: {field}");

            var discovered = (await ReadRpc(await host.McpAsync(endpoint, method: "server/discover"))).GetProperty("result");
            var info = discovered.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo");
            Assert.Equal(name, info.GetProperty("name").GetString());
            var capabilities = discovered.GetProperty("capabilities");
            Assert.True(capabilities.TryGetProperty("resources", out _));
            Assert.False(capabilities.TryGetProperty("tools", out _));

            await AssertList("resources/list", "resources", "uri", resources);
            await AssertList("resources/templates/list", "resourceTemplates", "uriTemplate", templates);

            async Task AssertList(string method, string property, string key, int count)
            {
                var result = (await ReadRpc(await host.McpAsync(endpoint, method: method))).GetProperty("result");
                var list = result.GetProperty(property);
                Assert.Equal(count, list.GetArrayLength());
                Assert.Equal(Addresses(catalog.Capabilities.GetProperty(property)), Addresses(list));

                string[] Addresses(JsonElement value) => value.EnumerateArray().Select(item => item.GetProperty(key).GetString()!)
                    .Order(StringComparer.Ordinal).ToArray();
            }
        }
    }

    [Fact]
    public async Task AnonymousResourceReadsUseOnlyTheirAdvertisedSourcesAndDoNotForwardCredentials()
    {
        const string origin = "http://localhost";
        const string sitemap = "https://spec.modelcontextprotocol.io/sitemap.xml";
        const string movedSitemap = "https://modelcontextprotocol.io/sitemap.xml";
        const string typings = "https://raw.githubusercontent.com/modelcontextprotocol/typescript-sdk/refs/heads/main/src/types.ts";
        const string movedTypings = "https://raw.githubusercontent.com/modelcontextprotocol/typescript-sdk/refs/heads/v1.x/src/types.ts";
        const string travel = "https://opendata.nederlandwereldwijd.nl/v2/sources/nederlandwereldwijd/infotypes/countries/belgie/traveladvice";
        const string zorgkaart = "https://www.zorgkaartnederland.nl/?zoekterm=Den%20Haag";
        const string tender = "https://www.tenderned.nl/papi/tenderned-rs-tns/v2/publicaties?page=0&size=10";
        const string zorginzicht = "https://www.zorginzicht.nl/openbare-data/open-data-geestelijke-gezondheidszorg";
        const string movedZorginzicht = "https://www.zorginzicht.nl/algemeen/open-data-geestelijke-gezondheidszorg";
        var outbound = new List<string>();
        using var upstream = new ProviderStub((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("X-Api-Key"));
            var url = request.RequestUri!.AbsoluteUri;
            outbound.Add(url);
            return Task.FromResult(url switch
            {
                movedSitemap => Text("<urlset><url><loc>https://modelcontextprotocol.io/</loc></url></urlset>", "text/xml"),
                movedTypings => Text("export type MCP = string;", "text/plain"),
                travel + "?output=json" => JsonResponse(new { country = "Belgium" }),
                zorgkaart => Text("<html><main>Search results</main></html>", "text/html"),
                tender => JsonResponse(new { count = 1 }),
                zorginzicht => new HttpResponseMessage(HttpStatusCode.MovedPermanently)
                    { Headers = { Location = new Uri(movedZorginzicht) } },
                movedZorginzicht => Text("<html><main>Public quality data</main></html>", "text/html"),
                _ => throw new InvalidOperationException($"Unexpected resource request: {url}"),
            });
        });
        await using var host = await Fixture.StartAsync(headerAuth: true,
            configureServices: services => UseStub(services, PublicWebResources.ClientName, upstream));

        foreach (var (id, uri, expected) in new[]
        {
            ("modelcontext-documentation", sitemap, "<urlset>"),
            ("modelcontext-documentation", typings, "export type MCP = string;"),
            ("nederlandwereldwijd", travel + "&output=json", "Belgium"),
            ("zorgkaartnederland", zorgkaart, "Search results"),
            ("tenderned", tender, "count"),
            ("zorginzicht", zorginzicht, "Public quality data"),
        })
        {
            var content = Assert.Single((await Read(id, uri)).GetProperty("result").GetProperty("contents").EnumerateArray());
            Assert.Equal(uri, content.GetProperty("uri").GetString());
            Assert.Contains(expected, content.GetProperty("text").GetString());
        }

        foreach (var unlisted in new[] { "https://www.zorgkaartnederland.nl/not/a/listed/resource", tender })
            Assert.Equal(-32602, (await Read("zorgkaartnederland", unlisted)).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(new[] { movedSitemap, movedTypings, travel + "?output=json", zorgkaart, tender, zorginzicht, movedZorginzicht }, outbound);

        var tools = await ReadRpc(await host.McpAsync(origin + "/zorgkaartnederland"), allowRpcError: true);
        Assert.Equal(-32601, tools.GetProperty("error").GetProperty("code").GetInt32());

        async Task<JsonElement> Read(string id, string uri) => await ReadRpc(await host.McpAsync(origin + "/" + id,
            method: "resources/read", name: uri, parameters: new() { ["uri"] = uri },
            headers: new Dictionary<string, string> { ["Cookie"] = "client=value", ["X-Api-Key"] = "not-for-upstream" }));

        static HttpResponseMessage Text(string content, string type) => new(HttpStatusCode.OK)
            { Content = new StringContent(content, Encoding.UTF8, type) };
    }
}

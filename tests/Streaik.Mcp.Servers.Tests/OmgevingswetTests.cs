using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers.Rijksoverheid;

namespace Streaik.Mcp.Servers.Tests;

public sealed class OmgevingswetTests
{
    private const string Information = OmgevingswetClient.InformationServer;
    private const string Plans = OmgevingswetClient.PlansServer;
    private const string InformationTool = "omgevingsinformatie_search_documents";
    private const string PlansTool = "ruimtelijkeplannen_get_zoning_areas_by_ids";
    private const string Hal = """{"_links":{"next":{"href":"?page=2"}},"_embedded":{"documents":[]}}""";

    [Theory]
    [InlineData(Information, 5, 3, 1, "Rijksoverheid-Omgevingsinformatie")]
    [InlineData(Plans, 8, 37, 19, "Rijksoverheid-RuimtelijkePlannen")]
    public async Task DiscoveryAndCatalogListsAreAvailableWithoutCredentials(string server, int resources, int templates, int tools, string name)
    {
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var discovery = await client.GetFromJsonAsync<JsonElement>(McpDiscovery.Route);
        var entry = Assert.Single(discovery.GetProperty("servers").EnumerateArray(),
            item => item.GetProperty("server").GetProperty("name").GetString()!.EndsWith("/" + name, StringComparison.Ordinal));
        var info = entry.GetProperty("server");
        var remote = info.GetProperty("remotes")[0];
        Assert.EndsWith("/" + server, remote.GetProperty("url").GetString());
        Assert.Equal("X-Api-Key", remote.GetProperty("headers")[0].GetProperty("name").GetString());
        Assert.False(info.TryGetProperty("_meta", out _));

        Assert.Equal(resources, Result(await RpcAsync(client, server, "resources/list")).GetProperty("resources").GetArrayLength());
        Assert.Equal(templates, Result(await RpcAsync(client, server, "resources/templates/list")).GetProperty("resourceTemplates").GetArrayLength());
        var listing = Result(await RpcAsync(client, server, "tools/list")).GetProperty("tools");
        Assert.Equal(tools, listing.GetArrayLength());
        foreach (var tool in listing.EnumerateArray())
        {
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            var fields = tool.GetProperty("inputSchema").GetProperty("properties");
            foreach (var injected in new[] { "services", "sp", "rc", "ct" }) Assert.False(fields.TryGetProperty(injected, out _));
        }
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task GetUsesTheRouteKeyAndPlansCrsAndPreservesHal()
    {
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var document = new Uri(OmgevingswetClient.InformationApi, "documenten/akn_nl_act_test?geldigOp=2026-12-01").AbsoluteUri;
        var plan = new Uri(OmgevingswetClient.PlansApi, "plannen/NL.IMRO.fixture?expand=teksten").AbsoluteUri;
        var resource = Result(await ReadAsync(client, Information, document, "information-key", "epsg:28992")).GetProperty("contents")[0];
        Assert.Equal(document, resource.GetProperty("uri").GetString());
        Assert.Equal("application/hal+json", resource.GetProperty("mimeType").GetString());
        Assert.Equal(Hal, resource.GetProperty("text").GetString());
        Result(await ReadAsync(client, Plans, plan, "plans-key"));
        Result(await ReadAsync(client, Plans, plan, "other-key", "epsg:28992"));
        Assert.Collection(upstream.Requests,
            req => Assert.Equal((HttpMethod.Get, document, "information-key", null), (req.Method, req.Url, req.Key, req.AcceptCrs)),
            req => Assert.Equal((HttpMethod.Get, plan, "plans-key", "epsg:4258"), (req.Method, req.Url, req.Key, req.AcceptCrs)),
            req => Assert.Equal((HttpMethod.Get, plan, "other-key", "epsg:28992"), (req.Method, req.Url, req.Key, req.AcceptCrs)));
    }

    [Fact]
    public async Task PostToolsKeepBodiesQueryEncodingAndSeparateCrsArguments()
    {
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var document = Result(await CallAsync(client, Information, InformationTool,
            new { find = "water", geometrie = new { type = "Point", coordinates = new[] { 155000, 463000 } }, page = 1, size = 40 }, "information-key"));
        Assert.Equal("?page=2", document.GetProperty("structuredContent").GetProperty("_links").GetProperty("next").GetProperty("href").GetString());
        var plan = Result(await CallAsync(client, Plans, PlansTool, new
        {
            planId = "NL.IMRO.fixture", ids = new[] { "id1", "id2" }, bestemmingshoofdgroep = new[] { "water", "natuur" },
            expand = new[] { "geometrie", "teksten" }, page = 1, acceptCrs = "epsg:4258",
        }, "plans-key", "epsg:28992"));
        Assert.True(plan.TryGetProperty("structuredContent", out _), plan.GetRawText());
        Assert.Collection(upstream.Requests, req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.StartsWith(OmgevingswetClient.InformationApi.AbsoluteUri + "documenten/_zoek?page=1&size=40", req.Url);
            Assert.Equal("information-key", req.Key);
            Assert.Equal(OmgevingswetClient.RdNew, req.ContentCrs);
            Assert.Equal("water", req.Body.GetProperty("_find").GetString());
            Assert.Equal(155000, req.Body.GetProperty("geometrie").GetProperty("coordinates")[0].GetInt32());
        }, req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal(OmgevingswetClient.PlansApi.AbsoluteUri +
                "plannen/NL.IMRO.fixture/bestemmingsvlakken?page=1&pageSize=50&bestemmingshoofdgroep=water%2Cnatuur&expand=geometrie&expand=teksten", req.Url);
            Assert.Equal("plans-key", req.Key);
            Assert.Equal("epsg:4258", req.AcceptCrs);
            Assert.Null(req.ContentCrs);
            Assert.Equal("id2", req.Body.GetProperty("ids")[1].GetString());
        });
    }

    [Fact]
    public async Task MissingKeysAndOutOfScopeUrlsNeverReachTheUpstream()
    {
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var missing = Result(await CallAsync(client, Information, InformationTool, new { }));
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.Contains("X-Api-Key", missing.GetRawText());
        var document = new Uri(OmgevingswetClient.InformationApi, "crss").AbsoluteUri;
        var plan = new Uri(OmgevingswetClient.PlansApi, "plannen").AbsoluteUri;
        Assert.True((await ReadAsync(client, Plans, plan)).TryGetProperty("error", out _));
        Assert.True((await ReadAsync(client, Plans, document, "plans-key")).TryGetProperty("error", out _));
        Assert.True((await ReadAsync(client, Plans, plan + "/nested%2Fid", "plans-key")).TryGetProperty("error", out _));
        Assert.True((await ReadAsync(client, Plans, plan, "plans-key", "epsg:4326")).TryGetProperty("error", out _));
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task RedirectsCannotCarryCredentialsAcrossServersOrReplayPost()
    {
        var upstream = new Upstream { RedirectTo = new Uri(OmgevingswetClient.PlansApi, "plannen") };
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var document = new Uri(OmgevingswetClient.InformationApi, "crss").AbsoluteUri;
        Assert.True((await ReadAsync(client, Information, document, "information-key")).TryGetProperty("error", out _));
        var get = Assert.Single(upstream.Requests);
        Assert.Equal(document, get.Url);

        upstream.RedirectTo = new Uri(OmgevingswetClient.InformationApi, "documenten/_zoek?page=2");
        var post = Result(await CallAsync(client, Information, InformationTool, new { }, "information-key"));
        Assert.True(post.GetProperty("isError").GetBoolean());
        Assert.Equal(2, upstream.Requests.Count);
        Assert.Equal(OmgevingswetClient.InformationApi.Host, new Uri(upstream.Requests[1].Url).Host);
    }

    private static async Task<WebApplication> StartAsync(Upstream upstream)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        // Even on a host that allows configured provider keys, these integrations are header-only.
        builder.Configuration[$"Providers:{Information}:ApiKey"] = "not-used";
        builder.Configuration[$"DomainHeaders:{OmgevingswetClient.PlansApi.Host}:X-Api-Key"] = "not-used";
        builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: false);
        builder.Services.AddHttpClient(OmgevingswetClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        var app = builder.Build();
        app.UseCors();
        app.MapStreaikMcp();
        app.MapStreaikMcpDiscovery();
        await app.StartAsync();
        return app;
    }

    private static Task<JsonElement> ReadAsync(HttpClient client, string server, string uri, string? key = null, string? crs = null) =>
        RpcAsync(client, server, "resources/read", uri, new { uri }, key, crs);

    private static Task<JsonElement> CallAsync(HttpClient client, string server, string name, object arguments, string? key = null, string? crs = null) =>
        RpcAsync(client, server, "tools/call", name, new { name, arguments }, key, crs);

    private static async Task<JsonElement> RpcAsync(HttpClient client, string server, string method, string? name = null,
        object? arguments = null, string? key = null, string? crs = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/" + server);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("Mcp-Protocol-Version", McpHosting.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (name is not null) request.Headers.Add("Mcp-Name", name);
        if (key is not null) request.Headers.Add("X-Api-Key", key);
        if (crs is not null) request.Headers.Add("Accept-Crs", crs);
        var parameters = JsonSerializer.SerializeToNode(arguments ?? new { })!.AsObject();
        parameters["_meta"] = JsonSerializer.SerializeToNode(new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/protocolVersion"] = McpHosting.ProtocolVersion,
            ["io.modelcontextprotocol/clientCapabilities"] = new { },
            ["io.modelcontextprotocol/clientInfo"] = new { name = "Omgevingswet tests", version = "1.0.0" },
        });
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        using var response = await client.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {payload}");
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            payload = Assert.Single(payload.Split('\n'), line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        return JsonSerializer.Deserialize<JsonElement>(payload);
    }

    private static JsonElement Result(JsonElement rpc)
    {
        Assert.True(rpc.TryGetProperty("result", out var result), rpc.GetRawText());
        return result;
    }

    private sealed record Request(HttpMethod Method, string Url, string? Key, string? AcceptCrs, string? ContentCrs, JsonElement Body);

    private sealed class Upstream : HttpMessageHandler
    {
        internal List<Request> Requests { get; } = [];
        internal Uri? RedirectTo { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is { } content ? await content.ReadFromJsonAsync<JsonElement>(cancellationToken) : default;
            Requests.Add(new(request.Method, request.RequestUri!.AbsoluteUri, Header("X-Api-Key"), Header("Accept-Crs"), Header("Content-Crs"), body));
            return RedirectTo is null ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Hal, Encoding.UTF8, "application/hal+json") }
                : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = RedirectTo } };

            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? Assert.Single(values) : null;
        }
    }
}

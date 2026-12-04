using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Servers.Tests;

public sealed class PublicDataResourceTests
{
    private const string EpOnline = "ep-online";
    private const string Download = "https://public.ep-online.nl/api/v4/Mutatiebestand/DownloadInfo?fileType=csv";
    private const string PixabayHeader = "X-Pixabay-Api-Key";
    private const string PixabayKey = "fixture-pixabay-key";

    [Theory]
    [InlineData("europeancentralbank", "https://data-api.ecb.europa.eu/service/dataflow?format=jsondata", 0, 3)]
    [InlineData("tweedekamer", "https://gegevensmagazijn.tweedekamer.nl/OData/v4/2.0/Commissie?$orderby=NaamNL desc", 1, 5)]
    [InlineData("stedin-eklok", "https://api.eklok.nl/feed?interpolated=10", 2, 1)]
    [InlineData("centraalbureaustatistiek", "https://datasets.cbs.nl/odata/v1/Datasets?$orderby=Modified desc&$top=1", 0, 8)]
    [InlineData("dienstuitvoeringonderwijs", "https://onderwijsdata.duo.nl/api/3/action/datastore_search?resource_id=0423457d-c69e-4950-a12c-51912fc48faf&q=school&limit=1", 0, 6)]
    [InlineData("luchtmeetnet", "https://api.luchtmeetnet.nl/open_api/stations?page=1", 0, 8)]
    public async Task PublicRoutesListAndReadResourcesWithoutForwardingCallerCredentials(string server, string uri, int resources, int templates)
    {
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var discovery = await client.GetFromJsonAsync<JsonElement>(McpDiscovery.Route);
        var remote = Assert.Single(discovery.GetProperty("servers").EnumerateArray()
            .Select(item => item.GetProperty("server").GetProperty("remotes")[0]),
            item => item.GetProperty("url").GetString()!.EndsWith('/' + server, StringComparison.Ordinal));
        Assert.False(remote.TryGetProperty("headers", out _));
        var listing = await RpcAsync(client, server, "resources/list");
        Assert.Equal(resources, listing.GetProperty("result").GetProperty("resources").GetArrayLength());
        var templateList = await RpcAsync(client, server, "resources/templates/list");
        Assert.Equal(templates, templateList.GetProperty("result").GetProperty("resourceTemplates").GetArrayLength());
        var read = await RpcAsync(client, server, "resources/read", uri);
        Assert.Equal("{}", read.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString());
        var withHeader = await RpcAsync(client, server, "resources/read", uri, "unrelated-key");
        Assert.True(withHeader.TryGetProperty("result", out _), withHeader.ToString());
        Assert.Equal(2, upstream.Calls.Count);
        Assert.All(upstream.Calls, call => Assert.Equal((HttpMethod.Get, new Uri(uri).AbsoluteUri, null), call));
    }

    [Fact]
    public async Task EpOnlineRequiresRawRequestKeyAndDoesNotForwardItOutsideTheApi()
    {
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var prompts = await RpcAsync(client, EpOnline, "prompts/list");
        Assert.Equal(4, prompts.GetProperty("result").GetProperty("prompts").GetArrayLength());

        foreach (var (uri, key) in new[] { (Download, (string?)null), (Download, "Bearer wrong-format"), ("https://public.ep-online.nl/outside-api", "caller-key") })
        {
            var rejected = await RpcAsync(client, EpOnline, "resources/read", uri, key);
            Assert.Equal(-32602, rejected.GetProperty("error").GetProperty("code").GetInt32());
        }
        Assert.Empty(upstream.Calls);

        var read = await RpcAsync(client, EpOnline, "resources/read", Download, "caller-key");
        Assert.True(read.TryGetProperty("result", out _), read.ToString());
        Assert.Equal((HttpMethod.Get, Download, "caller-key"), Assert.Single(upstream.Calls));

        upstream.RedirectTo = new Uri("https://api.eklok.nl/feed");
        var redirect = await RpcAsync(client, EpOnline, "resources/read", Download, "another-key");
        Assert.True(redirect.TryGetProperty("error", out _), redirect.ToString());
        Assert.Equal(2, upstream.Calls.Count);
        Assert.Equal((HttpMethod.Get, Download, "another-key"), upstream.Calls[1]);
    }

    [Fact]
    public async Task PdokPreservesTheBinaryWmsResponse()
    {
        const string uri = "https://service.pdok.nl/lv/bag/wms/v2_0?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&LAYERS=pand&STYLES=&CRS=EPSG:28992&BBOX=100000,400000,100100,400100&WIDTH=128&HEIGHT=128&FORMAT=image/png";
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10];
        var upstream = new Upstream
        {
            Content = () => new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } },
        };
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        var templates = await RpcAsync(client, "pdok", "resources/templates/list");
        Assert.Equal(6, templates.GetProperty("result").GetProperty("resourceTemplates").GetArrayLength());
        var result = await RpcAsync(client, "pdok", "resources/read", uri, "unrelated-key");
        var resource = result.GetProperty("result").GetProperty("contents")[0];
        Assert.Equal(uri, resource.GetProperty("uri").GetString());
        Assert.Equal("image/png", resource.GetProperty("mimeType").GetString());
        Assert.Equal(png, resource.GetProperty("blob").GetBytesFromBase64());
        Assert.Equal((HttpMethod.Get, new Uri(uri).AbsoluteUri, null), Assert.Single(upstream.Calls));
    }

    [Fact]
    public async Task PixabayRejectsCallerQueryKeysAndOffApiTargetsAndDoesNotFollowRedirectsOrEchoSecrets()
    {
        const string uri = "https://pixabay.com/api/videos/?q=canal%20house&page=2";
        var upstream = new Upstream();
        await using var app = await StartAsync(upstream);
        using var client = app.GetTestClient();
        foreach (var target in new[] { uri + "&%6Bey=do-not-forward", uri + ";KEY=do-not-forward", uri + "&extra=" + PixabayKey,
            "https://pixabay.com/api/unlisted/", "https://api.pexels.com/v1/curated" })
        {
            var rejected = await RpcAsync(client, "pixabay", "resources/read", target, PixabayKey, PixabayHeader);
            Assert.Equal(-32602, rejected.GetProperty("error").GetProperty("code").GetInt32());
            Assert.DoesNotContain("do-not-forward", rejected.GetRawText());
            Assert.DoesNotContain(PixabayKey, rejected.GetRawText());
        }
        Assert.Empty(upstream.Calls);

        var result = await RpcAsync(client, "pixabay", "resources/read", uri, PixabayKey, PixabayHeader);
        Assert.Equal(uri, result.GetProperty("result").GetProperty("contents")[0].GetProperty("uri").GetString());
        Assert.DoesNotContain(PixabayKey, result.GetRawText());
        Assert.Equal((HttpMethod.Get, uri + "&key=" + PixabayKey, null), Assert.Single(upstream.Calls));
        Assert.False(upstream.LastHadPixabayHeader);

        upstream.RedirectTo = new Uri("https://pixabay.com/api/");
        var redirect = await RpcAsync(client, "pixabay", "resources/read", uri, PixabayKey, PixabayHeader);
        Assert.True(redirect.TryGetProperty("error", out _), redirect.GetRawText());
        Assert.Equal(2, upstream.Calls.Count);
        Assert.DoesNotContain(PixabayKey, redirect.GetRawText());

        upstream.RedirectTo = null;
        upstream.Content = () => new StringContent("{\"next\":\"https://pixabay.com/api/?key=\\u0066ixture-pixabay-key\"}", Encoding.UTF8, "application/json");
        var echo = await RpcAsync(client, "pixabay", "resources/read", uri, PixabayKey, PixabayHeader);
        Assert.True(echo.TryGetProperty("error", out _), echo.GetRawText());
        Assert.DoesNotContain("ixture-pixabay-key", echo.GetRawText());
        Assert.Equal(3, upstream.Calls.Count);
    }

    private static async Task<WebApplication> StartAsync(Upstream upstream)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration[$"Providers:{EpOnline}:ApiKey"] = "unused-central-key";
        builder.Configuration["DomainHeaders:public.ep-online.nl:Authorization"] = "unused-domain-key";
        builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: false);
        builder.Services.AddHttpClient(PublicDataResources.ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        builder.Services.AddHttpClient(PublicDataResources.PixabayClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        var app = builder.Build();
        app.UseCors();
        app.MapStreaikMcp();
        app.MapStreaikMcpDiscovery();
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> RpcAsync(HttpClient client, string server, string method, string? uri = null, string? key = null,
        string header = "Authorization")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/" + server);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("Mcp-Protocol-Version", McpHosting.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (uri is not null) request.Headers.Add("Mcp-Name", uri);
        if (key is not null) request.Headers.TryAddWithoutValidation(header, key);
        request.Content = JsonContent.Create(new
        {
            jsonrpc = "2.0", id = 1, method,
            @params = new { uri, _meta = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"] = McpHosting.ProtocolVersion,
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
                ["io.modelcontextprotocol/clientInfo"] = new { name = "Public data tests", version = "1.0.0" },
            } },
        });
        using var response = await client.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {payload}");
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            payload = Assert.Single(payload.Split('\n'), line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        return JsonSerializer.Deserialize<JsonElement>(payload);
    }

    private sealed class Upstream : HttpMessageHandler
    {
        internal List<(HttpMethod Method, string Uri, string? Key)> Calls { get; } = [];
        internal Uri? RedirectTo { get; set; }
        internal Func<HttpContent> Content { get; set; } = () => new StringContent("{}", Encoding.UTF8, "application/json");
        internal bool LastHadPixabayHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Authorization", out var values) ? Assert.Single(values) : null));
            LastHadPixabayHeader = request.Headers.Contains(PixabayHeader);
            return Task.FromResult(RedirectTo is null
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = Content() }
                : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = RedirectTo } });
        }
    }
}

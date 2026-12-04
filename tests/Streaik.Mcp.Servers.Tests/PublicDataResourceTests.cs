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

    [Theory]
    [InlineData("europeancentralbank", "https://data-api.ecb.europa.eu/service/dataflow?format=jsondata", 0, 3)]
    [InlineData("tweedekamer", "https://gegevensmagazijn.tweedekamer.nl/OData/v4/2.0/Commissie?$orderby=NaamNL desc", 1, 5)]
    [InlineData("stedin-eklok", "https://api.eklok.nl/feed?interpolated=10", 2, 1)]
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

    private static async Task<WebApplication> StartAsync(Upstream upstream)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration[$"Providers:{EpOnline}:ApiKey"] = "unused-central-key";
        builder.Configuration["DomainHeaders:public.ep-online.nl:Authorization"] = "unused-domain-key";
        builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: false);
        builder.Services.AddHttpClient(PublicDataResources.ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        var app = builder.Build();
        app.UseCors();
        app.MapStreaikMcp();
        app.MapStreaikMcpDiscovery();
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> RpcAsync(HttpClient client, string server, string method, string? uri = null, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/" + server);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("Mcp-Protocol-Version", McpHosting.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (uri is not null) request.Headers.Add("Mcp-Name", uri);
        if (key is not null) request.Headers.TryAddWithoutValidation("Authorization", key);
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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Authorization", out var values) ? Assert.Single(values) : null));
            return Task.FromResult(RedirectTo is null
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = RedirectTo } });
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string ClosedXml = Base + "/github-closedxml";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AiHappeyPortDiscoveryPreservesNamesAndAuthBoundaries(bool headerAuth)
    {
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, forwardScheme: !headerAuth);
        var origin = headerAuth ? "http://localhost" : Base;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin + "/v0.1/servers").PathAndQuery);
        request.Headers.Host = new Uri(origin).Authority;
        if (!headerAuth) request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var listing = await response.Content.ReadFromJsonAsync<JsonElement>();
        var servers = listing.GetProperty("servers").EnumerateArray().Select(entry => entry.GetProperty("server")).ToArray();
        string MatchUrl(JsonElement server) => Assert.Single(server.GetProperty("remotes").EnumerateArray()).GetProperty("url").GetString()!;

        foreach (var (name, path, count) in new[] { ("AgentTools", "/agenttools", 4), ("HTTP", "/http", 3), ("Calcasa", "/calcasa", 3) })
        {
            var endpoint = origin + path;
            var entry = Assert.Single(servers, server => MatchUrl(server) == endpoint);
            Assert.EndsWith("/" + name, entry.GetProperty("name").GetString());
            Assert.False(entry.GetProperty("remotes")[0].TryGetProperty("headers", out _));
            Assert.False(entry.TryGetProperty("_meta", out _));
            var tools = (await ReadRpc(await host.McpAsync(endpoint))).GetProperty("result").GetProperty("tools");
            Assert.Equal(count, tools.GetArrayLength());
        }

        var closedXmlEndpoint = origin + "/github-closedxml";
        using var denied = await host.McpAsync(closedXmlEndpoint);
        Assert.Equal(headerAuth ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized, denied.StatusCode);
        if (headerAuth) Assert.DoesNotContain(servers, entry => MatchUrl(entry) == closedXmlEndpoint);
        else
        {
            var entry = Assert.Single(servers, server => MatchUrl(server) == closedXmlEndpoint);
            Assert.EndsWith("/GitHub-ClosedXML", entry.GetProperty("name").GetString());
            Assert.Equal(closedXmlEndpoint, entry.GetProperty("_meta").GetProperty("net.streaik/entra-protected-remotes")[0].GetString());
            Assert.Equal("Bearer {access_token}", entry.GetProperty("remotes")[0].GetProperty("headers")[0].GetProperty("value").GetString());
            Assert.NotEmpty(denied.Headers.WwwAuthenticate);
        }
    }

    [Fact]
    public async Task AiHappeyPortAgentToolsReturnTextAndResumeAnAnonymousForm()
    {
        const string endpoint = "http://localhost/agenttools";
        await using var host = await Fixture.StartAsync(headerAuth: true);
        var tools = (await ReadRpc(await host.McpAsync(endpoint))).GetProperty("result").GetProperty("tools");
        Assert.Equal(new[] { "agent_followup_question", "agent_pause", "agent_task_finished", "agent_think" }, ToolNames(tools));
        Assert.Equal("draft", ToolText(await CallPort(host, endpoint, "agent_think", new { thought = "draft" })));
        Assert.Equal("Paused for 0 seconds", ToolText(await CallPort(host, endpoint, "agent_pause", new { duration_seconds = 0 })));
        Assert.Equal("done", ToolText(await CallPort(host, endpoint, "agent_task_finished", new { comment = "done" })));

        const string tool = "agent_followup_question";
        var args = new { question = "Which choice?", options = new[] { " A ", "", "B", "A" } };
        var plain = await CallPort(host, endpoint, tool, args);
        var fallback = plain.GetProperty("structuredContent");
        Assert.Equal("input-required", fallback.GetProperty("action").GetString());
        Assert.Equal(new[] { "A", "B" }, fallback.GetProperty("options").EnumerateArray().Select(value => value.GetString()).ToArray());

        var call = Tool(tool, args);
        async Task<JsonElement> Run() => (await ReadRpc(await host.McpAsync(endpoint,
            method: "tools/call", name: tool, parameters: call, clientCapabilities: ReviewCapabilities))).GetProperty("result");
        var pending = await Run();
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(call, pending, "accept", new { selection = "unlisted" });
        Assert.True((await Run()).GetProperty("isError").GetBoolean());
        ResumeReview(call, pending, "decline", new { });
        Assert.Equal("decline", (await Run()).GetProperty("structuredContent").GetProperty("action").GetString());
        ResumeReview(call, pending, "accept", new { selection = "B" });
        var accepted = (await Run()).GetProperty("structuredContent");
        Assert.Equal("accept", accepted.GetProperty("action").GetString());
        Assert.Equal("B", accepted.GetProperty("content").GetProperty("selection").GetString());
    }

    [Fact]
    public async Task AiHappeyPortHttpAndCalcasaBoundEgressAndPreserveTheirCapabilities()
    {
        const string endpoint = "http://localhost/http";
        const string calcasa = "http://localhost/calcasa";
        const string research = "https://calcasa.nl/onderzoek/";
        const string legacyPdf = "https://calcasa.nl/files/Calcasa_WOX_2025K2.pdf";
        const string post = "https://public.example.test/submit";
        const string redirect = "https://public.example.test/redirect";
        using var upstream = new ProviderStub(async (request, ct) =>
        {
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("X-Unrelated-Header"));
            if (request.Method == HttpMethod.Post)
            {
                if (request.RequestUri!.AbsoluteUri == redirect)
                    return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(post) } };
                Assert.Equal(post, request.RequestUri.AbsoluteUri);
                Assert.Equal("explicit", request.Headers.Authorization?.Parameter);
                Assert.Equal("{}", await request.Content!.ReadAsStringAsync(ct));
                return JsonResponse(new { ok = true });
            }
            Assert.Null(request.Headers.Authorization);
            if (request.RequestUri!.AbsoluteUri == legacyPdf)
                return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(research) } };
            Assert.Equal(research, request.RequestUri.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><main><a href='/files/report.pdf'>Report</a></main></html>", Encoding.UTF8, "text/html"),
            };
        });
        await using var host = await Fixture.StartAsync(headerAuth: true,
            overrides: new() { ["Mcp:Http:PostAllowedUrls:0"] = post, ["Mcp:Http:PostAllowedUrls:1"] = redirect },
            configureServices: services => UseStub(services, PublicWebResources.ClientName, upstream));
        var tools = (await ReadRpc(await host.McpAsync(endpoint))).GetProperty("result").GetProperty("tools");
        Assert.Equal(new[] { "http_fetch_html", "http_fetch_url", "http_post_url" }, ToolNames(tools));
        var headerInput = new Dictionary<string, string> { ["Cookie"] = "ignored=yes", ["X-Unrelated-Header"] = "ignored" };
        var url = research;
        var raw = await CallPort(host, endpoint, "http_fetch_html", new { url }, headers: headerInput);
        Assert.Contains("<main>", raw.GetProperty("content")[0].GetProperty("resource").GetProperty("text").GetString());
        Assert.Equal("/files/report.pdf", ToolText(await CallPort(host, endpoint, "http_fetch_html", new { url, cssSelector = "main a", attribute = "href", maxMatches = 1 })));
        var decoded = await CallPort(host, endpoint, "http_fetch_url", new { url });
        Assert.Contains("Report", decoded.GetProperty("content")[0].GetProperty("resource").GetProperty("text").GetString());

        var calcasaTools = (await ReadRpc(await host.McpAsync(calcasa))).GetProperty("result").GetProperty("tools");
        Assert.Equal(ToolNames(tools), ToolNames(calcasaTools));
        var resources = (await ReadRpc(await host.McpAsync(calcasa, method: "resources/list"))).GetProperty("result").GetProperty("resources");
        Assert.Equal(4, resources.GetArrayLength());
        Assert.Contains(resources.EnumerateArray(), item => item.GetProperty("uri").GetString() == research);
        var prompts = (await ReadRpc(await host.McpAsync(calcasa, method: "prompts/list"))).GetProperty("result").GetProperty("prompts");
        Assert.Equal(3, prompts.GetArrayLength());
        var read = (await ReadRpc(await host.McpAsync(calcasa, method: "resources/read", name: url, parameters: new() { ["uri"] = url }))).GetProperty("result");
        Assert.Contains("Report", read.GetProperty("contents")[0].GetProperty("text").GetString());
        var redirectedPdf = await ReadRpc(await host.McpAsync(calcasa, method: "resources/read", name: legacyPdf,
            parameters: new() { ["uri"] = legacyPdf }));
        Assert.Equal(-32002, redirectedPdf.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("no longer returns a PDF", redirectedPdf.GetProperty("error").GetProperty("message").GetString());

        var before = upstream.Calls;
        foreach (var invalid in new[] { "https://127.0.0.1/", "https://contoso.sharepoint.com/Documents/private.xlsx", "http://public.example.test/" })
            Assert.True((await CallPort(host, endpoint, "http_fetch_url", new { url = invalid })).GetProperty("isError").GetBoolean());
        Assert.True((await CallPort(host, endpoint, "http_post_url", new { url = post + "?other=1" })).GetProperty("isError").GetBoolean());
        Assert.True((await CallPort(host, endpoint, "http_post_url", new { url = post, headers = "{\"Host\":\"other.example.test\"}" })).GetProperty("isError").GetBoolean());
        Assert.Equal(before, upstream.Calls);

        Assert.True((await CallPort(host, endpoint, "http_post_url", new { url = redirect })).GetProperty("isError").GetBoolean());
        Assert.Equal(before + 1, upstream.Calls);
        Assert.Contains("\"ok\": true", ToolText(await CallPort(host, endpoint, "http_post_url",
            new { url = post, body = "{}", headers = "{\"Authorization\":\"Bearer explicit\"}" }, headers: headerInput)));
        Assert.Equal(before + 2, upstream.Calls);
    }

    [Fact]
    public async Task AiHappeyPortClosedXmlEditsAndExportsDelegatedWorkbooks()
    {
        using var files = new OfficeGraphFiles();
        await using var host = await StartOfficeHost(files);
        var token = await GraphToken(host, ClosedXml);
        var tools = (await ReadRpc(await host.McpAsync(ClosedXml, token))).GetProperty("result").GetProperty("tools");
        Assert.Equal(new[] { "closedxml_add_sheet", "closedxml_get_cell", "closedxml_list_sheets", "closedxml_new_workbook",
            "closedxml_set_cell", "closedxml_sum_range", "closedxml_to_csv" }, ToolNames(tools));
        const string sheetName = "Inputs";
        var fileUrl = OfficeResultLink(await GraphCall(host, ClosedXml, token, "closedxml_new_workbook",
            new { fileName = "Budget", sheetName, values = new Dictionary<string, string> { ["A1"] = "3" } }));
        Assert.Equal(OfficeGraphFiles.Url("Budget.xlsx"), fileUrl);
        Assert.Equal("https://graph.microsoft.com/User.Read https://graph.microsoft.com/Sites.ReadWrite.All", host.Entra.LastForm["scope"].ToString());
        OfficeResultLink(await GraphCall(host, ClosedXml, token, "closedxml_add_sheet", new { fileUrl, newSheetName = "Totals" }));
        var listed = await GraphCall(host, ClosedXml, token, "closedxml_list_sheets", new { fileUrl });
        Assert.Equal(new[] { "Inputs", "Totals" }, listed.GetProperty("structuredContent").GetProperty("sheetNames")
            .EnumerateArray().Select(sheet => sheet.GetString()).ToArray());

        var change = new { fileUrl, sheetName, cellAddress = "A2", value = "", operation = "formula", formula = "1+3",
            formatting = new { font = new { bold = true } } };
        OfficeResultLink(await GraphCall(host, ClosedXml, token, "closedxml_set_cell", change));
        using (var workbook = new XLWorkbook(files.Open("Budget.xlsx")))
        {
            var cell = workbook.Worksheet(sheetName).Cell("A2");
            Assert.Equal("1+3", cell.FormulaA1);
            Assert.True(cell.Style.Font.Bold);
        }
        var cells = await GraphCall(host, ClosedXml, token, "closedxml_get_cell",
            new { fileUrl, sheetName, cellAddress = "A1", endCellAddress = "A2" });
        Assert.Equal(2, cells.GetProperty("structuredContent").GetProperty("cells").GetArrayLength());
        var sum = await GraphCall(host, ClosedXml, token, "closedxml_sum_range", new { fileUrl, sheetName, rangeAddress = "A1:A2" });
        Assert.Equal(7, sum.GetProperty("structuredContent").GetProperty("result").GetDouble());
        Assert.Equal(OfficeGraphFiles.Url("Budget_Inputs.csv"), OfficeResultLink(
            await GraphCall(host, ClosedXml, token, "closedxml_to_csv", new { fileUrl, sheetName, csvFileName = (string?)null })));

        files.ForceWriteStatus = HttpStatusCode.PreconditionFailed;
        var conflict = await GraphCall(host, ClosedXml, token, "closedxml_set_cell", change);
        Assert.True(conflict.GetProperty("isError").GetBoolean());
        Assert.Contains("HTTP 412", conflict.GetRawText());
        Assert.Equal(5, files.Writes); // The rejected conditional update was not retried.
    }

    private static string?[] ToolNames(JsonElement tools) => tools.EnumerateArray()
        .Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal).ToArray();

    private static string? ToolText(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString();

    private static async Task<JsonElement> CallPort(Fixture host, string endpoint, string name, object args,
        IReadOnlyDictionary<string, string>? headers = null) =>
        (await ReadRpc(await host.McpAsync(endpoint, method: "tools/call", name: name, parameters: Tool(name, args), headers: headers))).GetProperty("result");
}

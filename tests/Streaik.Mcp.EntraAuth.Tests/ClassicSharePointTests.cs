using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string ClassicPages = Base + "/sharepoint-pages";
    private const string ClassicRest = Base + "/sharepoint-rest";
    private const string ClassicSite = "https://contoso.sharepoint.com/sites/project";

    private static Task<Fixture> StartClassicAsync(HttpMessageHandler handler) => Fixture.StartAsync(
        overrides: new() { ["Mcp:OAuth:Profiles:default:SharePointTenantName"] = "contoso" }, sharePointRest: handler);

    [Fact]
    public async Task TemplatesListAndReadThroughTheClassicTenantOnly()
    {
        using var classic = new ToolGraphStub(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        await using var host = await StartClassicAsync(classic);
        var token = await GraphToken(host, ClassicRest);
        var list = (await ReadRpc(await host.McpAsync(ClassicRest, token, "resources/templates/list"))).GetProperty("result");
        var templates = list.GetProperty("resourceTemplates").EnumerateArray().ToArray();
        Assert.Equal(16, templates.Length);
        Assert.Equal(2, templates.Count(t => t.GetProperty("uriTemplate").GetString()!.EndsWith("/_api/web/lists", StringComparison.Ordinal)));
        var prompts = (await ReadRpc(await host.McpAsync(ClassicRest, token, "prompts/list"))).GetProperty("result").GetProperty("prompts");
        Assert.Equal("list-items-with-unique-permissions", prompts[0].GetProperty("name").GetString());

        async Task<JsonElement> Read(string uri) => await ReadRpc(await host.McpAsync(ClassicRest, token, "resources/read", uri,
            new() { ["uri"] = uri }));

        Assert.True((await Read("https://other.sharepoint.com/sites/project/_api/web")).TryGetProperty("error", out _));
        Assert.True((await Read(ClassicSite + "/_api/web/lists?$select=Title")).TryGetProperty("error", out _));
        Assert.Empty(classic.Calls);
        var file = ClassicSite + "/_api/web/getfilebyserverrelativeurl('/sites/project/Shared%20Documents/report.pdf')/$value";
        var content = (await Read(file)).GetProperty("result").GetProperty("contents")[0];
        Assert.Equal("AQID", content.GetProperty("blob").GetString());
        Assert.Equal(file, content.GetProperty("uri").GetString());
        Assert.Equal(new Uri(file), Assert.Single(classic.Calls).Uri);
        Assert.Equal("https://contoso.sharepoint.com/.default", host.Entra.LastForm["scope"].ToString());
        Assert.Equal(0, host.Graph.Calls);

        var unlisted = ClassicSite + "/Shared%20Documents/report.pdf";
        var result = (await Read(unlisted)).GetProperty("result").GetProperty("contents")[0];
        Assert.Equal(unlisted, result.GetProperty("uri").GetString());
        Assert.Equal("AQID", result.GetProperty("blob").GetString());
        Assert.Equal("/sites/project/_api/web/GetFileByServerRelativePath(decodedurl=@file)/$value", classic.Calls.Last().Uri.AbsolutePath);
        Assert.Equal("downstream-token", classic.Calls.Last().Bearer);
    }

    [Fact]
    public async Task ClassicPageWriteUsesReviewedParametersOrTheOriginalArguments()
    {
        using var classic = new ToolGraphStub(_ => GraphJson(new { value = new[] { new { HasException = false } } }));
        await using var host = await StartClassicAsync(classic);
        var token = await GraphToken(host, ClassicPages);
        const string name = "sharepoint_set_page_promoted_state";
        var original = new { siteUrl = ClassicSite, pageItemId = 7, promotedState = "NewsPost", sitePagesTitle = "Site Pages" };
        var args = Tool(name, original);
        var pending = await CallReviewedAsync(host, ClassicPages, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, ClassicPages, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(classic.Calls);

        ResumeReview(args, pending, "accept", new { siteUrl = ClassicSite, pageItemId = 8, promotedState = "NormalPage", sitePagesTitle = "Actual Pages" });
        Assert.Equal("Actual Pages", (await CallReviewedAsync(host, ClassicPages, token, name, args)).GetProperty("structuredContent").GetProperty("listTitle").GetString());
        Assert.Equal(2, (await GraphCall(host, ClassicPages, token, name, original)).GetProperty("structuredContent").GetProperty("promotedState").GetInt32());
        var calls = classic.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Contains("items(8)/ValidateUpdateListItem()", calls[0].Uri.AbsolutePath);
        Assert.Contains("items(7)/ValidateUpdateListItem()", calls[1].Uri.AbsolutePath);
        Assert.All(calls, call => Assert.Equal("POST", call.Method));
    }

    [Fact]
    public async Task ClassicAttachmentRecycleRequiresExactConfirmationOnlyForFormClients()
    {
        using var classic = new ToolGraphStub(call => call.Method == "GET"
            ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([42]) }
            : GraphJson(new { value = "ok" }));
        await using var host = await StartClassicAsync(classic);
        var token = await GraphToken(host, ClassicRest);
        const string name = "sharepoint_copy_file_to_list_item_attachment";
        const string file = "/personal/user/Documents/report.pdf";
        var original = new
        {
            sourceSiteUrl = "https://contoso-my.sharepoint.com/personal/user", sourceFileServerRelativeUrl = file,
            targetSiteUrl = ClassicSite, targetListTitle = "Documents", targetItemId = 23, deleteSourceAfterCopy = true,
        };
        var args = Tool(name, original);
        var pending = await CallReviewedAsync(host, ClassicRest, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        object Review(string confirmation) => new
        {
            original.sourceSiteUrl, original.sourceFileServerRelativeUrl, original.targetSiteUrl, original.targetListTitle,
            original.targetItemId, original.deleteSourceAfterCopy, confirmation,
        };
        ResumeReview(args, pending, "accept", Review("wrong"));
        Assert.True((await CallReviewedAsync(host, ClassicRest, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(classic.Calls);
        ResumeReview(args, pending, "accept", Review(file));
        Assert.True((await CallReviewedAsync(host, ClassicRest, token, name, args)).GetProperty("structuredContent").GetProperty("sourceRecycled").GetBoolean());
        Assert.True((await GraphCall(host, ClassicRest, token, name, original)).GetProperty("structuredContent").GetProperty("sourceRecycled").GetBoolean());
        var calls = classic.Calls.ToArray();
        Assert.Equal(6, calls.Length);
        for (var i = 0; i < calls.Length; i += 3)
        {
            Assert.Equal("contoso-my.sharepoint.com", calls[i].Uri.Host);
            Assert.Equal("GET", calls[i].Method);
            Assert.Contains("/AttachmentFiles/add", calls[i + 1].Uri.AbsolutePath);
            Assert.Contains("/recycle()", calls[i + 2].Uri.AbsolutePath);
        }
        Assert.Equal("https://contoso.sharepoint.com/.default", host.Entra.LastForm["scope"].ToString());
    }
}

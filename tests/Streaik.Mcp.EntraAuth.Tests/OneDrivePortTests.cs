using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string Canvas = Base + "/onedrive-canvas";
    private const string HtmlCanvas = Base + "/onedrive-htmlcanvas";
    private const string OpenSkills = Base + "/onedrive-skills";
    private const string OneDriveIcon = "https://www.aaudxp-cms.aau.dk/media/3sglfyu0/onedrive.png?width=960";
    private const string MarkdownReference = "https://www.markdownguide.org/basic-syntax";
    private const string HtmlReference = "https://developer.mozilla.org/en-US/docs/Web/HTML";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneDrivePortsAppearInDiscoveryOnlyWithEntra(bool headerAuth)
    {
        await using var host = await Fixture.StartAsync(headerAuth: headerAuth, forwardScheme: !headerAuth);
        var origin = headerAuth ? "http://localhost" : Base;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin + McpDiscovery.Route).PathAndQuery);
        request.Headers.Host = new Uri(origin).Authority;
        if (!headerAuth) request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var listing = await response.Content.ReadFromJsonAsync<JsonElement>();
        var entries = listing.GetProperty("servers").EnumerateArray().Select(entry => entry.GetProperty("server")).ToArray();
        foreach (var (path, name) in new[] { ("/onedrive-canvas", "OneDrive-Canvas"), ("/onedrive-htmlcanvas", "OneDrive-HTMLCanvas"), ("/onedrive-skills", "OneDrive-Skills") })
        {
            var matches = entries.Where(server => server.GetProperty("name").GetString()!.EndsWith("/" + name, StringComparison.Ordinal));
            var endpoint = origin + path;
            using var denied = await host.McpAsync(endpoint);
            Assert.Equal(headerAuth ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized, denied.StatusCode);
            if (headerAuth) { Assert.Empty(matches); continue; }
            var entry = Assert.Single(matches);
            Assert.Equal("1.0.0", entry.GetProperty("version").GetString());
            Assert.Equal(OneDriveIcon, entry.GetProperty("icons")[0].GetProperty("src").GetString());
            Assert.Equal(endpoint, entry.GetProperty("remotes")[0].GetProperty("url").GetString());
            Assert.Equal(endpoint, entry.GetProperty("_meta").GetProperty("net.streaik/entra-protected-remotes")[0].GetString());
            Assert.NotEmpty(denied.Headers.WwwAuthenticate);
        }
    }

    [Fact]
    public async Task OneDrivePortsPublishLegacyToolSchemasAndResources()
    {
        using var publicWeb = new ProviderStub((request, _) =>
        {
            Assert.Contains(request.RequestUri!.AbsoluteUri, new[] { MarkdownReference, HtmlReference });
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Reference content") });
        });
        await using var host = await Fixture.StartAsync(configureServices: services => UseStub(services, PublicWebResources.ClientName, publicWeb));
        var canvasToken = await GraphToken(host, Canvas);
        var htmlToken = await GraphToken(host, HtmlCanvas);
        var skillsToken = await GraphToken(host, OpenSkills);
        using var denied = await host.McpAsync(OpenSkills, canvasToken);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        await Check(Canvas, canvasToken, "onedrive_canvas_", [
            ("read", "path,view_range,driveId", "path", "Read Canvas", true, false),
            ("create", "path,file_text,driveId", "path,file_text", "Create Canvas", false, true),
            ("insert", "path,insert_line,insert_text,driveId", "path,insert_line,insert_text", "Insert Canvas line", false, true),
            ("replace", "path,old_str,new_str,driveId", "path,old_str,new_str", "Replace Canvas text", false, true),
        ]);
        await Check(HtmlCanvas, htmlToken, "onedrive_html_", [
            ("read", "path,driveId", "path", "Read HTML Canvas", true, false),
            ("create", "path,html,driveId", "path,html", "Create HTML Canvas", false, true),
            ("set_inner", "path,selector,html,driveId", "path,selector,html", "Set HTML element content", false, true),
            ("replace_element", "path,selector,replacement_html,driveId", "path,selector,replacement_html", "Replace HTML element", false, true),
            ("clear_element", "path,selector,driveId", "path,selector", "Clear HTML element", false, true),
            ("copy", "sourceLink,filename,destinationFolder", "sourceLink,filename,destinationFolder", "Copy HTML Canvas (by URL)", false, false),
            ("add_image_base64", "imageFileUrl,htmlFileUrl,variableName", "imageFileUrl,htmlFileUrl,variableName", "Add image into HTML template", false, true),
        ]);
        await Check(OpenSkills, skillsToken, "onedrive_openskills_", [
            ("list", "", "", "List OneDrive OpenSkills", true, false),
            ("read", "skillName", "skillName", "Read OneDrive OpenSkills SKILL.md", true, false),
            ("read_file", "skillName,relativePath", "skillName,relativePath", "Read OneDrive OpenSkills file", true, false),
        ]);
        var alias = Base + "/onedrive-html-canvas";
        var aliasToken = await GraphToken(host, alias);
        Assert.Equal(7, (await Rpc(alias, aliasToken, "tools/list")).GetProperty("tools").GetArrayLength());
        foreach (var (endpoint, token, uri, name) in new[]
        {
            (Canvas, canvasToken, MarkdownReference, "markdown-basic-syntax"),
            (HtmlCanvas, htmlToken, HtmlReference, "html-hypertext-markup-language"),
        })
        {
            var resource = Assert.Single((await Rpc(endpoint, token, "resources/list")).GetProperty("resources").EnumerateArray());
            Assert.Equal(uri, resource.GetProperty("uri").GetString());
            Assert.Equal(name, resource.GetProperty("name").GetString());
            Assert.Equal("text/plain", resource.GetProperty("mimeType").GetString());
            Assert.Equal("assistant", resource.GetProperty("annotations").GetProperty("audience")[0].GetString());
            var read = await Rpc(endpoint, token, "resources/read", uri, new() { ["uri"] = uri });
            var content = Assert.Single(read.GetProperty("contents").EnumerateArray());
            Assert.Equal(uri, content.GetProperty("uri").GetString());
            Assert.Equal("Reference content", content.GetProperty("text").GetString());
        }
        Assert.Empty((await Rpc(OpenSkills, skillsToken, "resources/list")).GetProperty("resources").EnumerateArray());

        async Task<JsonElement> Rpc(string endpoint, string token, string method, string? name = null, Dictionary<string, object>? args = null) =>
            (await ReadRpc(await host.McpAsync(endpoint, token, method, name, args))).GetProperty("result");
        async Task Check(string endpoint, string token, string prefix,
            (string Name, string Properties, string Required, string Title, bool ReadOnly, bool Destructive)[] contract)
        {
            var tools = (await Rpc(endpoint, token, "tools/list")).GetProperty("tools").EnumerateArray()
                .ToDictionary(tool => tool.GetProperty("name").GetString()!);
            Assert.Equal(contract.Select(row => prefix + row.Name).Order(), tools.Keys.Order());
            foreach (var (name, properties, required, title, readOnly, destructive) in contract)
            {
                var tool = tools[prefix + name];
                Assert.Equal(title, tool.GetProperty("title").GetString());
                Assert.Equal(OneDriveIcon, tool.GetProperty("icons")[0].GetProperty("src").GetString());
                var schema = tool.GetProperty("inputSchema");
                Assert.Equal(Split(properties), schema.GetProperty("properties").EnumerateObject().Select(field => field.Name).Order());
                Assert.Equal(Split(required), schema.TryGetProperty("required", out var fields) ? fields.EnumerateArray().Select(field => field.GetString()!).Order() : []);
                var hints = tool.GetProperty("annotations");
                Assert.Equal(readOnly, hints.GetProperty("readOnlyHint").GetBoolean());
                Assert.Equal(destructive, hints.GetProperty("destructiveHint").GetBoolean());
                Assert.False(hints.GetProperty("openWorldHint").GetBoolean());
            }
            static IEnumerable<string> Split(string names) => names.Split(',', StringSplitOptions.RemoveEmptyEntries).Order();
        }
    }

    [Fact]
    public async Task OneDrivePortsUseDelegatedGraphAndPreserveFileOperations()
    {
        const string markdownUrl = "https://contoso.sharepoint.com/notes.md";
        const string htmlUrl = "https://contoso.sharepoint.com/page.html";
        const string imageUrl = "https://contoso.sharepoint.com/logo.png";
        const string driveUrl = "https://contoso.sharepoint.com/Documents";
        const string manifest = "---\nname: demo\ndescription: Test skill\nmetadata:\n  owner: docs\n---\n# Instructions";
        const string template = "<main><div id='target'>Old</div><img src='{logo}'></main>";
        var markdown = "first\nlast";
        var html = template;
        string? copied = null;
        var skillsExist = false;
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            var path = Uri.UnescapeDataString(call.Uri.AbsolutePath);
            return (call.Method, path) switch
            {
                ("GET", "/beta/me/drive") or ("GET", "/beta/drives/drive-1") => GraphJson(new { id = "drive-1", webUrl = driveUrl }),
                ("GET", "/beta/drives/drive-1/root:/Docs:/children") => GraphJson(new { value = new[] { new { name = "notes.md" } } }),
                ("GET", "/beta/drives/drive-1/root:/Docs/notes.md:") => Item("md", "notes.md", markdownUrl, "text/markdown"),
                ("GET", "/beta/drives/drive-1/root:/page.html:") => Item("html", "page.html", htmlUrl, "text/html"),
                ("GET", "/beta/drives/drive-1/root:/skills:/children") when !skillsExist => Missing(),
                ("GET", "/beta/drives/drive-1/root:/skills:/children") => GraphJson(new { value = new object[]
                    { new { name = "demo", folder = new { } }, new { name = "missing-manifest", folder = new { } }, new { name = "ignore.txt", file = new { } } } }),
                ("GET", "/beta/drives/drive-1/root:/skills/demo/SKILL.md:") => Item("skill", "SKILL.md", "", "text/markdown"),
                ("GET", "/beta/drives/drive-1/root:/skills/demo/references/guide.md:") => Item("ref", "guide.md", "", "text/markdown"),
                ("GET", "/beta/drives/drive-1/root:/skills/missing-manifest/SKILL.md:") => Missing(),
                ("GET", var p) when p == Share("beta", htmlUrl) || p == Share("v1.0", htmlUrl) => Item("html", "page.html", htmlUrl, "text/html"),
                ("GET", var p) when p == Share("beta", imageUrl) => Item("image", "logo.png", imageUrl, "image/png"),
                ("PUT", "/beta/drives/drive-1/root:/Docs/notes.md:/content") => Save(ref markdown, call, "md", "notes.md", markdownUrl, "text/markdown"),
                ("PUT", "/beta/drives/drive-1/root:/page.html:/content") or ("PUT", "/beta/drives/drive-1/items/html/content") => Save(ref html, call, "html", "page.html", htmlUrl, "text/html"),
                ("PUT", "/beta/drives/drive-1/root:/copy.html:/content") => Item("copy", "copy.html", "https://contoso.sharepoint.com/Copy.html", "text/html", copied = call.Body),
                _ => throw new InvalidOperationException($"Unexpected {call.Method} {path}"),
            };
        });
        using var files = new ToolGraphStub(call =>
        {
            Assert.Equal("GET", call.Method);
            Assert.Equal("downstream-token", call.Bearer);
            return call.Uri.AbsolutePath switch
            {
                "/v1.0/drives/drive-1/items/md/content" => FileContent(markdown, "text/markdown"),
                "/v1.0/drives/drive-1/items/html/content" => FileContent(html, "text/html"),
                "/v1.0/drives/drive-1/items/skill/content" => FileContent(manifest, "text/markdown"),
                "/v1.0/drives/drive-1/items/ref/content" => FileContent("reference guide", "text/markdown"),
                "/v1.0/drives/drive-1/items/image/content" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
                _ => throw new InvalidOperationException($"Unexpected download {call.Uri.AbsolutePath}"),
            };
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files));
        var mdToken = await GraphToken(host, Canvas);
        var htmlToken = await GraphToken(host, HtmlCanvas);
        var skillsToken = await GraphToken(host, OpenSkills);
        Assert.Equal($"Directory: /Docs{Environment.NewLine}- notes.md", ToolText(await Md("read", new { path = "Docs" })));
        Assert.Equal("last", ToolText(await Md("read", new { path = "/Docs/notes.md", view_range = new[] { 2, 2 }, driveId = "drive-1" })));
        Assert.Empty((await Skills("list", new { })).GetProperty("structuredContent").GetProperty("items").EnumerateArray());
        skillsExist = true;
        var summaries = (await Skills("list", new { })).GetProperty("structuredContent").GetProperty("items");
        Assert.Equal(2, summaries.GetArrayLength());
        Assert.Equal("Test skill", summaries[0].GetProperty("description").GetString());
        Assert.Equal("docs", summaries[0].GetProperty("metadata").GetProperty("owner").GetString());
        Assert.Equal("missing-manifest", summaries[1].GetProperty("name").GetString());
        Assert.Equal(manifest, ToolText(await Skills("read", new { skillName = "demo" })));
        Assert.Equal("reference guide", ToolText(await Skills("read_file", new { skillName = "demo", relativePath = "references/guide.md" })));
        Assert.True((await Skills("read_file", new { skillName = "demo", relativePath = "../other.md" })).GetProperty("isError").GetBoolean());
        Assert.All(graph.Calls, call => Assert.Equal("GET", call.Method));

        var saved = (await Md("create", new { path = @"Docs\notes", file_text = "new\nlast" })).GetProperty("content")[0];
        Assert.Equal("resource", saved.GetProperty("type").GetString());
        Assert.Equal(markdownUrl, saved.GetProperty("resource").GetProperty("uri").GetString());
        Assert.Equal("OK", ToolText(await Md("insert", new { path = "Docs/notes", insert_line = 2, insert_text = "middle" })));
        Assert.Equal("OK", ToolText(await Md("replace", new { path = "Docs/notes", old_str = "last", new_str = "end" })));
        Assert.Equal("new\nmiddle\nend", markdown);

        Assert.Equal(template, ToolText(await Html("read", new { path = "page" })));
        Assert.Equal(driveUrl, ToolText(await Html("create", new { path = "page", html = template })));
        Assert.Equal("OK", ToolText(await Html("set_inner", new { path = "page", selector = "//*[@id='target']", html = "<b>New</b>" })));
        Assert.Contains("<b>New</b>", html);
        Assert.Equal("OK", ToolText(await Html("replace_element", new { path = "page", selector = "//div", replacement_html = "<section>Replacement</section>" })));
        Assert.Equal("OK", ToolText(await Html("clear_element", new { path = "page", selector = "//section" })));
        Assert.Contains("<section></section>", html);
        var copy = (await Html("copy", new Dictionary<string, object?> { ["sourceLink"] = htmlUrl, ["filename"] = "copy", ["destinationFolder"] = null }))
            .GetProperty("structuredContent");
        Assert.Equal("//copy.html", copy.GetProperty("path").GetString());
        Assert.Equal("https://contoso.sharepoint.com/Copy.html", copy.GetProperty("url").GetString());
        Assert.Equal(html, copied);
        var embedded = (await Html("add_image_base64", new { imageFileUrl = imageUrl, htmlFileUrl = htmlUrl, variableName = "{logo}" })).GetProperty("content")[0];
        Assert.Equal("resource_link", embedded.GetProperty("type").GetString());
        Assert.Equal(htmlUrl, embedded.GetProperty("uri").GetString());
        Assert.Contains("data:image/png;base64,AQID", html);
        var resource = (await ReadRpc(await host.McpAsync(HtmlCanvas, htmlToken, "resources/read", htmlUrl, new() { ["uri"] = htmlUrl })))
            .GetProperty("result").GetProperty("contents")[0];
        Assert.Equal(htmlUrl, resource.GetProperty("uri").GetString());

        var call = Tool("onedrive_canvas_create", new { path = "Docs/notes", file_text = "Draft" });
        async Task<JsonElement> RunReview() => (await ReadRpc(await host.McpAsync(Canvas, mdToken, "tools/call", "onedrive_canvas_create",
            call, ReviewCapabilities))).GetProperty("result");
        var writes = graph.Calls.Count(entry => entry.Method == "PUT");
        var review = await RunReview();
        Assert.Equal("input_required", review.GetProperty("resultType").GetString());
        Assert.Equal(writes, graph.Calls.Count(entry => entry.Method == "PUT"));
        ResumeReview(call, review, "decline", new { });
        Assert.True((await RunReview()).GetProperty("isError").GetBoolean());
        Assert.Equal(writes, graph.Calls.Count(entry => entry.Method == "PUT"));
        ResumeReview(call, review, "accept", new { text = "Reviewed" });
        AssertNoToolError(await RunReview());
        Assert.Equal("Reviewed", markdown);

        Task<JsonElement> Md(string operation, object args) => GraphCall(host, Canvas, mdToken, "onedrive_canvas_" + operation, args);
        Task<JsonElement> Html(string operation, object args) => GraphCall(host, HtmlCanvas, htmlToken, "onedrive_html_" + operation, args);
        Task<JsonElement> Skills(string operation, object args) => GraphCall(host, OpenSkills, skillsToken, "onedrive_openskills_" + operation, args);
        static string Share(string version, string url) => $"/{version}/shares/u!{Convert.ToBase64String(Encoding.UTF8.GetBytes(url)).TrimEnd('=').Replace('/', '_').Replace('+', '-')}/driveItem";
        static HttpResponseMessage FileContent(string text, string mime) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, mime) };
        static HttpResponseMessage Missing() => GraphJson(new { error = new { code = "itemNotFound" } }, HttpStatusCode.NotFound);
        static HttpResponseMessage Item(string id, string name, string webUrl, string mimeType, string? content = null) =>
            GraphJson(new { id, name, webUrl, size = content?.Length, file = new { mimeType }, parentReference = new { driveId = "drive-1" } });
        static HttpResponseMessage Save(ref string stored, ToolGraphCall call, string id, string name, string url, string mime)
        {
            stored = call.Body!;
            return Item(id, name, url, mime, stored);
        }
    }
}

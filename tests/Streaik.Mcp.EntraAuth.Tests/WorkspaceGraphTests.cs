using System.Net;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Streaik.Mcp.Servers;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string Drive = Base + "/microsoft-onedrive";
    private const string SharePoint = Base + "/sharepoint";

    [Fact]
    public async Task WorkspaceRoutesPublishTheLegacyContractsAndDoNotShareTokens()
    {
        await using var host = await Fixture.StartAsync();
        var drive = await GraphToken(host, Drive);
        var sp = await GraphToken(host, SharePoint);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.McpAsync(SharePoint, drive)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.McpAsync(Drive, sp)).StatusCode);

        await Check(Drive, drive, 14, 11, 0, new()
        {
            ["graph_onedrive_copy_file"] = ("sourceDriveId sourceItemId destinationDriveId destinationFolderPath destinationFileName", ""),
            ["graph_onedrive_upload_file"] = ("driveId filename path content", "driveId filename path content"),
            ["graph_onedrive_create_folder"] = ("driveId name parentPath contentTypeId", "driveId name"),
            ["graph_onedrive_rename_item"] = ("driveId itemId name", "driveId itemId name"),
            ["graph_onedrive_move_item"] = ("driveId itemId destinationFolderId", "driveId itemId destinationFolderId"),
            ["graph_onedrive_delete_item"] = ("driveId itemId", "driveId itemId"),
        });
        await Check(SharePoint, sp, 1, 2, 3, new()
        {
            ["sharepoint_search"] = ("query pageSize", "query"),
            ["sharepoint_read_search_result"] = ("url cursor limit", "url"),
            ["sharepoint_prompt_search_results"] = ("prompt urlList", "prompt urlList"),
        });
        var prompt = (await ReadRpc(await host.McpAsync(SharePoint, sp, "prompts/get", "extract-with-facts", new()
        {
            ["name"] = "extract-with-facts", ["arguments"] = new { facts = "The lamp is red", question = "What color?" },
        }))).GetProperty("result").GetRawText();
        Assert.Contains("The lamp is red", prompt);
        Assert.Contains("What color?", prompt);

        async Task Check(string endpoint, string token, int resources, int templates, int prompts, Dictionary<string, (string Properties, string Required)> tools)
        {
            async Task<JsonElement> List(string method, string key) => (await ReadRpc(await host.McpAsync(endpoint, token, method)))
                .GetProperty("result").GetProperty(key);
            var listed = await List("resources/list", "resources");
            Assert.Equal(resources, listed.GetArrayLength());
            Assert.DoesNotContain("ui://", listed.GetRawText());
            Assert.Equal(templates, (await List("resources/templates/list", "resourceTemplates")).GetArrayLength());
            if (prompts > 0) Assert.Equal(prompts, (await List("prompts/list", "prompts")).GetArrayLength());
            var actualTools = (await List("tools/list", "tools")).EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
            Assert.Equal(tools.Keys.Order(), actualTools.Keys.Order());
            foreach (var (name, expected) in tools)
            {
                var tool = actualTools[name];
                Assert.DoesNotContain("openai/outputTemplate", tool.GetRawText());
                var schema = tool.GetProperty("inputSchema");
                Assert.Equal(Sorted(expected.Properties), schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
                Assert.Equal(Sorted(expected.Required), schema.TryGetProperty("required", out var required)
                    ? required.EnumerateArray().Select(s => s.GetString()!).Order() : Enumerable.Empty<string>());
            }
            static IEnumerable<string> Sorted(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order();
        }
    }

    [Fact]
    public async Task WorkspaceResourceTemplatesReadThroughDelegation()
    {
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            Assert.Equal("GET", call.Method);
            return Uri.UnescapeDataString(call.Uri.AbsolutePath) switch
            {
                "/v1.0/sites/contoso.sharepoint.com:/sites/Project" => GraphJson(new { id = "site-id" }),
                "/v1.0/sites/site-id/drive/root/children" => GraphJson(new { value = new[] { new { name = "Report.txt", webUrl = "https://contoso.sharepoint.com/Report.txt" } } }),
                "/v1.0/sites/site-id/lists" => GraphJson(new { value = new[] { new { id = "library-id" } } }),
                "/v1.0/sites/site-id/lists/library-id/contentTypes" => GraphJson(new { value = new[] { new { id = "0x0101", name = "Document" } } }),
                _ => throw new InvalidOperationException($"Unexpected path {call.Uri.AbsolutePath}."),
            };
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var drive = await GraphToken(host, Drive);
        var sp = await GraphToken(host, SharePoint);
        var search = "https://graph.microsoft.com/beta/me/drive/root/microsoft.graph.search(q='quarterly%20report')?$top=3&$select=id,name,webUrl,lastModifiedDateTime,size,file,createdBy";
        var contents = await Read(Drive, drive, search);
        Assert.Equal(search, contents.GetProperty("uri").GetString());
        Assert.Equal("graph-test-response", contents.GetProperty("text").GetString());
        var dateRange = "https://graph.microsoft.com/beta/me/drive/root/search(q='roadmap')?$filter=lastModifiedDateTime%20ge%202026-01-01%20and%20lastModifiedDateTime%20le%202026-12-31&$select=id,name,webUrl,lastModifiedDateTime,size,file";
        Assert.Equal("graph-test-response", (await Read(Drive, drive, dateRange)).GetProperty("text").GetString());
        var library = "https://contoso.sharepoint.com/sites/Project/Shared%20Documents";
        Assert.Contains("Report.txt", (await Read(SharePoint, sp, library)).GetProperty("text").GetString());
        var contentTypes = "https://graph.microsoft.com/v1.0/sites/contoso.sharepoint.com:/sites/Project:/lists/Shared%20Documents/contentTypes";
        var content = await Read(SharePoint, sp, contentTypes);
        Assert.Equal(contentTypes, content.GetProperty("uri").GetString());
        Assert.Contains("0x0101", content.GetProperty("text").GetString());
        Assert.Equal(5, graph.Calls.Count);

        async Task<JsonElement> Read(string endpoint, string token, string uri)
        {
            var rpc = await ReadRpc(await host.McpAsync(endpoint, token, "resources/read", uri, new() { ["uri"] = uri }));
            Assert.True(rpc.TryGetProperty("result", out var result), rpc.GetRawText());
            return result.GetProperty("contents")[0];
        }
    }

    [Theory]
    [InlineData("https://1drv.ms/x/s!example", null)]
    [InlineData("https://graph.microsoft.com/v1.0/drives/drive/items/item/content", "/v1.0/drives/drive/items/item")]
    [InlineData("https://graph.microsoft.com/beta/me/drive/items/item/content", "/beta/me/drive/items/item")]
    public async Task OneDriveFileUrlsReturnCsvPagesThroughDelegatedGraph(string uri, string? metadataPath)
    {
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            if (metadataPath is null)
            {
                Assert.StartsWith("/v1.0/shares/u!", call.Uri.AbsolutePath);
                Assert.EndsWith("/driveItem", call.Uri.AbsolutePath);
            }
            else Assert.Equal(metadataPath, call.Uri.AbsolutePath);
            return GraphJson(new { id = "item", name = "report.csv", parentReference = new { driveId = "drive" }, file = new { mimeType = "application/octet-stream" } });
        });
        using var download = new ToolGraphStub(call =>
        {
            Assert.Equal("/v1.0/drives/drive/items/item/content", call.Uri.AbsolutePath);
            Assert.Equal("downstream-token", call.Bearer);
            return new(HttpStatusCode.OK) { Content = new StringContent("name,note\nrow,\"one\ntwo\"\n") };
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => download));
        var token = await GraphToken(host, Drive);

        var first = await ReadPage(new() { ["limit"] = 1 });
        Assert.Equal(uri, first.GetProperty("uri").GetString());
        Assert.Equal("name,note\n", first.GetProperty("text").GetString());
        var cursor = first.GetProperty("_meta").GetProperty("nextCursor").GetString()!;
        var last = await ReadPage(new() { ["limit"] = 1, ["cursor"] = cursor });
        Assert.Equal("row,\"one\ntwo\"\n", last.GetProperty("text").GetString());
        Assert.False(last.TryGetProperty("_meta", out _));
        Assert.Equal(2, graph.Calls.Count);
        Assert.Equal(2, download.Calls.Count);

        async Task<JsonElement> ReadPage(Dictionary<string, object> page)
        {
            var rpc = await ReadRpc(await host.McpAsync(Drive, token, "resources/read", uri, new() { ["uri"] = uri, ["_meta"] = page }));
            Assert.True(rpc.TryGetProperty("result", out var result), rpc.GetRawText());
            return result.GetProperty("contents")[0];
        }
    }

    [Theory]
    [InlineData(Drive, "beta", "pdf", true)]
    [InlineData(SharePoint, "v1.0", "docx", false)]
    [InlineData(Drive, "v1.0", "bin", false)]
    public async Task PersonalDriveContentUsesTheSharedDecoderOrReturnsTheOriginalBlob(string endpoint, string version, string extension, bool redirect)
    {
        const string text = "Drive resource fixture";
        const string downloadUrl = "https://contoso.sharepoint.com/download?ticket=fixture";
        var bytes = MakeDriveResource(extension, text);
        var itemPath = $"/{version}/me/drive/items/item-1";
        var uri = "https://graph.microsoft.com" + itemPath + "/content";
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            Assert.Equal(itemPath, call.Uri.PathAndQuery);
            return GraphJson(new { name = $"resource.{extension}", parentReference = new { driveId = "drive-1" }, file = new { mimeType = "application/octet-stream" } });
        });
        using var files = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            Assert.Equal("https://graph.microsoft.com/v1.0/drives/drive-1/items/item-1/content", call.Uri.AbsoluteUri);
            return redirect ? new(HttpStatusCode.Found) { Headers = { Location = new Uri(downloadUrl) } } : Bytes();
        });
        using var download = new ToolGraphStub(call =>
        {
            Assert.Null(call.Bearer);
            Assert.Equal(downloadUrl, call.Uri.AbsoluteUri);
            return Bytes();
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
        {
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files);
            services.AddHttpClient("mcp-graph-file-download").ConfigurePrimaryHttpMessageHandler(() => download);
        });

        var token = await GraphToken(host, endpoint);
        var rpc = await ReadRpc(await host.McpAsync(endpoint, token, "resources/read", uri, new() { ["uri"] = uri }));
        var content = Assert.Single(rpc.GetProperty("result").GetProperty("contents").EnumerateArray());
        Assert.Equal(uri, content.GetProperty("uri").GetString());
        if (extension == "bin")
        {
            Assert.Equal("application/octet-stream", content.GetProperty("mimeType").GetString());
            Assert.Equal(Convert.ToBase64String(bytes), content.GetProperty("blob").GetString());
        }
        else
        {
            Assert.Contains(text, content.GetProperty("text").GetString());
            Assert.False(content.TryGetProperty("blob", out _));
        }
        Assert.Single(graph.Calls);
        Assert.Single(files.Calls);
        Assert.Equal(redirect ? 1 : 0, download.Calls.Count);

        HttpResponseMessage Bytes() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }

    [Fact]
    public async Task PersonalDriveContentRejectsMalformedIdsAndUnapprovedDownloadHosts()
    {
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("/beta/me/drive/items/item-1", call.Uri.AbsolutePath);
            return GraphJson(new { name = "report.pdf", parentReference = new { driveId = "drive-1" }, file = new { mimeType = "application/pdf" } });
        });
        using var files = new ToolGraphStub(_ => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.test/download") } });
        using var download = new ToolGraphStub(_ => throw new InvalidOperationException("An unapproved redirect was followed."));
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
        {
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files);
            services.AddHttpClient("mcp-graph-file-download").ConfigurePrimaryHttpMessageHandler(() => download);
        });
        var token = await GraphToken(host, Drive);
        Assert.Equal((int)McpErrorCode.ResourceNotFound, await ReadError("invalid%2Fitem"));
        Assert.Empty(graph.Calls);
        Assert.Empty(files.Calls);

        Assert.Equal((int)McpErrorCode.InternalError, await ReadError("item-1"));
        Assert.Single(graph.Calls);
        Assert.Single(files.Calls);
        Assert.Empty(download.Calls);

        async Task<int> ReadError(string itemId)
        {
            var uri = $"https://graph.microsoft.com/beta/me/drive/items/{itemId}/content";
            var rpc = await ReadRpc(await host.McpAsync(Drive, token, "resources/read", uri, new() { ["uri"] = uri }), allowRpcError: true);
            return rpc.GetProperty("error").GetProperty("code").GetInt32();
        }
    }

    private static byte[] MakeDriveResource(string extension, string text)
    {
        if (extension == "bin") return [1, 2, 3];
        if (extension == "pdf")
        {
            using var builder = new PdfDocumentBuilder();
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            builder.AddPage(200, 200).AddText(text, 12, new PdfPoint(10, 150), font);
            return builder.Build();
        }
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
            doc.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text(text)))));
        return stream.ToArray();
    }

    [Fact]
    public async Task DriveWritesUseDelegationAndNeverSendGraphBearerToDownloads()
    {
        using var upstream = new ToolGraphStub(call =>
        {
            var path = Uri.UnescapeDataString(call.Uri.AbsolutePath);
            Assert.Equal("downstream-token", call.Bearer);
            if ((call.Method, path) == ("GET", "/beta/drives/source/items/src")) return GraphJson(new { id = "src", name = "Original.txt", file = new { mimeType = "text/plain" } });
            if ((call.Method, path) == ("GET", "/beta/drives/dest/root")) return GraphJson(new { id = "root-id" });
            if (call.Method == "PUT")
            {
                if (path.EndsWith("/Docs/Copy.txt:/content", StringComparison.Ordinal)) Assert.Equal("source data", call.Body);
                else
                {
                    Assert.EndsWith("/Notes.txt:/content", path);
                    Assert.Equal("content", call.Body);
                }
                return GraphJson(new { id = "new-item", webUrl = "https://contoso.sharepoint.com/Docs/Copy.txt" });
            }
            if ((call.Method, path) == ("POST", "/beta/drives/dest/items/root-id/children"))
            {
                using var body = JsonDocument.Parse(call.Body!);
                Assert.Equal("fail", body.RootElement.GetProperty("@microsoft.graph.conflictBehavior").GetString());
                return GraphJson(new { id = "folder-id", name = "Folder" });
            }
            Assert.Equal("/beta/drives/dest/items/new-item", path);
            if (call.Method == "DELETE") return new(HttpStatusCode.NoContent);
            Assert.Equal("PATCH", call.Method);
            using var patch = JsonDocument.Parse(call.Body!);
            if (patch.RootElement.TryGetProperty("name", out var name)) Assert.Equal("Renamed.txt", name.GetString());
            else Assert.Equal("folder-id", patch.RootElement.GetProperty("parentReference").GetProperty("id").GetString());
            return GraphJson(new { id = "new-item" });
        });
        using var files = new ToolGraphStub(call =>
        {
            Assert.Equal("/v1.0/drives/source/items/src/content", call.Uri.AbsolutePath);
            Assert.Equal("downstream-token", call.Bearer);
            return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://contoso.sharepoint.com/download") } };
        });
        using var download = new ToolGraphStub(call =>
        {
            Assert.Null(call.Bearer);
            return new(HttpStatusCode.OK) { Content = new StringContent("source data") };
        });
        await using var host = await Fixture.StartAsync(graphTools: upstream, configureServices: services =>
        {
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files);
            services.AddHttpClient("mcp-graph-file-download").ConfigurePrimaryHttpMessageHandler(() => download);
        });
        var token = await GraphToken(host, Drive);
        foreach (var (operation, args) in new (string, object)[]
        {
            ("copy_file", new { sourceDriveId = "source", sourceItemId = "src", destinationDriveId = "dest", destinationFolderPath = "Docs", destinationFileName = "Copy.txt" }),
            ("upload_file", new { driveId = "dest", filename = "Notes.txt", path = "", content = "content" }),
            ("create_folder", new { driveId = "dest", name = "Folder" }),
            ("rename_item", new { driveId = "dest", itemId = "new-item", name = "Renamed.txt" }),
            ("move_item", new { driveId = "dest", itemId = "new-item", destinationFolderId = "folder-id" }),
            ("delete_item", new { driveId = "dest", itemId = "new-item" }),
        })
        {
            var result = await GraphCall(host, Drive, token, "graph_onedrive_" + operation, args);
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), $"{operation}: {result}");
        }
        Assert.Single(files.Calls);
        Assert.Single(download.Calls);
        Assert.Equal(8, upstream.Calls.Count);
        Assert.Equal(McpCatalog.Servers["microsoft-onedrive"].Obo!["graph.microsoft.com"], host.Entra.LastForm["scope"].ToString());
    }

    [Fact]
    public async Task SharePointSearchAndReadUseGraphAndOnlyPromptExecutionCallsTheModel()
    {
        const string url = "https://contoso.sharepoint.com/Docs/report.txt";
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            if (call.Uri.AbsolutePath.StartsWith("/v1.0/shares/", StringComparison.Ordinal))
                return GraphJson(new { id = "report", name = "report.txt", file = new { mimeType = "text/plain" }, parentReference = new { driveId = "drive" } });
            Assert.Equal("/beta/search/query", call.Uri.AbsolutePath);
            using var json = JsonDocument.Parse(call.Body!);
            var search = json.RootElement.GetProperty("requests")[0];
            Assert.Equal(10, search.GetProperty("size").GetInt32());
            Assert.Equal("report", search.GetProperty("query").GetProperty("queryString").GetString());
            return search.GetProperty("entityTypes")[0].GetString() == "driveItem"
                ? GraphJson(new { value = new[] { new { hitsContainers = new[] { new { hits = new[] { new { rank = 1, summary = "Result", resource = new Dictionary<string, object>
                 { ["@odata.type"] = "#microsoft.graph.driveItem", ["name"] = "Report", ["webUrl"] = url } } } } } } } })
                : GraphJson(new { value = Array.Empty<object>() });
        });
        using var files = new ToolGraphStub(call => new(HttpStatusCode.OK) { Content = new StringContent("first\nsecond\nthird") });
        using var model = new ToolGraphStub(call =>
        {
            Assert.Equal("https://api.openai.com/v1/responses", call.Uri.AbsoluteUri);
            Assert.Equal("prompt-test-key", call.Bearer);
            using var body = JsonDocument.Parse(call.Body!);
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.Contains("first\nsecond\nthird", body.RootElement.GetProperty("input").GetString());
            Assert.Contains("Summarize the report", body.RootElement.GetProperty("input").GetString());
            return GraphJson(new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Report summary" } } } } });
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, sharePointPrompt: model,
            overrides: new() { ["Mcp:SharePointPrompt:ApiKey"] = "prompt-test-key" }, configureServices: services =>
                services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files));
        var token = await GraphToken(host, SharePoint);
        var search = await GraphCall(host, SharePoint, token, "sharepoint_search", new { query = "report" });
        var hit = search.GetProperty("structuredContent").GetProperty("results")[0];
        Assert.Equal(url, hit.GetProperty("source").GetString());
        Assert.Equal("search_result", hit.GetProperty("type").GetString());
        Assert.Equal(4, graph.Calls.Count);
        var first = (await GraphCall(host, SharePoint, token, "sharepoint_read_search_result", new { url, limit = 2 })).GetProperty("content")[0].GetProperty("resource");
        Assert.Equal("first\nsecond", first.GetProperty("text").GetString());
        var cursor = first.GetProperty("_meta").GetProperty("nextCursor").GetString();
        var second = (await GraphCall(host, SharePoint, token, "sharepoint_read_search_result", new { url, limit = 2, cursor })).GetProperty("content")[0].GetProperty("resource");
        Assert.Equal("third", second.GetProperty("text").GetString());
        Assert.Empty(model.Calls);
        var answer = await GraphCall(host, SharePoint, token, "sharepoint_prompt_search_results", new { urlList = url, prompt = "Summarize the report" });
        Assert.Equal("Report summary", answer.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Single(model.Calls);
        Assert.Equal(McpCatalog.Servers["sharepoint"].Obo!["graph.microsoft.com"], host.Entra.LastForm["scope"].ToString());
        var calls = graph.Calls.Count;
        Assert.True((await GraphCall(host, SharePoint, token, "sharepoint_read_search_result", new { url = "https://contoso.sharepoint.com.example.test/file" })).GetProperty("isError").GetBoolean());
        Assert.Equal(calls, graph.Calls.Count);
    }
}

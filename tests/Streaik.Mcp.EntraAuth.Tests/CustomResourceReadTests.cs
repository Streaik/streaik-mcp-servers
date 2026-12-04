using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Streaik.Mcp.Custom;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed class CustomResourceReadTests
{
    private const string News = "https://northwind.sharepoint.com/sites/marketing/_layouts/15/news.aspx";
    private const string List = "b832a572-47f3-4cea-bb67-a6f07a0af505";
    private const string Items = "/v1.0/sites/site-id/lists/" + List + "/items";
    private const string Pdf = "https://northwind.sharepoint.com/sites/marketing/report.pdf";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewsUsesDelegatedGraphAndPagesWholeItems(bool explicitList)
    {
        var uri = new Uri(News + (explicitList ? $"?newsSource=3&serverRelativeUrl=%2Fsites%2Fmarketing%2FSitePages%2FHome.aspx&pagesListId={List}" : "?title=News"));
        var access = new Access();
        using var remote = new Http(request =>
        {
            var url = request.RequestUri!;
            Assert.Equal("graph.microsoft.com", url.IdnHost);
            Assert.Equal("Bearer fixture-token", request.Headers.Authorization?.ToString());
            if (url.AbsolutePath == "/v1.0/sites/northwind.sharepoint.com:/sites/marketing") return Json(new { id = "site-id" });
            if (!explicitList && url.AbsolutePath == "/v1.0/sites/site-id/lists") return Json(new { value = new[]
            {
                new { id = List, webUrl = "https://northwind.sharepoint.com/sites/marketing/SitePages", list = new { template = "webPageLibrary" } },
                new { id = Guid.NewGuid().ToString(), webUrl = "https://northwind.sharepoint.com/sites/marketing/Documents", list = new { template = "documentLibrary" } },
            } });
            Assert.Equal(Items, url.AbsolutePath);
            var query = QueryHelpers.ParseQuery(url.Query);
            Assert.Equal("1", query["$top"].ToString());
            var next = query.TryGetValue("$skiptoken", out var skip);
            if (next) Assert.Equal("Paged=TRUE&p_ID=11", skip.ToString());
            return Json(new Dictionary<string, object?>
            {
                ["value"] = new[] { new { webUrl = "https://northwind.sharepoint.com/sites/marketing/SitePages/news.aspx", lastModifiedDateTime = "2026-10-10",
                    fields = new { Title = next ? "Second" : "First", Description = "One item\nwith multiple lines" } } },
                ["@odata.nextLink"] = next ? null : "https://graph.microsoft.com" + Items + "?$skiptoken=Paged%3DTRUE%26p_ID%3D11",
            });
        });
        var reader = new CustomWebResources.Reader(remote, access);
        var first = Text(await reader.ReadAsync(uri, uri.AbsoluteUri, null, new(null, 1), default));
        Assert.Equal(uri.AbsoluteUri, first.Uri);
        Assert.Equal("application/json", first.MimeType);
        using var firstJson = JsonDocument.Parse(first.Text);
        Assert.Equal("One item\nwith multiple lines", Assert.Single(firstJson.RootElement.EnumerateArray()).GetProperty("description").GetString());
        var cursor = first.Meta!["nextCursor"]!.GetValue<string>();
        var second = Text(await reader.ReadAsync(uri, uri.AbsoluteUri, null, new(cursor, null), default));
        using var secondJson = JsonDocument.Parse(second.Text);
        Assert.Equal("Second", Assert.Single(secondJson.RootElement.EnumerateArray()).GetProperty("title").GetString());
        Assert.Null(second.Meta);
        var alias = new Uri(uri.AbsoluteUri + "&title=different");
        var rejected = await Assert.ThrowsAsync<McpProtocolException>(async () => await reader.ReadAsync(alias, alias.AbsoluteUri, null, new(cursor, null), default));
        Assert.Equal(McpErrorCode.InvalidParams, rejected.ErrorCode);
        Assert.All(access.Scopes, scope => Assert.Equal("https://graph.microsoft.com/Sites.Read.All", scope));
    }

    [Theory]
    [InlineData("https://outside.sharepoint.com/sites/marketing/_layouts/15/news.aspx")]
    [InlineData(News + "?newsSource=3")]
    [InlineData(News + "?selectedSiteIds=other-site")]
    [InlineData(News + "?serverRelativeUrl=%2Fsites%2Fother%2FSitePages%2FHome.aspx&pagesListId=" + List)]
    [InlineData(News + "?pagesListId=not-a-guid")]
    public async Task AmbiguousOrCrossTenantNewsNeverAcquiresAToken(string url)
    {
        var access = new Access();
        using var remote = new Http(_ => throw new InvalidOperationException("Unexpected request."));
        await Assert.ThrowsAsync<McpProtocolException>(async () => await new CustomWebResources.Reader(remote, access).ReadAsync(new(url), url, null, default));
        Assert.Empty(access.Scopes);
    }

    [Fact]
    public async Task NewsDoesNotFallbackOnForbiddenOrFollowExternalContinuation()
    {
        var uri = new Uri(News + "?pagesListId=" + List);
        using var blocked = new Http(_ => new(HttpStatusCode.Forbidden));
        var denied = await Assert.ThrowsAsync<McpProtocolException>(async () => await new CustomWebResources.Reader(blocked, new Access()).ReadAsync(uri, uri.AbsoluteUri, null, default));
        Assert.Contains("did not authorize", denied.Message);
        Assert.Equal(1, blocked.Calls);

        using var remote = new Http(request => request.RequestUri!.AbsolutePath == Items
            ? Json(new Dictionary<string, object> { ["value"] = Array.Empty<object>(), ["@odata.nextLink"] = "https://external.test" + Items + "?$skiptoken=opaque" })
            : Json(new { id = "site-id" }));
        var bad = await Assert.ThrowsAsync<McpProtocolException>(async () => await new CustomWebResources.Reader(remote, new Access()).ReadAsync(uri, uri.AbsoluteUri, null, default));
        Assert.Contains("unsupported SharePoint continuation", bad.Message);
        Assert.Equal(2, remote.Calls);
    }

    [Fact]
    public async Task LargeSharePointPdfIsExtractedDirectlyAndCanBeReadByLine()
    {
        using var services = new ServiceCollection().AddStreaikMcp(new ConfigurationManager(), headerAuth: true).BuildServiceProvider();
        var pdf = services.GetRequiredService<IPdfResourceTextExtractor>();
        var data = LargePdf();
        Assert.True(data.Length > CustomWebResources.MaxBytes);
        using var remote = new Http(request =>
        {
            if (request.RequestUri!.IdnHost == "graph.microsoft.com")
                return new(HttpStatusCode.Found) { Headers = { Location = new("https://northwind.sharepoint.com/download") } };
            Assert.Null(request.Headers.Authorization);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) { Headers = { ContentType = new("application/octet-stream") } } };
        });
        var reader = new CustomWebResources.Reader(remote, new Access(), pdf);
        var uri = new Uri(Pdf);
        var first = Text(await reader.ReadAsync(uri, Pdf, null, new(null, 1), default));
        Assert.Equal("Fixture page 1", first.Text);
        var last = Text(await reader.ReadAsync(uri, Pdf, null, new(first.Meta!["nextCursor"]!.GetValue<string>(), 1), default));
        Assert.Equal("Fixture page 2", last.Text);
        Assert.Null(last.Meta);
    }

    [Theory]
    [InlineData("application/pdf", 9, false, "9 MiB")]
    [InlineData("application/pdf", 9, true, "9 MiB")]
    [InlineData("application/pdf", 16, false, "could not be converted")]
    [InlineData("application/octet-stream", 16, false, "8 MiB")]
    public async Task DownloadAndConversionFailuresDoNotReturnLargeBlobs(string mime, int maxPdfMiB, bool declareLength, string message)
    {
        const string url = "https://example.test/bytes";
        var bytes = new byte[10 * 1024 * 1024];
        using var remote = new Http(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new UnknownLengthStream(bytes))
        {
            Headers = { ContentType = new MediaTypeHeaderValue(mime), ContentLength = declareLength ? bytes.Length : null },
        } });
        var reader = new CustomWebResources.Reader(remote, new Access(), new UnusablePdf(), Options.Create(new CustomWebResourceOptions { MaxPdfDownloadBytes = maxPdfMiB * 1024 * 1024 }));
        var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await reader.ReadAsync(new(url), url, null, default));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task LinePagingPreservesStructuredResourcesAndDoesNotAdvertiseFalseEofCursor()
    {
        const string url = "https://example.test/guide";
        const string markdown = "# Guide\r\n\r\nLast line\r\n";
        using var remote = new Http(request => request.RequestUri!.Query.Length == 0
            ? new(HttpStatusCode.OK) { Content = new StringContent(markdown, Encoding.UTF8, "text/markdown") }
            : new(HttpStatusCode.OK) { Content = new StringContent("{\n\"ok\": true\n}", Encoding.UTF8, "application/json") });
        var reader = new CustomWebResources.Reader(remote, new Access());
        var uri = new Uri(url);
        Assert.Equal(markdown, Text(await reader.ReadAsync(uri, url, null, default)).Text);
        var first = Text(await reader.ReadAsync(uri, url, null, new(null, 2), default));
        Assert.Equal("# Guide\n", first.Text);
        Assert.Equal("line:2", first.Meta!["nextCursor"]!.GetValue<string>());
        var last = Text(await reader.ReadAsync(uri, url, null, new("line:2", 1), default));
        Assert.Equal("Last line", last.Text);
        Assert.Null(last.Meta);
        var json = Text(await reader.ReadAsync(new(url + "?json"), url + "?json", null, new(null, 1), default));
        Assert.Null(json.Meta);
        Assert.Equal("{\n\"ok\": true\n}", json.Text);
        Assert.Throws<McpProtocolException>(() => ResourceReadPage.FromMetadata(new() { ["limit"] = 0 }));
    }

    [Fact]
    public void TextBudgetCanContinueAVeryLongLineWithoutSplittingUnicode()
    {
        var value = new string('x', ResourceReadPage.MaxTextPageCharacters - 1) + "💬 and the rest";
        var original = new ReadResourceResult { Contents = [new TextResourceContents { Uri = "https://example.test/guide", MimeType = "text/plain", Text = value }] };
        var first = Text(new ResourceReadPage(null, 1).ApplyToText(original));
        Assert.Equal(ResourceReadPage.MaxTextPageCharacters - 1, first.Text.Length);
        var cursor = first.Meta!["nextCursor"]!.GetValue<string>();
        var last = Text(new ResourceReadPage(cursor, 1).ApplyToText(original));
        Assert.Equal(value, first.Text + last.Text);
        Assert.Null(last.Meta);
    }

    private static byte[] LargePdf()
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var i = 1; i <= 2; i++) builder.AddPage(200, 200).AddText($"Fixture page {i}", 12, new PdfPoint(10, 150), font);
        var document = builder.Build().AsSpan();
        var startXref = document.LastIndexOf("startxref"u8);
        Assert.True(startXref > 0);
        using var padded = new MemoryStream();
        padded.Write(document[..startXref]);
        // Add legal comment padding without moving any objects or the xref table.
        var comment = Encoding.ASCII.GetBytes("%" + new string('x', 1022) + "\n");
        for (var i = 0; i < 8192; i++) padded.Write(comment);
        padded.Write(document[startXref..]);
        return padded.ToArray();
    }

    private static TextResourceContents Text(ReadResourceResult result) => Assert.IsType<TextResourceContents>(Assert.Single(result.Contents));
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private sealed class Http(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Access : ICustomWebAccess
    {
        public string SharePointTenant => "northwind";
        public List<string> Scopes { get; } = [];
        public Task<string?> GetTokenAsync(string scope, CancellationToken cancellationToken)
        {
            Scopes.Add(scope);
            return Task.FromResult<string?>("fixture-token");
        }
    }

    private sealed class UnusablePdf : IPdfResourceTextExtractor
    {
        public string? Extract(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => null;
    }

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}

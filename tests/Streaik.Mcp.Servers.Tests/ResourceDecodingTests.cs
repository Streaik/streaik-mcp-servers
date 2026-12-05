using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers.Content;
using Streaik.Mcp.Servers.MicrosoftGraph;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using DocumentDecoder = Streaik.Decoders.DocumentDecoder;

namespace Streaik.Mcp.Servers.Tests;

public sealed partial class ResourceDecodingTests
{
    private const string BundleUri = "test://fixtures/bundle";
    private const string PdfUri = "test://fixtures/paper.pdf";

    [Fact]
    public async Task ReadDecodesPdfAndRtfWithoutChangingUrisOrderMetadataOrDiscovery()
    {
        var pdf = MakePdf(2);
        const string rtf = "{\\rtf1\\ansi\\ansicpg1252 Caf\\'e9\\par second line}";
        var original = new ReadResourceResult
        {
            Meta = new() { ["fixture"] = "bundle" }, CacheScope = CacheScope.Public, TimeToLive = TimeSpan.FromSeconds(60),
            Contents =
            [
                BlobResourceContents.FromBytes(pdf, PdfUri, "Application/PDF; charset=binary"),
                new TextResourceContents { Uri = "test://fixtures/keep.html", MimeType = "text/html", Text = "<p>Already text</p>" },
                Blob("note.rtf", "Text/RTF", rtf),
            ]
        };
        original.Contents[0].Meta = new() { ["label"] = "paper" };
        await using var host = await StartAsync(original, pdf);

        var result = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri));
        Assert.Equal("bundle", result.GetProperty("_meta").GetProperty("fixture").GetString());
        Assert.Equal("public", result.GetProperty("cacheScope").GetString());
        Assert.Equal(60_000, result.GetProperty("ttlMs").GetInt32());
        var contents = result.GetProperty("contents");
        Assert.Equal(3, contents.GetArrayLength());
        AssertText(contents[0], PdfUri, "text/plain", "Fixture page 1\nFixture page 2");
        Assert.Equal("paper", contents[0].GetProperty("_meta").GetProperty("label").GetString());
        AssertText(contents[1], "test://fixtures/keep.html", "text/html", "<p>Already text</p>");
        AssertText(contents[2], "test://fixtures/note.rtf", "text/plain", "Café\nsecond line");
        Assert.IsType<BlobResourceContents>(original.Contents[0]);
        Assert.IsType<BlobResourceContents>(original.Contents[2]);
        Assert.Single(original.Meta!);

        var listing = Result(await RequestAsync(host, "/fixture", "resources/list"));
        var resource = Assert.Single(listing.GetProperty("resources").EnumerateArray());
        Assert.Equal(PdfUri, resource.GetProperty("uri").GetString());
        Assert.Equal("application/pdf", resource.GetProperty("mimeType").GetString());
        var registered = Result(await RequestAsync(host, "/fixture", "resources/read", PdfUri));
        AssertText(registered.GetProperty("contents")[0], PdfUri, "text/plain", "Fixture page 1\nFixture page 2");

        var discovery = Result(await RequestAsync(host, "/modelcontext-utils", "server/discover"));
        Assert.True(discovery.GetProperty("capabilities").TryGetProperty("resources", out _));
        var missing = await RequestAsync(host, "/fixture", "resources/read", "test://fixtures/missing");
        Assert.Equal((int)McpErrorCode.ResourceNotFound, missing.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData("text/html; charset=utf-8", "<p>Hello &amp; goodbye</p><script>ignore</script><style>ignore</style>", "text/plain", "Hello & goodbye")]
    [InlineData("application/json; charset=utf-8", "\uFEFF{ \"value\": 1 }", "application/json", "{ \"value\": 1 }")]
    [InlineData("text/csv; charset=utf-8", "\uFEFFword,count\r\nCafé,1\r\n", "text/csv", "word,count\r\nCafé,1\r\n")]
    [InlineData("message/rfc822", "Subject: Fixture\r\nMIME-Version: 1.0\r\nContent-Type: text/html\r\n\r\n<p>Mail &amp; text</p><script>ignore</script>", "text/plain", "Subject: Fixture\n\nMail & text")]
    [InlineData("message/rfc822", "Subject: Fixture\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=foo\r\n\r\n--foo\r\nContent-Type: text/plain\r\n\r\nMail body\r\n--foo\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=no.txt\r\n\r\nIgnore attachment\r\n--foo--\r\n", "text/plain", "Subject: Fixture\n\nMail body")]
    public async Task ReadDecodesSimpleFormats(string mime, string source, string outputMime, string text)
    {
        var blob = Blob("test", mime, source);
        await using var host = await StartAsync(new ReadResourceResult { Contents = [blob] });
        var result = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri));
        AssertText(Assert.Single(result.GetProperty("contents").EnumerateArray()), blob.Uri, outputMime, text);
    }

    [Theory]
    [InlineData(true, "text/csv")]
    [InlineData(false, "application/csv")]
    public async Task CsvPagesKeepWholeRecordsAndOriginalSeparators(bool fromBlob, string mime)
    {
        const string firstPage = "name;note\r\nCafé;\"first line\r\nsecond \"\"quoted\"\" line\"\r\n";
        const string lastPage = "last;value";
        const string uri = "test://fixtures/rows.csv";
        ResourceContents original = fromBlob
            ? BlobResourceContents.FromBytes(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(firstPage + lastPage)).ToArray(), uri, mime + "; charset=utf-16")
            : new TextResourceContents { Uri = uri, MimeType = mime, Text = firstPage + lastPage };
        original.Meta = new() { ["label"] = "rows" };
        await using var host = await StartAsync(new ReadResourceResult { Contents = [original], Meta = new() { ["fixture"] = true } });

        var first = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri, limit: 2));
        Assert.True(first.GetProperty("_meta").GetProperty("fixture").GetBoolean());
        var contents = first.GetProperty("contents")[0];
        AssertText(contents, uri, mime, firstPage);
        Assert.Equal("rows", contents.GetProperty("_meta").GetProperty("label").GetString());
        var cursor = contents.GetProperty("_meta").GetProperty("nextCursor").GetString();
        Assert.Equal("csv:2", cursor);
        var last = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri, limit: 1, cursor: cursor)).GetProperty("contents")[0];
        AssertText(last, uri, mime, lastPage);
        Assert.False(last.GetProperty("_meta").TryGetProperty("nextCursor", out _));
        foreach (var invalid in new[] { "line:1", "csv:-1", "csv:9999" })
        {
            var error = await RequestAsync(host, "/fixture", "resources/read", BundleUri, cursor: invalid);
            Assert.Equal((int)McpErrorCode.InvalidParams, error.GetProperty("error").GetProperty("code").GetInt32());
        }
        AssertText(Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri)).GetProperty("contents")[0], uri, mime, firstPage + lastPage);
        Assert.Single(original.Meta);
    }

    [Fact]
    public async Task CsvPageSizeStopsBeforeNextRecordAndNeverSplitsAnOversizedOne()
    {
        var body = new string('a', ResourceReadPage.MaxTextPageCharacters) + ",b";
        await using var host = await StartAsync(new ReadResourceResult { Contents = [Blob("wide.csv", "text/csv", "a,b\n" + body)] });
        var first = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri, limit: 2)).GetProperty("contents")[0];
        Assert.Equal("a,b\n", first.GetProperty("text").GetString());
        var cursor = first.GetProperty("_meta").GetProperty("nextCursor").GetString();
        var error = await RequestAsync(host, "/fixture", "resources/read", BundleUri, cursor: cursor);
        Assert.Contains("page size", error.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void WorkbookImportStillPreservesHeadersAndValidatesRows()
    {
        var records = GraphWorkbooks.ReadCsv(" Name ;Note\r\n Ada ;\"first line\r\nsecond line\"\r\n", default);
        Assert.Equal(2, records.Count);
        Assert.Equal([" Name ", "Note"], records[0]);
        Assert.Equal(["Ada", "first line\r\nsecond line"], records[1]);
        Assert.Throws<ValidationException>(() => GraphWorkbooks.ReadCsv("", default));
        Assert.Throws<ValidationException>(() => GraphWorkbooks.ReadCsv("Name,Note\nAda", default));
    }

    [Theory]
    [InlineData("/modelcontext-utils")]
    [InlineData("/ep-online")]
    public async Task CatalogRoutesReadUnlistedPublicCsvWithoutForwardingCredentials(string endpoint)
    {
        using var upstream = new PublicStub();
        await using var host = await StartAsync(new ReadResourceResult(), publicReader: upstream);
        const string uri = "https://files.example.test/report.csv";
        var page = Result(await RequestAsync(host, endpoint, "resources/read", uri, limit: 1, callerKey: "caller-key"));
        AssertText(page.GetProperty("contents")[0], uri, "text/csv", "a,b\n");
        Assert.Equal(new Uri(uri), Assert.Single(upstream.Calls));
        if (endpoint == "/modelcontext-utils")
            Assert.Empty(Result(await RequestAsync(host, endpoint, "resources/list")).GetProperty("resources").EnumerateArray());

        foreach (var denied in new[] { "https://127.0.0.1/report.csv", "https://graph.microsoft.com/v1.0/me", "https://files.example.test/redirect" })
            Assert.True((await RequestAsync(host, endpoint, "resources/read", denied)).TryGetProperty("error", out _));
        Assert.Equal(2, upstream.Calls.Count);
    }

    [Fact]
    public async Task ReadKeepsOriginalBlobsWhenNotSuitableForExtraction()
    {
        BlobResourceContents[] blobs =
        [
            Blob("image", "image/png", "Opaque binary"),
            Blob("outlook", "application/vnd.ms-outlook", "Malformed Outlook file"),
            Blob("malformed.pdf", "application/pdf", "Not a PDF"),
            Blob("invalid.json", "application/json", "{oops}"),
            Blob("blank", "text/plain", "  "),
            Blob("large-text", "text/plain", new string('x', 256 * 1024 + 1)),
            Blob("mcp-app", "Text/Html; charset=utf-8; Profile=\"mcp-app\"", "<p>App markup</p>"),
            BlobResourceContents.FromBytes(MakePdf(1, includeText: false), "test://fixtures/blank.pdf", "application/pdf"),
            BlobResourceContents.FromBytes(MakePdf(101), "test://fixtures/long.pdf", "application/pdf"),
        ];
        await using var host = await StartAsync(new ReadResourceResult { Contents = blobs });
        var contents = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri)).GetProperty("contents");
        Assert.Equal(blobs.Length, contents.GetArrayLength());
        for (var i = 0; i < blobs.Length; i++)
        {
            Assert.Equal(blobs[i].Uri, contents[i].GetProperty("uri").GetString());
            Assert.Equal(blobs[i].MimeType, contents[i].GetProperty("mimeType").GetString());
            Assert.Equal(Encoding.ASCII.GetString(blobs[i].Blob.Span), contents[i].GetProperty("blob").GetString());
            Assert.False(contents[i].TryGetProperty("text", out _));
        }
    }

    [Fact]
    public async Task HostCanRegisterOverrideAndInputLimitKeepsDecoderFromRunning()
    {
        var custom = new FixtureDecoder();
        var oversized = BlobResourceContents.FromBytes(new byte[8 * 1024 * 1024 + 1], "test://fixtures/large", "text/plain");
        var small = Blob("small", "TEXT/plain; charset=utf-8", "override this text");
        var original = new ReadResourceResult { Contents = [oversized, small] };
        await using var host = await StartAsync(original, custom: custom);
        var contents = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri)).GetProperty("contents");
        Assert.Single(custom.Inputs);
        Assert.Equal("override this text", custom.Inputs[0]);
        Assert.Equal(Encoding.ASCII.GetString(oversized.Blob.Span), contents[0].GetProperty("blob").GetString());
        AssertText(contents[1], small.Uri, "text/plain", "custom result");
    }

    [Fact]
    public void SharedDecoderSupportsOnlyTheDocumentedMediaTypes()
    {
        string[] mediaTypes =
        [
            "application/csv", "application/json", "application/pdf", "application/rtf", "application/vnd.sdmx.data+csv",
            "application/x-rtf", "application/xhtml+xml", "application/xml", "message/rfc822", "text/csv", "text/html",
            "text/markdown", "text/plain", "text/rtf", "text/tab-separated-values", "text/xml",
            "application/epub+zip", "application/vnd.ms-outlook", "application/x-msg",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/vnd.ms-word.document.macroenabled.12",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "application/vnd.ms-excel.sheet.macroenabled.12",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation", "application/vnd.ms-powerpoint.presentation.macroenabled.12",
        ];
        Assert.Equal(mediaTypes.Order(StringComparer.Ordinal), DocumentDecoder.Default.SupportedMediaTypes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SharedDecoderObservesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        foreach (var mediaType in DocumentDecoder.Default.SupportedMediaTypes)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await DocumentDecoder.Default.TryDecodeAsync("placeholder"u8.ToArray(), mediaType, cts.Token));
    }

    [Fact]
    public async Task SharedDecoderAcceptsMimeParametersAndReturnsNullOnFailure()
    {
        var decoder = DocumentDecoder.Default;
        var decoded = await decoder.TryDecodeAsync(new byte[] { 0x63, 0x61, 0x66, 0xE9 }, "text/plain; charset=iso-8859-1");
        Assert.NotNull(decoded);
        Assert.Equal("text/plain", decoded.MimeType);
        Assert.Equal("café", decoded.Text);
        Assert.Null(await decoder.TryDecodeAsync("{oops}"u8.ToArray(), "application/json"));
        Assert.Null(await decoder.TryDecodeAsync("not supported"u8.ToArray(), "text/yaml"));
        Assert.Null(await decoder.TryDecodeAsync("invalid MIME type"u8.ToArray(), "text/"));
    }

    private sealed class FixtureDecoder : IContentDecoder
    {
        public IReadOnlyList<string> MediaTypes { get; } = ["text/plain"];
        public List<string> Inputs { get; } = [];

        public ValueTask<DecodedContent?> DecodeAsync(ReadOnlyMemory<byte> data, MediaTypeHeaderValue contentType, CancellationToken cancellationToken)
        {
            Inputs.Add(Encoding.UTF8.GetString(data.Span));
            return ValueTask.FromResult<DecodedContent?>(new("custom result"));
        }
    }

    private sealed class PublicStub : HttpMessageHandler
    {
        public List<Uri> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.False(request.Headers.Contains("Authorization"));
            Assert.False(request.Headers.Contains("Cookie"));
            Calls.Add(request.RequestUri!);
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/redirect"
                ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://other.example.test/report.csv") } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("a,b\n1,2", Encoding.UTF8, "text/plain") });
        }
    }

    private static async Task<WebApplication> StartAsync(ReadResourceResult bundle, byte[]? pdf = null, IContentDecoder? custom = null,
        HttpMessageHandler? publicReader = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorizationBuilder().AddPolicy("fixture", policy => policy.RequireAssertion(_ => true));
        builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: true);
        if (custom is not null) builder.Services.AddSingleton(custom);
        if (publicReader is not null) builder.Services.AddHttpClient(PublicWebResources.ClientName).ConfigurePrimaryHttpMessageHandler(() => publicReader);
        var app = builder.Build();
        app.UseCors();
        app.MapStreaikMcp();
        app.MapProtectedStreaikMcp("fixture", "fixture", session =>
        {
            session.Handlers = new McpServerHandlers
            {
                ReadResourceHandler = (request, _) => request.Params?.Uri == BundleUri
                    ? ValueTask.FromResult(bundle)
                    : throw new McpProtocolException("Fixture not found.", McpErrorCode.ResourceNotFound),
            };
            if (pdf is not null)
                session.ResourceCollection = new McpServerResourceCollection
                {
                    McpServerResource.Create(() => BlobResourceContents.FromBytes(pdf, PdfUri, "application/pdf"),
                        new McpServerResourceCreateOptions { UriTemplate = PdfUri, Name = "paper", MimeType = "application/pdf" }),
                };
        });
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> RequestAsync(WebApplication app, string endpoint, string method, string? uri = null,
        int? limit = null, string? cursor = null, string? callerKey = null)
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("Mcp-Protocol-Version", McpHosting.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (uri is not null) request.Headers.Add("Mcp-Name", uri);
        if (callerKey is not null) request.Headers.TryAddWithoutValidation("Authorization", callerKey);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        var parameters = new Dictionary<string, object>
        {
            ["_meta"] = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"] = McpHosting.ProtocolVersion,
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
                ["io.modelcontextprotocol/clientInfo"] = new { name = "Resource decoding tests", version = "1.0.0" },
            },
        };
        var metadata = (Dictionary<string, object>)parameters["_meta"];
        if (limit is not null) metadata["limit"] = limit.Value;
        if (cursor is not null) metadata["cursor"] = cursor;
        if (uri is not null) parameters["uri"] = uri;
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

    private static void AssertText(JsonElement value, string uri, string mime, string text)
    {
        Assert.Equal(uri, value.GetProperty("uri").GetString());
        Assert.Equal(mime, value.GetProperty("mimeType").GetString());
        Assert.True(value.TryGetProperty("text", out var actual), value.GetRawText());
        Assert.Equal(text, actual.GetString());
        Assert.False(value.TryGetProperty("blob", out _));
    }

    private static BlobResourceContents Blob(string name, string mime, string content) =>
        BlobResourceContents.FromBytes(Encoding.UTF8.GetBytes(content), $"test://fixtures/{name}", mime);

    private static byte[] MakePdf(int pages, bool includeText = true)
    {
        using var document = new PdfDocumentBuilder();
        var font = document.AddStandard14Font(Standard14Font.Helvetica);
        for (var i = 1; i <= pages; i++)
        {
            var page = document.AddPage(200, 200);
            if (includeText) page.AddText($"Fixture page {i}", 12, new PdfPoint(10, 150), font);
        }
        return document.Build();
    }
}

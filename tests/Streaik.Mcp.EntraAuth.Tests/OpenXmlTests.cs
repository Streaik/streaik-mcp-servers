using System.Net;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string ExcelOffice = Base + "/openxml-excel";
    private const string WordOffice = Base + "/openxml-word";
    private const string PowerPointOffice = Base + "/openxml-powerpoint";

    [Fact]
    public async Task OpenXmlExcelReviewsWritesAndProtectsCsvClearAndConditionalSave()
    {
        using var files = new OfficeGraphFiles();
        files.Set("input.csv", Encoding.UTF8.GetBytes("name,amount\nnew,7\n"));
        await using var host = await StartOfficeHost(files);
        var token = await GraphToken(host, ExcelOffice);

        const string create = "openxml_excel_new_workbook";
        var args = Tool(create, new { fileName = "Initial" });
        var pending = await CallReviewedAsync(host, ExcelOffice, token, create, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, ExcelOffice, token, create, args)).GetProperty("isError").GetBoolean());
        Assert.Equal(0, files.Writes);
        ResumeReview(args, pending, "accept", new { fileName = "Budget" });
        Assert.Equal(OfficeGraphFiles.Url("Budget.xlsx"), OfficeResultLink(await CallReviewedAsync(host, ExcelOffice, token, create, args)));

        var url = OfficeGraphFiles.Url("Budget.xlsx");
        var cell = new { url, sheet = "0", address = "C4", value = "old", type = "string" };
        OfficeResultLink(await GraphCall(host, ExcelOffice, token, "openxml_excel_set_cell", cell));
        const string import = "openxml_excel_import_csv";
        var importArgs = Tool(import, new { url, sheet = "0", csvUrl = OfficeGraphFiles.Url("input.csv"), clearBefore = true });
        var confirmation = await CallReviewedAsync(host, ExcelOffice, token, import, importArgs);
        Assert.Equal("input_required", confirmation.GetProperty("resultType").GetString());
        ResumeReview(importArgs, confirmation, "accept", new { csvUrl = OfficeGraphFiles.Url("input.csv"), confirmation = "0" });
        var mismatch = await CallReviewedAsync(host, ExcelOffice, token, import, importArgs);
        Assert.True(mismatch.GetProperty("isError").GetBoolean());
        Assert.Contains("did not match", mismatch.GetRawText());
        Assert.Equal(2, files.Writes);
        ResumeReview(importArgs, confirmation, "accept", new { csvUrl = OfficeGraphFiles.Url("input.csv"), confirmation = "Sheet1" });
        OfficeResultLink(await CallReviewedAsync(host, ExcelOffice, token, import, importArgs));
        using var workbook = SpreadsheetDocument.Open(files.Open("Budget.xlsx"), false);
        var data = workbook.WorkbookPart!.WorksheetParts.Single().Worksheet!;
        Assert.Null(data.Descendants<Cell>().SingleOrDefault(c => c.CellReference?.Value == "C4"));
        Assert.Equal(4, data.Descendants<Cell>().Count());
        Assert.Contains("new", workbook.WorkbookPart.SharedStringTablePart!.SharedStringTable!.InnerText);

        files.ForceWriteStatus = HttpStatusCode.PreconditionFailed;
        var conflict = await GraphCall(host, ExcelOffice, token, "openxml_excel_set_cell", cell);
        Assert.True(conflict.GetProperty("isError").GetBoolean());
        Assert.Contains("HTTP 412", conflict.GetRawText());
        Assert.Equal(4, files.Writes); // The rejected PUT was not retried.
    }

    [Fact]
    public async Task OpenXmlWordSavesAReopenableDocumentWithTrackedChanges()
    {
        using var files = new OfficeGraphFiles();
        await using var host = await StartOfficeHost(files);
        var token = await GraphToken(host, WordOffice);
        var url = OfficeResultLink(await GraphCall(host, WordOffice, token, "openxml_word_create_from_text",
            new { fileName = "Notes", contentType = "text/plain", content = "Hello world" }));
        OfficeResultLink(await GraphCall(host, WordOffice, token, "openxml_word_replace_text_with_track_changes",
            new { documentUrl = url, originalText = "world", replacementText = "Streaik" }));
        using var document = WordprocessingDocument.Open(files.Open("Notes.docx"), false);
        var body = document.MainDocumentPart!.Document!;
        Assert.Equal("Streaik", body.Descendants<InsertedRun>().Single().InnerText);
        Assert.Equal("world", body.Descendants<DeletedRun>().Single().InnerText);
        Assert.Equal(2, files.Writes);
    }

    [Fact]
    public async Task OpenXmlPowerPointSlideConfirmationRejectsStaleTargetsAndIsOptional()
    {
        using var files = new OfficeGraphFiles();
        await using var host = await StartOfficeHost(files);
        var token = await GraphToken(host, PowerPointOffice);
        var url = OfficeResultLink(await GraphCall(host, PowerPointOffice, token, "open_xml_power_point_new_presentation",
            new { fileName = "Slides" }));
        OfficeResultLink(await GraphCall(host, PowerPointOffice, token, "openxml_powerpoint_add_slide", new { url }));
        const string remove = "openxml_powerpoint_remove_slide";
        var args = Tool(remove, new { url, slideIndex = 0 });
        var pending = await CallReviewedAsync(host, PowerPointOffice, token, remove, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "accept", new { confirmation = "Slides.pptx / slide 0 (zero-based)" });
        files.BumpVersion("Slides.pptx");
        Assert.True((await CallReviewedAsync(host, PowerPointOffice, token, remove, args)).GetProperty("isError").GetBoolean());
        Assert.Equal(2, files.Writes);

        args = Tool(remove, new { url, slideIndex = 0 });
        pending = await CallReviewedAsync(host, PowerPointOffice, token, remove, args);
        ResumeReview(args, pending, "accept", new { confirmation = "Slides.pptx / slide 1 (zero-based)" });
        var mismatch = await CallReviewedAsync(host, PowerPointOffice, token, remove, args);
        Assert.True(mismatch.GetProperty("isError").GetBoolean());
        Assert.Contains("did not match", mismatch.GetRawText());
        Assert.Equal(2, files.Writes);
        ResumeReview(args, pending, "accept", new { confirmation = "Slides.pptx / slide 0 (zero-based)" });
        OfficeResultLink(await CallReviewedAsync(host, PowerPointOffice, token, remove, args));

        OfficeResultLink(await GraphCall(host, PowerPointOffice, token, "openxml_powerpoint_add_slide", new { url }));
        OfficeResultLink(await GraphCall(host, PowerPointOffice, token, remove, new { url, slideIndex = 0 }));
        using var presentation = PresentationDocument.Open(files.Open("Slides.pptx"), false);
        Assert.Single(presentation.PresentationPart!.Presentation!.Descendants<SlideId>());
        Assert.Equal(5, files.Writes);
    }

    private static Task<Fixture> StartOfficeHost(OfficeGraphFiles files) => Fixture.StartAsync(configureServices: services =>
        services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files));

    private static string OfficeResultLink(JsonElement result)
    {
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
        var link = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("resource_link", link.GetProperty("type").GetString());
        return link.GetProperty("uri").GetString()!;
    }

    private sealed class OfficeGraphFiles : HttpMessageHandler
    {
        private readonly Dictionary<string, (byte[] Bytes, int Version)> documents = new(StringComparer.Ordinal);
        public int Writes { get; private set; }
        public HttpStatusCode? ForceWriteStatus { get; set; }
        public void Set(string name, byte[] bytes) => documents[name] = (bytes, documents.GetValueOrDefault(name).Version + 1);
        public void BumpVersion(string name) => Set(name, documents[name].Bytes);
        public Stream Open(string name) => new MemoryStream(documents[name].Bytes);
        public static string Url(string name) => "https://contoso.sharepoint.com/Documents/" + name;

        private static string Id(string name) => name.Replace('.', '-');
        private string ETag(string name) => $"\"office-{documents[name].Version}\"";
        private HttpResponseMessage Item(string name) => GraphJson(new
        {
            name, id = Id(name), webUrl = Url(name), eTag = ETag(name), size = documents[name].Bytes.Length,
            parentReference = new { driveId = "office-drive" }, file = new { mimeType = "application/octet-stream" },
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Assert.Equal("downstream-token", request.Headers.Authorization?.Parameter);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            if (path == "/v1.0/me/drive") return GraphJson(new { id = "office-drive" });
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts[1] == "shares")
            {
                var encoded = parts[2][2..].Replace('-', '+').Replace('_', '/');
                var share = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
                return Item(Path.GetFileName(new Uri(share).AbsolutePath));
            }
            if (parts[3] == "root:")
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                Writes++;
                var fileName = parts[4].TrimEnd(':');
                Set(fileName, await request.Content!.ReadAsByteArrayAsync(ct));
                return Item(fileName);
            }
            var name = documents.Keys.Single(file => Id(file) == parts[4]);
            if (parts.Length == 5) return Item(name);
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(documents[name].Bytes) };
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(ETag(name), Assert.Single(request.Headers.IfMatch).ToString());
            Writes++;
            if (ForceWriteStatus is { } failure) return new(failure);
            Set(name, await request.Content!.ReadAsByteArrayAsync(ct));
            return Item(name);
        }
    }
}

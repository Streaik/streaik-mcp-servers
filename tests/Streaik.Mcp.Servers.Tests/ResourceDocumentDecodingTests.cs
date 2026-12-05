using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ModelContextProtocol.Protocol;
using Streaik.Decoders;

namespace Streaik.Mcp.Servers.Tests;

public sealed partial class ResourceDecodingTests
{
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string SlidesNs = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";

    [Theory]
    [InlineData("docx", "Opening paragraph\nLeft\tRight\nFinal line")]
    [InlineData("docm", "Opening paragraph\nLeft\tRight\nFinal line")]
    [InlineData("xlsx", "[Sheet: Later first]\nCafé\t\t42\n[Sheet: Earlier last]\nTRUE")]
    [InlineData("xlsm", "[Sheet: Later first]\nCafé\t\t42\n[Sheet: Earlier last]\nTRUE")]
    [InlineData("pptx", "[Slide 1]\nSecond file\n[Slide 2]\nFirst file")]
    [InlineData("pptm", "[Slide 1]\nSecond file\n[Slide 2]\nFirst file")]
    public async Task ReadDecodesModernAndMacroEnabledOffice(string extension, string expected)
    {
        var uri = "test://fixtures/office." + extension;
        var mime = DocumentMediaTypes.InferFromFileName(null, "office." + extension)!;
        var original = BlobResourceContents.FromBytes(MakeOffice(extension), uri, mime.ToUpperInvariant() + "; source=fixture");
        original.Meta = new() { ["label"] = "office" };
        await using var host = await StartAsync(new ReadResourceResult { Contents = [original] });
        var contents = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri)).GetProperty("contents");
        AssertText(contents[0], uri, "text/plain", expected);
        Assert.Equal("office", contents[0].GetProperty("_meta").GetProperty("label").GetString());
    }

    [Fact]
    public async Task SharedDecoderRejectsOversizedXmlAndDoesNotFollowExternalRelationships()
    {
        var mime = DocumentMediaTypes.InferFromFileName(null, "document.docm");
        var oversized = MakeWord(macro: true, body: "Short text<!--" + new string('x', 8 * 1024 * 1024) + "-->");
        Assert.Null(await DocumentDecoder.Default.TryDecodeAsync(oversized, mime));
        Assert.Null(await DocumentDecoder.Default.TryDecodeAsync(MakeWord(macro: true, external: true), mime));
        Assert.Null(await DocumentDecoder.Default.TryDecodeAsync(MakeWord(macro: true), "application/octet-stream"));
        Assert.Null(DocumentMediaTypes.InferFromFileName("image/png", "filename.docm"));
        Assert.Null(DocumentMediaTypes.InferFromFileName("application/octet-stream", "filename.doc"));
    }

    [Fact]
    public async Task ReadDecodesEpubInSpineOrder()
    {
        var ebook = ZipParts(
            ("mimetype", "application/epub+zip"),
            ("META-INF/container.xml", """
                <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles>
                  <rootfile full-path="Book/content.opf" media-type="application/oebps-package+xml"/>
                </rootfiles></container>
                """),
            ("Book/content.opf", """
                <package xmlns="http://www.idpf.org/2007/opf"><manifest>
                  <item id="b" href="b.xhtml" media-type="application/xhtml+xml"/>
                  <item id="a" href="a.xhtml" media-type="application/xhtml+xml"/>
                  <item id="n" href="nav.xhtml" media-type="application/xhtml+xml"/>
                </manifest><spine><itemref idref="a"/><itemref idref="b"/><itemref idref="n" linear="no"/></spine></package>
                """),
            ("Book/b.xhtml", "<p>Then B</p>"), ("Book/a.xhtml", "<p>First &amp; A</p><script>ignore</script>"),
            ("Book/nav.xhtml", "<p>Not in linear reading order</p>"));
        const string uri = "test://fixtures/book.epub";
        await using var host = await StartAsync(new ReadResourceResult { Contents = [BlobResourceContents.FromBytes(ebook, uri, "application/epub+zip")] });
        var result = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri));
        AssertText(result.GetProperty("contents")[0], uri, "text/plain", "First & A\n\nThen B");
    }

    [Fact]
    public async Task ReadIncludesDirectOfficeAndPdfAttachmentsButDoesNotDecodeAttachedEmails()
    {
        // Unread package payload forces this MSG attachment into regular CFB sectors rather than the mini-stream.
        var word = MakeWord(macro: true, padForCompoundFixture: true);
        var pdf = MakePdf(1);
        var msg = Msg("Outer MSG body", "", ("word.docm", word), ("pages.pdf", pdf),
            ("broken.pptm", "not a slide deck"u8.ToArray()), ("nested.msg", Msg("Never read nested MSG", "")));
        var nestedEml = Eml("Nested EML", "Never read nested EML", ("hidden.docm", word));
        var eml = Eml("Outer EML", "Outer EML body", ("word.docm", word), ("broken.pptm", "not a slide deck"u8.ToArray()),
            ("pages.pdf", pdf), ("nested.msg", msg), ("nested.eml", nestedEml));
        const string emlUri = "test://fixtures/mail.eml";
        const string msgUri = "test://fixtures/mail.msg";
        await using var host = await StartAsync(new ReadResourceResult
        {
            Contents = [BlobResourceContents.FromBytes(eml, emlUri, "message/rfc822"), BlobResourceContents.FromBytes(msg, msgUri, "application/vnd.ms-outlook")],
        });
        var contents = Result(await RequestAsync(host, "/fixture", "resources/read", BundleUri)).GetProperty("contents");
        const string attachments = "\n\n[Attachment: word.docm]\nOpening paragraph\nLeft\tRight\nFinal line\n\n[Attachment: pages.pdf]\nFixture page 1";
        AssertText(contents[0], emlUri, "text/plain", "Subject: Outer EML\n\nOuter EML body" + attachments);
        AssertText(contents[1], msgUri, "text/plain", "Subject: Outlook fixture\n\nOuter MSG body" + attachments);
    }

    [Fact]
    public async Task SharedMsgDecoderReadsHtmlWhenPlainBodyIsMissing()
    {
        var result = await DocumentDecoder.Default.TryDecodeAsync(Msg(null, "<p>Résumé &amp; updates</p><script>hide me</script>"), "application/x-msg");
        Assert.NotNull(result);
        Assert.Equal("Subject: Outlook fixture\n\nRésumé & updates", result.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedMsgDecoderReadsRtfFallback(bool compressed)
    {
        var rtf = "{\\rtf1\\ansi Outlook RTF body}"u8.ToArray();
        // The first token references the 11-byte RTF prefix at the start of the LZFu dictionary.
        var payload = compressed ? new byte[] { 1, 0, 9 }.Concat(rtf.Skip(11).Take(7))
            .Concat(rtf.Skip(18).Chunk(8).SelectMany(chunk => new byte[] { 0 }.Concat(chunk))).ToArray() : rtf;
        var wrapped = new byte[16 + payload.Length];
        WriteInt(wrapped, 0, wrapped.Length - 4);
        WriteInt(wrapped, 4, rtf.Length);
        WriteInt(wrapped, 8, compressed ? 0x75465A4C : 0x414C454D);
        payload.CopyTo(wrapped, 16);
        var msg = Compound(new("Root Entry", Children: [
            new("__properties_version1.0", new byte[32]), new("__substg1.0_10090102", wrapped),
        ]));
        var result = await DocumentDecoder.Default.TryDecodeAsync(msg, "application/vnd.ms-outlook");
        Assert.NotNull(result);
        Assert.Equal("Outlook RTF body", result.Text);
    }

    [Fact]
    public async Task PublicReadUsesDocumentFileNameOnlyForGenericMime()
    {
        using var upstream = new GenericOfficeResponse(MakeWord(macro: true));
        await using var host = await StartAsync(new ReadResourceResult(), publicReader: upstream);
        const string source = "https://files.example.test/download";
        var result = Result(await RequestAsync(host, "/modelcontext-utils", "resources/read", source));
        AssertText(result.GetProperty("contents")[0], source, "text/plain", "Opening paragraph\nLeft\tRight\nFinal line");
        result = Result(await RequestAsync(host, "/modelcontext-utils", "resources/read", source + "?as=opaque"));
        var content = result.GetProperty("contents")[0];
        Assert.Equal("image/png", content.GetProperty("mimeType").GetString());
        Assert.True(content.TryGetProperty("blob", out _));
    }

    private sealed class GenericOfficeResponse(byte[] document) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(document);
            content.Headers.ContentType = new MediaTypeHeaderValue(request.RequestUri!.Query.Length == 0 ? "application/octet-stream" : "image/png");
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = "brief.DOCM" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static byte[] MakeOffice(string extension) => extension switch
    {
        "docx" or "docm" => MakeWord(extension == "docm"),
        "xlsx" or "xlsm" => OfficePackage("xl/workbook.xml", extension == "xlsm", "spreadsheetml.sheet", "excel.sheet",
            $"""
            <workbook xmlns="{SheetNs}" xmlns:r="{Rel}"><sheets>
              <sheet name="Later first" sheetId="2" r:id="b"/><sheet name="Earlier last" sheetId="1" r:id="a"/>
            </sheets></workbook>
            """,
            ("xl/_rels/workbook.xml.rels", Relations(Relation("a", "worksheet", "a.xml"), Relation("b", "worksheet", "b.xml"),
                Relation("strings", "sharedStrings", "strings.xml"))),
            ("xl/a.xml", $"<worksheet xmlns=\"{SheetNs}\"><sheetData><row><c r=\"A1\" t=\"b\"><v>1</v></c></row></sheetData></worksheet>"),
            ("xl/b.xml", $"<worksheet xmlns=\"{SheetNs}\"><sheetData><row><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"C1\"><f>34+8</f><v>42</v></c></row></sheetData></worksheet>"),
            ("xl/strings.xml", $"<sst xmlns=\"{SheetNs}\"><si><r><t>Ca</t></r><r><t>fé</t></r></si></sst>")),
        "pptx" or "pptm" => OfficePackage("ppt/presentation.xml", extension == "pptm", "presentationml.presentation", "powerpoint.presentation",
            $"<presentation xmlns=\"{SlidesNs}\" xmlns:r=\"{Rel}\"><sldIdLst><sldId id=\"257\" r:id=\"b\"/><sldId id=\"256\" r:id=\"a\"/></sldIdLst></presentation>",
            ("ppt/_rels/presentation.xml.rels", Relations(Relation("a", "slide", "slides/a.xml"), Relation("b", "slide", "slides/b.xml"))),
            ("ppt/slides/a.xml", Slide("First file")), ("ppt/slides/b.xml", Slide("Second file"))),
        _ => throw new ArgumentException("Unrecognized fixture format", nameof(extension)),
    };

    private static string Slide(string text) => $"<p:sld xmlns:p=\"{SlidesNs}\" xmlns:a=\"{DrawingNs}\"><p:cSld><p:spTree><p:sp><p:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>";

    private static byte[] MakeWord(bool macro, string? body = null, bool external = false, bool padForCompoundFixture = false) =>
        OfficePackage("word/document.xml", macro, "wordprocessingml.document", "word.document",
            $"""
            <w:document xmlns:w="{WordNs}"><w:body>
              <w:p><w:r><w:t>{body ?? "Opening paragraph"}</w:t></w:r></w:p>
              <w:tbl><w:tr><w:tc><w:p><w:r><w:t>Left</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>Right</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
              <w:p><w:r><w:t>Final line</w:t></w:r></w:p>
            </w:body></w:document>
            """, external, padForCompoundFixture ? [("word/fixturePadding.bin", new string('x', 4096))] : []);

    private static byte[] OfficePackage(string main, bool macro, string family, string macroFamily, string xml, params (string Path, string Text)[] parts) =>
        OfficePackage(main, macro, family, macroFamily, xml, false, parts);

    private static byte[] OfficePackage(string main, bool macro, string family, string macroFamily, string xml, bool external, params (string Path, string Text)[] parts)
    {
        var type = macro ? $"application/vnd.ms-{macroFamily}.macroEnabled.main+xml" : $"application/vnd.openxmlformats-officedocument.{family}.main+xml";
        return ZipParts([
            ("[Content_Types].xml", $"<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Override PartName=\"/{main}\" ContentType=\"{type}\"/></Types>"),
            ("_rels/.rels", Relations(Relation("office", "officeDocument", external ? "https://example.test/not-fetched" : main, external))),
            (main, xml), .. parts, .. (macro ? new[] { (main[..main.IndexOf('/')] + "/vbaProject.bin", "Never read or execute VBA") } : []),
        ]);
    }

    private static string Relation(string id, string type, string target, bool external = false) =>
        $"<Relationship Id=\"{id}\" Type=\"{Rel}/{type}\" Target=\"{target}\"{(external ? " TargetMode=\"External\"" : "")}/>";

    private static string Relations(params string[] entries) =>
        $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{string.Concat(entries)}</Relationships>";

    private static byte[] ZipParts(params (string Path, string Text)[] parts)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in parts)
            {
                using var output = zip.CreateEntry(path, path.EndsWith("/fixturePadding.bin", StringComparison.Ordinal)
                    ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open();
                output.Write(Encoding.UTF8.GetBytes(text));
            }
        return stream.ToArray();
    }

    private static byte[] Eml(string subject, string body, params (string Name, byte[] Data)[] attachments)
    {
        var boundary = "fixture-" + subject.Replace(' ', '-');
        var message = new StringBuilder($"Subject: {subject}\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary={boundary}\r\n\r\n--{boundary}\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{body}\r\n");
        foreach (var (name, data) in attachments)
        {
            var attachedMessage = name.EndsWith(".eml", StringComparison.Ordinal);
            var mime = attachedMessage ? "message/rfc822" : name.EndsWith(".pdf", StringComparison.Ordinal) ? "application/pdf" : "application/octet-stream";
            message.Append($"--{boundary}\r\nContent-Type: {mime}\r\nContent-Disposition: attachment; filename={name}\r\n");
            if (attachedMessage) message.Append("\r\n").Append(Encoding.UTF8.GetString(data)).Append("\r\n");
            else message.Append("Content-Transfer-Encoding: base64\r\n\r\n").Append(Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks)).Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(message.Append($"--{boundary}--\r\n").ToString());
    }

    private static byte[] Msg(string? body, string html, params (string Name, byte[] Data)[] attachments)
    {
        var children = new List<CompoundFixtureEntry> { new("__properties_version1.0", new byte[32]),
            new("__substg1.0_0037001F", Unicode("Outlook fixture")) };
        if (body is not null) children.Add(new("__substg1.0_1000001F", Unicode(body)));
        if (html.Length != 0) children.Add(new("__substg1.0_10130102", Encoding.UTF8.GetBytes(html)));
        for (var i = 0; i < attachments.Length; i++)
            children.Add(new($"__attach_version1.0_#{i:X8}", Children: [
                new("__substg1.0_3707001F", Unicode(attachments[i].Name)), new("__substg1.0_37010102", attachments[i].Data),
            ]));
        return Compound(new("Root Entry", Children: children));
    }

    private sealed record CompoundFixtureEntry(string Name, byte[]? Data = null, IReadOnlyList<CompoundFixtureEntry>? Children = null);
    private sealed record DirectoryFixtureEntry(CompoundFixtureEntry Entry)
    {
        public int Child = -1, Right = -1, First = -2, Length;
    }

    private static byte[] Compound(CompoundFixtureEntry root)
    {
        var nodes = new List<DirectoryFixtureEntry>();
        var sectors = new List<byte[]>();
        var fat = new List<int>();
        var miniFat = new List<int>();
        using var mini = new MemoryStream();
        Flatten(root);
        foreach (var node in nodes)
        {
            if (node.Entry.Data is not { Length: > 0 } stream) continue;
            node.Length = stream.Length;
            if (stream.Length >= 4096) { node.First = Allocate(stream); continue; }
            node.First = miniFat.Count;
            for (var offset = 0; offset < stream.Length; offset += 64)
            {
                var count = Math.Min(64, stream.Length - offset);
                mini.Write(stream, offset, count);
                mini.Write(new byte[64 - count]);
                miniFat.Add(offset + count == stream.Length ? -2 : miniFat.Count + 1);
            }
        }
        nodes[0].First = Allocate(mini.ToArray());
        nodes[0].Length = (int)mini.Length;
        var miniTable = Table(miniFat);
        var miniSector = Allocate(miniTable);
        var directory = new byte[(nodes.Count + 3) / 4 * 512];
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var offset = i * 128;
            var name = Unicode(node.Entry.Name);
            name.CopyTo(directory, offset);
            BinaryPrimitives.WriteUInt16LittleEndian(directory.AsSpan(offset + 64), (ushort)name.Length);
            directory[offset + 66] = i == 0 ? (byte)5 : node.Entry.Data is null ? (byte)1 : (byte)2;
            directory[offset + 67] = 1;
            WriteInt(directory, offset + 68, -1);
            WriteInt(directory, offset + 72, node.Right);
            WriteInt(directory, offset + 76, node.Child);
            WriteInt(directory, offset + 116, node.First);
            WriteInt(directory, offset + 120, node.Length);
        }
        var dirSector = Allocate(directory);
        var fatSector = sectors.Count;
        fat.Add(-3);
        Assert.True(fat.Count <= 128);
        sectors.Add(Table(fat));
        var header = new byte[512];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
        header[24] = 0x3E; header[26] = 3; header[28] = 0xFE; header[29] = 0xFF; header[30] = 9; header[32] = 6;
        WriteInt(header, 44, 1);
        WriteInt(header, 48, dirSector);
        WriteInt(header, 56, 4096);
        WriteInt(header, 60, miniSector);
        WriteInt(header, 64, miniTable.Length / 512);
        WriteInt(header, 68, -2);
        header.AsSpan(76).Fill(0xFF);
        WriteInt(header, 76, fatSector);
        return header.Concat(sectors.SelectMany(s => s)).ToArray();

        int Flatten(CompoundFixtureEntry entry)
        {
            var index = nodes.Count;
            var node = new DirectoryFixtureEntry(entry);
            nodes.Add(node);
            var previous = -1;
            foreach (var child in entry.Children ?? [])
            {
                var id = Flatten(child);
                if (previous == -1) node.Child = id; else nodes[previous].Right = id;
                previous = id;
            }
            return index;
        }

        int Allocate(byte[] bytes)
        {
            if (bytes.Length == 0) return -2;
            var first = sectors.Count;
            for (var offset = 0; offset < bytes.Length; offset += 512)
            {
                var count = Math.Min(512, bytes.Length - offset);
                var sector = new byte[512];
                bytes.AsSpan(offset, count).CopyTo(sector);
                sectors.Add(sector);
                fat.Add(offset + count == bytes.Length ? -2 : sectors.Count);
            }
            return first;
        }
    }

    private static byte[] Table(List<int> entries)
    {
        var bytes = new byte[(entries.Count + 127) / 128 * 512];
        bytes.AsSpan().Fill(0xFF);
        for (var i = 0; i < entries.Count; i++) WriteInt(bytes, i * 4, entries[i]);
        return bytes;
    }

    private static void WriteInt(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
    private static byte[] Unicode(string value) => Encoding.Unicode.GetBytes(value + '\0');
}

using System.Net;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Servers;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    [Fact]
    public async Task GraphMailSearchUsesDelegationAndReturnsStructuredMessages()
    {
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("GET", call.Method);
            Assert.Equal("/beta/me/messages", call.Uri.AbsolutePath);
            Assert.Contains("quarterly", Uri.UnescapeDataString(call.Uri.Query));
            return GraphJson(new { value = new[] { new { id = "mail-1", subject = "Quarterly report" } } });
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, Mail);
        var result = await GraphCall(host, Mail, token, "graph_outlook_mail_search", new { query = "quarterly", top = 3 });
        Assert.Equal("Quarterly report", result.GetProperty("structuredContent").GetProperty("value")[0].GetProperty("subject").GetString());
        Assert.Equal("downstream-token", Assert.Single(graph.Calls).Bearer);
        Assert.Equal(McpCatalog.Servers["microsoft-outlook-mail"].Obo![GraphReads.Target], host.Entra.LastForm["scope"].ToString());
        host.Entra.DenyObo = true;
        var denied = await GraphCall(host, Mail, token, "graph_outlook_mail_search", new { query = "quarterly" });
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Single(graph.Calls);
        var wrongRoute = await host.McpAsync(Base + "/microsoft-onenote", token, "tools/call", "graph_onenote_create_notebook",
            Tool("graph_onenote_create_notebook", new { displayName = "Not authorized" }));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongRoute.StatusCode);
    }

    [Fact]
    public async Task OutlookMailKeepsDraftOnlyOperationsAndReplyActionsSeparate()
    {
        using var graph = new ToolGraphStub(call => (call.Method, call.Uri.AbsolutePath) switch
        {
            ("GET", "/beta/me/messages/received-1") => GraphJson(new { id = "received-1", isDraft = false }),
            ("GET", "/beta/me/messages/draft-1") => GraphJson(new { id = "draft-1", isDraft = true, subject = "Draft" }),
            ("POST", "/beta/me/messages/draft-1/send") => new(HttpStatusCode.Accepted),
            ("POST", "/beta/me/messages/received-1/createReplyAll") => GraphJson(new { id = "reply-draft", isDraft = true }, HttpStatusCode.Created),
            ("POST", "/beta/me/messages/received-1/replyAll") => new(HttpStatusCode.Accepted),
            _ => throw new InvalidOperationException("Unexpected Graph request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, Mail);

        var notDraft = await GraphCall(host, Mail, token, "graph_outlook_mail_send_draft", new { draftId = "received-1" });
        Assert.True(notDraft.GetProperty("isError").GetBoolean());
        Assert.Equal("GET", Assert.Single(graph.Calls).Method);
        var sent = await GraphCall(host, Mail, token, "graph_outlook_mail_send_draft", new { draftId = "draft-1" });
        Assert.Equal("draft-1", sent.GetProperty("structuredContent").GetProperty("draftId").GetString());
        var draft = await GraphCall(host, Mail, token, "graph_outlook_mail_create_reply_draft",
            new { messageId = "received-1", replyType = "ReplyAll", comment = "Draft reply" });
        Assert.Equal("reply-draft", draft.GetProperty("structuredContent").GetProperty("id").GetString());
        var reply = await GraphCall(host, Mail, token, "graph_outlook_mail_reply",
            new { messageId = "received-1", replyType = "ReplyAll", content = "Reply" });
        Assert.Equal("resource", reply.GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal(5, graph.Calls.Count);
    }

    [Fact]
    public async Task OutlookDraftReviewAdvertisesAndSubmitsMultilineBody()
    {
        using var graph = new ToolGraphStub(call => (call.Method, call.Uri.AbsolutePath) switch
        {
            ("GET", "/beta/me/messages/draft-1") => GraphJson(new { id = "draft-1", isDraft = true }),
            ("PATCH", "/beta/me/messages/draft-1") => GraphJson(new { id = "draft-1", isDraft = true }),
            _ => throw new InvalidOperationException("Unexpected Graph request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, Mail);
        const string tool = "graph_outlook_mail_update_draft";
        var call = Tool(tool, new { draftId = "draft-1", body = "Original\nBody", subject = "Subject" });
        var pending = await Call();
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Equal("GET", Assert.Single(graph.Calls).Method);
        var input = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject());
        var fields = input.Value.GetProperty("params").GetProperty("requestedSchema").GetProperty("properties");
        Assert.Equal(int.MaxValue, fields.GetProperty("body").GetProperty("maxLength").GetInt32());
        Assert.Equal("Original\nBody", fields.GetProperty("body").GetProperty("default").GetString());
        Assert.False(fields.GetProperty("subject").TryGetProperty("maxLength", out _));

        const string reviewed = "Reviewed\nBody";
        call["requestState"] = pending.GetProperty("requestState").GetString()!;
        call["inputResponses"] = new Dictionary<string, object> { [input.Name] = new { action = "accept", content = new { body = reviewed } } };
        var result = await Call();
        Assert.False(IsError(result), result.GetRawText());
        using var payload = JsonDocument.Parse(Assert.Single(graph.Calls, entry => entry.Method == "PATCH").Body!);
        Assert.Equal(reviewed, payload.RootElement.GetProperty("body").GetProperty("content").GetString());

        async Task<JsonElement> Call() => Result(await ReadRpc(await host.McpAsync(Mail, token, "tools/call", tool, call, FormCapability)));
    }

    [Fact]
    public async Task MailMovePreviewsResolvedFolderForClientsThatSupportForms()
    {
        using var graph = new ToolGraphStub(call => (call.Method, call.Uri.AbsolutePath) switch
        {
            ("GET", "/beta/me/mailFolders/archive") => GraphJson(new { id = "folder-1", displayName = "Archive" }),
            ("GET", "/beta/me/messages/mail-1" or "/beta/me/messages/mail-2") => GraphJson(new { id = "mail-1", subject = "Message to review" }),
            ("POST", "/beta/me/messages/mail-1/move") => GraphJson(new { id = "moved-1" }, HttpStatusCode.Created),
            _ => throw new InvalidOperationException("Unexpected Graph request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, Mail);
        const string name = "graph_outlook_mail_move_to_folder";
        var args = new { messageId = "mail-1", destinationFolderId = "archive", destinationFolderDisplayName = "Archive" };
        var parameters = Tool(name, args);
        var capabilities = new { elicitation = new { form = new { } } };
        Task<HttpResponseMessage> CallAsync() => host.McpAsync(Mail, token, "tools/call", name, parameters, capabilities);
        var pending = (await ReadRpc(await CallAsync())).GetProperty("result");
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Contains("Message to review", pending.GetRawText());
        Assert.All(graph.Calls, call => Assert.Equal("GET", call.Method));
        var key = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject()).Name;
        parameters["requestState"] = pending.GetProperty("requestState").GetString()!;
        foreach (var action in new[] { "decline", "cancel" })
        {
            parameters["inputResponses"] = new Dictionary<string, object> { [key] = new { action } };
            Assert.True((await ReadRpc(await CallAsync())).GetProperty("result").GetProperty("isError").GetBoolean());
        }
        parameters["inputResponses"] = new Dictionary<string, object> { [key] = new { action = "accept", content = new { } } };
        parameters["arguments"] = new { messageId = "mail-2", destinationFolderId = "archive", destinationFolderDisplayName = "Archive" };
        Assert.True((await ReadRpc(await CallAsync())).GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.All(graph.Calls, call => Assert.Equal("GET", call.Method));
        parameters["arguments"] = args;
        var moved = (await ReadRpc(await CallAsync())).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("moved-1", moved.GetProperty("messages")[0].GetProperty("movedMessageId").GetString());
        using var body = JsonDocument.Parse(Assert.Single(graph.Calls, call => call.Method == "POST").Body!);
        Assert.Equal("folder-1", body.RootElement.GetProperty("destinationId").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WritesProceedWithoutFormCapability(bool urlOnly)
    {
        using var graph = new ToolGraphStub(call => (call.Method, call.Uri.AbsolutePath) switch
        {
            ("GET", "/beta/me/mailFolders/archive") => GraphJson(new { id = "folder-1", displayName = "Archive" }),
            ("GET", "/beta/me/messages/mail-1") => GraphJson(new { id = "mail-1", subject = "Message" }),
            ("POST", "/beta/me/messages/mail-1/move") => GraphJson(new { id = "moved-1" }, HttpStatusCode.Created),
            ("DELETE", "/beta/me/events/event-1" or "/beta/me/onenote/pages/page-1") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException("Unexpected Graph request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var caps = urlOnly ? new { elicitation = new { url = new { } } } : null;
        foreach (var (endpoint, name, args) in new (string, string, object)[]
        {
            (Mail, "graph_outlook_mail_move_to_folder", new { messageId = "mail-1", destinationFolderId = "archive" }),
            (Base + "/microsoft-outlook-calendar", "graph_outlook_calendar_delete_event", new { eventId = "event-1" }),
            (Base + "/microsoft-onenote", "graph_onenote_delete_page", new { pageId = "page-1" }),
        })
        {
            var token = await GraphToken(host, endpoint);
            var rpc = await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", name, Tool(name, args), caps));
            var result = rpc.GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
            Assert.False(result.TryGetProperty("inputRequests", out _), result.GetRawText());
        }
        using var moved = JsonDocument.Parse(Assert.Single(graph.Calls, call => call.Method == "POST").Body!);
        Assert.Equal("folder-1", moved.RootElement.GetProperty("destinationId").GetString());
        Assert.Equal(2, graph.Calls.Count(call => call.Method == "DELETE"));
    }

    [Fact]
    public async Task CalendarPreservesAttendeesTimeZonesAndOmittedPatchFields()
    {
        using var graph = new ToolGraphStub(call =>
        {
            using var json = JsonDocument.Parse(call.Body!);
            if (call.Method == "POST")
            {
                Assert.Equal("/beta/me/events", call.Uri.AbsolutePath);
                Assert.Equal("W. Europe Standard Time", json.RootElement.GetProperty("start").GetProperty("timeZone").GetString());
                Assert.Equal("guest@example.test", json.RootElement.GetProperty("attendees")[0].GetProperty("emailAddress").GetProperty("address").GetString());
            }
            else
            {
                Assert.Equal("PATCH", call.Method);
                Assert.Equal("/beta/me/events/event-1", call.Uri.AbsolutePath);
                Assert.Equal("Changed", json.RootElement.GetProperty("subject").GetString());
                Assert.False(json.RootElement.TryGetProperty("attendees", out _));
                Assert.False(json.RootElement.TryGetProperty("start", out _));
                Assert.False(json.RootElement.TryGetProperty("body", out _));
            }
            return GraphJson(new { id = "event-1" });
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        const string endpoint = Base + "/microsoft-outlook-calendar";
        var token = await GraphToken(host, endpoint);
        var created = await GraphCall(host, endpoint, token, "graph_outlook_calendar_create_calendar_event", new
        {
            subject = "Planning", startDateTime = "2026-12-02T09:30:00", endDateTime = "2026-12-02T10:00:00",
            timeZone = "W. Europe Standard Time", attendees = "guest@example.test",
        });
        Assert.Equal("event-1", created.GetProperty("structuredContent").GetProperty("id").GetString());
        var updated = await GraphCall(host, endpoint, token, "graph_outlook_calendar_update_event", new { eventId = "event-1", subject = "Changed" });
        Assert.Equal("event-1", updated.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Equal(2, graph.Calls.Count);
    }

    [Fact]
    public async Task CalendarEventDeletionWaitsForMatchingFormAndKeepsTargetFixed()
    {
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("DELETE", call.Method);
            Assert.Equal("/beta/me/events/event-1", call.Uri.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        const string endpoint = Base + "/microsoft-outlook-calendar";
        const string name = "graph_outlook_calendar_delete_event";
        var token = await GraphToken(host, endpoint);
        var capabilities = new { elicitation = new { form = new { } } };
        var parameters = Tool(name, new { eventId = "event-1" });
        Task<HttpResponseMessage> CallAsync() => host.McpAsync(endpoint, token, "tools/call", name, parameters, capabilities);
        var first = (await ReadRpc(await CallAsync())).GetProperty("result");
        Assert.Equal("input_required", first.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        var input = Assert.Single(first.GetProperty("inputRequests").EnumerateObject());
        var field = Assert.Single(input.Value.GetProperty("params").GetProperty("requestedSchema").GetProperty("required").EnumerateArray()).GetString()!;
        parameters["requestState"] = first.GetProperty("requestState").GetString()!;
        foreach (var (action, answer) in new[] { ("decline", "event-1"), ("cancel", "event-1"), ("accept", "wrong") })
        {
            parameters["inputResponses"] = Form(action, answer);
            Assert.True((await ReadRpc(await CallAsync())).GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Empty(graph.Calls);
        }

        parameters["inputResponses"] = Form("accept", "event-1");
        parameters["arguments"] = new { eventId = "event-2" };
        Assert.True((await ReadRpc(await CallAsync())).GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);
        parameters["arguments"] = new { eventId = "event-1" };
        var result = (await ReadRpc(await CallAsync())).GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
        Assert.Single(graph.Calls);

        Dictionary<string, object> Form(string action, string answer) => new()
        {
            [input.Name] = new { action, content = new Dictionary<string, string> { [field] = answer } },
        };
    }

    [Fact]
    public async Task OneNotePageAndCopyUseGraphRequiredWireFormats()
    {
        using var graph = new ToolGraphStub(call =>
        {
            if (call.Uri.AbsolutePath.EndsWith("/pages", StringComparison.Ordinal))
            {
                Assert.Equal("POST", call.Method);
                Assert.Equal("/beta/me/onenote/sections/section-1/pages", call.Uri.AbsolutePath);
                Assert.Equal("text/html", call.ContentType);
                Assert.Contains("<title>Tea &amp; coffee</title>", call.Body);
                Assert.Contains("<p>Notes</p>", call.Body);
                return GraphJson(new { id = "page-1", title = "Tea & coffee" }, HttpStatusCode.Created);
            }
            if (call.Uri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
            {
                Assert.Equal("PATCH", call.Method);
                Assert.Equal("/beta/me/onenote/pages/page-1/content", call.Uri.AbsolutePath);
                using var body = JsonDocument.Parse(call.Body!);
                Assert.Equal("append", body.RootElement[0].GetProperty("action").GetString());
                Assert.Equal("body", body.RootElement[0].GetProperty("target").GetString());
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            Assert.Equal("/beta/me/onenote/notebooks/book-1/copyNotebook", call.Uri.AbsolutePath);
            using var json = JsonDocument.Parse(call.Body!);
            Assert.Equal("group-1", json.RootElement.GetProperty("groupId").GetString());
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Add("Operation-Location", "https://graph.microsoft.com/beta/me/onenote/operations/op-1");
            return response;
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        const string endpoint = Base + "/microsoft-onenote";
        var token = await GraphToken(host, endpoint);
        var created = await GraphCall(host, endpoint, token, "graph_onenote_create_page",
            new { sectionId = "section-1", title = "Tea & coffee", content = "<p>Notes</p>" });
        Assert.Equal("page-1", created.GetProperty("structuredContent").GetProperty("id").GetString());
        var patched = await GraphCall(host, endpoint, token, "graph_onenote_update_page_content",
            new { pageId = "page-1", action = "append", target = "body", content = "<p>More</p>" });
        Assert.Equal("OneNote page content updated.", patched.GetProperty("content")[0].GetProperty("text").GetString());
        var copy = await GraphCall(host, endpoint, token, "graph_onenote_copy_notebook",
            new { notebookId = "book-1", groupId = "group-1", renameAs = "Shared notebook" });
        Assert.Equal("op-1", copy.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Equal(3, graph.Calls.Count);
    }

    [Fact]
    public async Task CalendarAttachmentDownloadsWithoutForwardingGraphBearer()
    {
        using var files = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            if (call.Uri.AbsolutePath.StartsWith("/v1.0/shares/", StringComparison.Ordinal))
                return GraphJson(new { id = "item", name = "Agenda.txt", file = new { mimeType = "text/plain" }, parentReference = new { driveId = "drive" } });
            Assert.Equal("/v1.0/drives/drive/items/item/content", call.Uri.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://streaik.sharepoint.com/download") } };
        });
        using var downloads = new ToolGraphStub(call =>
        {
            Assert.Null(call.Bearer);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Agenda") };
        });
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("/beta/me/events/event-1/attachments", call.Uri.AbsolutePath);
            Assert.Equal("POST", call.Method);
            using var body = JsonDocument.Parse(call.Body!);
            Assert.Equal("Agenda.txt", body.RootElement.GetProperty("name").GetString());
            Assert.Equal("QWdlbmRh", body.RootElement.GetProperty("contentBytes").GetString());
            return GraphJson(new Dictionary<string, string>
            {
                ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = "attachment-1", ["name"] = "Agenda.txt",
            }, HttpStatusCode.Created);
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
        {
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files);
            services.AddHttpClient("mcp-graph-file-download").ConfigurePrimaryHttpMessageHandler(() => downloads);
        });
        const string endpoint = Base + "/microsoft-outlook-calendar";
        var token = await GraphToken(host, endpoint);
        const string tool = "graph_outlook_calendar_add_event_attachment";
        var result = await GraphCall(host, endpoint, token, tool, new { eventId = "event-1", fileUrl = "https://1drv.ms/test" });
        Assert.Equal("attachment-1", result.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Contains("https://graph.microsoft.com/Files.ReadWrite", host.Entra.LastForm["scope"].ToString());
        Assert.True((await GraphCall(host, endpoint, token, tool, new { eventId = "event-1", fileUrl = "https://example.test/file" }))
            .GetProperty("isError").GetBoolean());
        Assert.Equal(2, files.Calls.Count);
        Assert.Single(downloads.Calls);
        Assert.Single(graph.Calls);
    }

    private static async Task<string> GraphToken(Fixture host, string endpoint) =>
        await ReadWrapped(await host.TokenAsync("default", Exchange(host.Jwt(DefaultApp, Spa), endpoint)));

    private static async Task<JsonElement> GraphCall(Fixture host, string endpoint, string token, string name, object args) =>
        (await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", name, Tool(name, args)))).GetProperty("result");

    private static HttpResponseMessage GraphJson(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body) };

    private sealed record ToolGraphCall(string Method, Uri Uri, string? Bearer, string? Body, string? ContentType, string? IfMatch);

    private sealed class ToolGraphStub(Func<ToolGraphCall, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<ToolGraphCall> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = new ToolGraphCall(request.Method.Method, request.RequestUri!, request.Headers.Authorization?.Parameter,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken), request.Content?.Headers.ContentType?.MediaType,
                request.Headers.TryGetValues("If-Match", out var values) ? string.Join(",", values) : null);
            lock (Calls) Calls.Add(call);
            return respond(call);
        }
    }

    private static string CanonicalToolHash(JsonElement tool)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            Write(tool, writer, root: true);
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));

        static void Write(JsonElement value, Utf8JsonWriter writer, bool root = false)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var prop in value.EnumerateObject().Where(prop => !root || prop.Name != "icons").OrderBy(prop => prop.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    Write(prop.Value, writer);
                }
                writer.WriteEndObject();
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Write(item, writer);
                writer.WriteEndArray();
            }
            else value.WriteTo(writer);
        }
    }
}

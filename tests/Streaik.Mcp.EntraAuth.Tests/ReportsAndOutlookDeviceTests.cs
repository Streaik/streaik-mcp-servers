using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string ReportsEndpoint = Base + "/microsoft-reports";
    private const string SettingsEndpoint = Base + "/microsoft-outlook-settings";
    private const string UtilsEndpoint = Base + "/microsoft-outlook-utils";
    private const string DeviceEndpoint = Base + "/microsoft-device-management";

    [Theory]
    [InlineData("https://reports.office.com/data/download/report-id", true)]
    [InlineData("https://reports.office.com.example.test/data/download/report-id", false)]
    public async Task ReportsDownloadOnlyFromMicrosoftWithoutForwardingTheGraphToken(string location, bool allowed)
    {
        using var graph = new ToolGraphStub(call => call.Uri.Host == "graph.microsoft.com"
            ? new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } }
            : new(HttpStatusCode.OK) { Content = new StringContent("Date,Count\n2026-11-30,42", System.Text.Encoding.UTF8, "text/csv") });
        await using var host = await Fixture.StartAsync(graphReads: graph);
        var token = await GraphToken(host, ReportsEndpoint);
        const string uri = "https://graph.microsoft.com/beta/reports/getTeamsUserActivityCounts(period='D30')";
        var rpc = await ReadRpc(await host.McpAsync(ReportsEndpoint, token, "resources/read", uri, new() { ["uri"] = uri }));
        Assert.Equal("downstream-token", graph.Calls[0].Bearer);
        if (!allowed)
        {
            Assert.True(rpc.TryGetProperty("error", out _));
            Assert.Single(graph.Calls);
            return;
        }
        var download = Assert.Single(graph.Calls, call => call.Uri.Host == "reports.office.com");
        Assert.Null(download.Bearer);
        var content = rpc.GetProperty("result").GetProperty("contents")[0];
        Assert.Equal(uri, content.GetProperty("uri").GetString());
        Assert.Equal("text/csv", content.GetProperty("mimeType").GetString());
        Assert.Contains("2026-11-30,42", content.GetProperty("text").GetString());
        Assert.DoesNotContain(location, rpc.GetRawText());
    }

    [Fact]
    public async Task OutlookSettingsReviewEditsAnInboxRuleAndDecliningDoesNotWrite()
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new { id = "rule-1", displayName = "Reviewed" }, HttpStatusCode.Created));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, SettingsEndpoint);
        const string name = "graph_outlook_settings_create_inbox_rule";
        var args = Tool(name, new { displayName = "Draft", subjectContains = "Project", markAsRead = true });
        var pending = await CallReviewedAsync(host, SettingsEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, SettingsEndpoint, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);

        ResumeReview(args, pending, "accept", new { displayName = "Reviewed" });
        var created = await CallReviewedAsync(host, SettingsEndpoint, token, name, args);
        Assert.Equal("rule-1", created.GetProperty("structuredContent").GetProperty("id").GetString());
        var post = Assert.Single(graph.Calls);
        Assert.Equal("POST", post.Method);
        Assert.Equal("/beta/me/mailFolders/inbox/messageRules", post.Uri.AbsolutePath);
        var body = JsonSerializer.Deserialize<JsonElement>(post.Body!);
        Assert.Equal("Reviewed", body.GetProperty("displayName").GetString());
        Assert.Equal("Project", body.GetProperty("conditions").GetProperty("subjectContains")[0].GetString());
        Assert.True(body.GetProperty("actions").GetProperty("markAsRead").GetBoolean());
    }

    [Fact]
    public async Task OutlookUtilsSavesSharedMailboxAttachmentsWithoutReviewWhenUnsupported()
    {
        const string folderUrl = "https://contoso.sharepoint.com/sites/work/Documents/Archive";
        using var mailbox = new ToolGraphStub(call => call.Uri.AbsolutePath switch
        {
            var p when p.EndsWith("/messages/message-1") => GraphJson(new { id = "message-1", subject = "Plan" }),
            var p when p.EndsWith("/messages/message-1/attachments") => GraphJson(new { value = new[]
            {
                new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = "file-1", ["name"] = "file.txt" },
                new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.itemAttachment", ["id"] = "item-1", ["name"] = "Message" },
            } }),
            var p when p.EndsWith("/attachments/file-1/$value") => new(HttpStatusCode.OK) { Content = new StringContent("attachment") },
            _ => throw new InvalidOperationException("Unexpected mailbox request."),
        });
        using var drive = new ToolGraphStub(call => call.Method == "GET"
            ? GraphJson(new { id = "folder-1", folder = new { }, parentReference = new { driveId = "drive-1" } })
            : GraphJson(new { id = "upload-1", name = "file.txt", webUrl = folderUrl + "/file.txt", file = new { mimeType = "text/plain" }, size = 10 }));
        await using var host = await Fixture.StartAsync(graphTools: mailbox, configureServices: services =>
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => drive));
        var token = await GraphToken(host, UtilsEndpoint);
        const string name = "graph_outlook_save_message_to_sharepoint_folder";
        var args = new { messageId = "message-1", destinationFolderUrl = folderUrl, userId = "shared@example.test", saveAttachmentsOnly = true };
        var pending = await CallReviewedAsync(host, UtilsEndpoint, token, name, Tool(name, args));
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(mailbox.Calls);
        Assert.Empty(drive.Calls);

        var result = await GraphCall(host, UtilsEndpoint, token, name, args);
        Assert.True(result.TryGetProperty("structuredContent", out var output), result.GetRawText());
        Assert.Equal("shared@example.test", output.GetProperty("mailbox").GetString());
        Assert.Equal(JsonValueKind.Null, output.GetProperty("savedMail").ValueKind);
        Assert.Equal("file-1", output.GetProperty("savedAttachments")[0].GetProperty("sourceAttachmentId").GetString());
        Assert.Equal("item-1", output.GetProperty("skippedAttachments")[0].GetProperty("id").GetString());
        Assert.All(mailbox.Calls, call => Assert.StartsWith("/beta/users/shared@example.test/messages/", Uri.UnescapeDataString(call.Uri.AbsolutePath)));
        var upload = Assert.Single(drive.Calls, call => call.Method == "PUT");
        Assert.Equal("/v1.0/drives/drive-1/items/folder-1:/file.txt:/content", upload.Uri.AbsolutePath);
        Assert.Equal("attachment", upload.Body);
        Assert.Equal("downstream-token", upload.Bearer);
    }

    [Fact]
    public async Task DeviceManagementResolvesTheEntraObjectAndConfirmsTheSameTarget()
    {
        const string registrationId = "fe18a2c8-b9ab-47bc-ad89-cfc421d856a1";
        using var graph = new ToolGraphStub(call => call.Method == "DELETE" ? new(HttpStatusCode.NoContent)
            : call.Uri.AbsolutePath == "/beta/devices" ? GraphJson(new
            {
                value = new[] { new { id = "entra-object-1", deviceId = registrationId, displayName = "Work Laptop", operatingSystem = "Windows" } },
            }) : GraphJson(new { id = "managed-1", azureADDeviceId = registrationId }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, DeviceEndpoint);
        const string name = "graph_devices_delete_entra";
        var listed = (await ReadRpc(await host.McpAsync(DeviceEndpoint, token, "tools/list"))).GetProperty("result").GetProperty("tools");
        Assert.True(listed.EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == name), listed.GetRawText());
        var args = Tool(name, new { entraDeviceId = (string?)null, managedDeviceId = "managed-1" });
        var pending = await CallReviewedAsync(host, DeviceEndpoint, token, name, args);
        Assert.True(pending.GetProperty("resultType").GetString() == "input_required", pending.GetRawText());
        Assert.Contains("Work Laptop", pending.GetRawText());
        ResumeReview(args, pending, "accept", new { name = "Different Laptop" });
        Assert.True((await CallReviewedAsync(host, DeviceEndpoint, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(graph.Calls, call => call.Method == "DELETE");

        ResumeReview(args, pending, "accept", new { name = "Work Laptop" });
        var done = await CallReviewedAsync(host, DeviceEndpoint, token, name, args);
        Assert.Contains("deleted", done.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("/beta/devices/entra-object-1", Assert.Single(graph.Calls, call => call.Method == "DELETE").Uri.AbsolutePath);
        Assert.All(graph.Calls.Where(call => call.Uri.AbsolutePath == "/beta/devices"),
            call => Assert.Contains($"deviceId eq '{registrationId}'", Uri.UnescapeDataString(call.Uri.Query)));
    }
}

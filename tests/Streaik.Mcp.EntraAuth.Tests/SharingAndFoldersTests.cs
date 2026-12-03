using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string OneDriveSharing = Base + "/microsoft-onedrive-sharing";
    private const string CalendarPermissions = Base + "/microsoft-outlook-calendar-permissions";
    private const string MailFolders = Base + "/microsoft-outlook-mail-folders";

    [Theory]
    [InlineData(OneDriveSharing, 4, 0, 2, "https://graph.microsoft.com/beta/drives/drive-1/items/item-1/permissions")]
    [InlineData(CalendarPermissions, 3, 1, 2, "https://graph.microsoft.com/beta/me/calendars?$select=id,name,isDefaultCalendar,canEdit,canShare,owner")]
    [InlineData(MailFolders, 3, 0, 3, "https://graph.microsoft.com/v1.0/me/mailFolders?$select=id,displayName,parentFolderId,childFolderCount,totalItemCount,unreadItemCount,isHidden&includeHiddenFolders=true")]
    public async Task SharingAndFolderResourcesAreDiscoverableAndReadable(string endpoint, int tools, int resources, int templates, string uri)
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new { value = Array.Empty<object>() }));
        await using var host = await Fixture.StartAsync(graphReads: graph);
        var token = await GraphToken(host, endpoint);
        foreach (var (method, key, count) in new[]
        {
            ("tools/list", "tools", tools), ("resources/list", "resources", resources),
            ("resources/templates/list", "resourceTemplates", templates),
        })
        {
            var rpc = await ReadRpc(await host.McpAsync(endpoint, token, method));
            Assert.Equal(count, rpc.GetProperty("result").GetProperty(key).GetArrayLength());
        }

        var read = await ReadRpc(await host.McpAsync(endpoint, token, "resources/read", uri, new() { ["uri"] = uri }));
        Assert.Equal(uri, read.GetProperty("result").GetProperty("contents")[0].GetProperty("uri").GetString());
        Assert.Equal(new Uri(uri), Assert.Single(graph.Calls).Uri);
    }

    [Fact]
    public async Task SharingAndFolderWritesUseGraphWithoutFormCapability()
    {
        using var graph = new ToolGraphStub(call => call.Method == "DELETE" ? new(HttpStatusCode.NoContent) : GraphJson(new { id = "item" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);

        var driveToken = await GraphToken(host, OneDriveSharing);
        await GraphCall(host, OneDriveSharing, driveToken, "graph_onedrive_sharing_create_link", new { driveId = "d", itemId = "i" });
        await GraphCall(host, OneDriveSharing, driveToken, "graph_onedrive_sharing_revoke_permission", new { driveId = "d", itemId = "i", permissionId = "p" });
        var calendarToken = await GraphToken(host, CalendarPermissions);
        await GraphCall(host, CalendarPermissions, calendarToken, "graph_outlook_calendar_permissions_update", new { calendarId = "c", permissionId = "p", role = "Write" });
        var folderToken = await GraphToken(host, MailFolders);
        await GraphCall(host, MailFolders, folderToken, "graph_outlook_mail_folders_create", new { displayName = "Archive", parentFolderId = "parent" });
        await GraphCall(host, MailFolders, folderToken, "graph_outlook_mail_folders_delete", new { folderId = "f" });

        Assert.Equal(new[]
        {
            ("POST", "/beta/drives/d/items/i/createLink"), ("DELETE", "/beta/drives/d/items/i/permissions/p"),
            ("PATCH", "/beta/me/calendars/c/calendarPermissions/p"), ("POST", "/beta/me/mailFolders/parent/childFolders"),
            ("DELETE", "/beta/me/mailFolders/f"),
        }, graph.Calls.Select(call => (call.Method, call.Uri.AbsolutePath)));
        var link = JsonSerializer.Deserialize<JsonElement>(graph.Calls.First().Body!);
        Assert.Equal("view", link.GetProperty("type").GetString());
        Assert.Equal("organization", link.GetProperty("scope").GetString());
    }

    [Fact]
    public async Task CalendarPermissionAcceptsFormEditsAndRequiresMatchingDeletionConfirmation()
    {
        using var graph = new ToolGraphStub(call => call.Method == "DELETE" ? new(HttpStatusCode.NoContent) : GraphJson(new { id = "permission" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, CalendarPermissions);
        const string create = "graph_outlook_calendar_permissions_create";
        var args = Tool(create, new { calendarId = "calendar", emailAddress = "before@example.test", role = "Read" });
        var pending = await CallReviewedAsync(host, CalendarPermissions, token, create, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new { emailAddress = "after@example.test", role = "write" });
        var created = await CallReviewedAsync(host, CalendarPermissions, token, create, args);
        Assert.False(created.TryGetProperty("isError", out var isError) && isError.GetBoolean(), created.GetRawText());
        var post = Assert.Single(graph.Calls);
        var body = JsonSerializer.Deserialize<JsonElement>(post.Body!);
        Assert.Equal("after@example.test", body.GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.Equal("write", body.GetProperty("role").GetString());

        const string delete = "graph_outlook_calendar_permissions_delete";
        args = Tool(delete, new { calendarId = "calendar", permissionId = "permission" });
        pending = await CallReviewedAsync(host, CalendarPermissions, token, delete, args);
        ResumeReview(args, pending, "accept", new { name = "different-permission" });
        var denied = await CallReviewedAsync(host, CalendarPermissions, token, delete, args);
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Single(graph.Calls);
        args = Tool(delete, new { calendarId = "calendar", permissionId = "permission" });
        pending = await CallReviewedAsync(host, CalendarPermissions, token, delete, args);
        ResumeReview(args, pending, "accept", new { name = "permission" });
        await CallReviewedAsync(host, CalendarPermissions, token, delete, args);
        Assert.Equal("/beta/me/calendars/calendar/calendarPermissions/permission", Assert.Single(graph.Calls, call => call.Method == "DELETE").Uri.AbsolutePath);
    }

    [Fact]
    public async Task GraphFailureIsToolContentForWritesAndProtocolErrorForReads()
    {
        const string detail = "Unsupported query on this folder.";
        using var graph = new ToolGraphStub(_ => GraphJson(new
        {
            error = new { code = "Request_UnsupportedQuery", message = detail + " See https://example.test/private?secret=fixture.", innerError = "internal-details" },
        }, HttpStatusCode.BadRequest));
        await using var host = await Fixture.StartAsync(graphTools: graph, graphReads: graph);
        var token = await GraphToken(host, MailFolders);
        var write = await GraphCall(host, MailFolders, token, "graph_outlook_mail_folders_create", new { displayName = "Folder" });
        Assert.True(write.GetProperty("isError").GetBoolean());
        const string uri = "https://graph.microsoft.com/v1.0/me/mailFolders/inbox?$select=id,displayName,parentFolderId,childFolderCount,totalItemCount,unreadItemCount,isHidden";
        var read = await ReadRpc(await host.McpAsync(MailFolders, token, "resources/read", uri, new() { ["uri"] = uri }));
        foreach (var message in new[] { write.GetProperty("content")[0].GetProperty("text").GetString(), read.GetProperty("error").GetProperty("message").GetString() })
        {
            Assert.Contains("HTTP 400", message);
            Assert.Contains("Request_UnsupportedQuery", message);
            Assert.Contains(detail, message);
            Assert.DoesNotContain("secret=fixture", message);
            Assert.DoesNotContain("internal-details", message);
        }
    }
}

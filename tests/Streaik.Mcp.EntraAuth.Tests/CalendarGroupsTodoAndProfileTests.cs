using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string RepliesEndpoint = Base + "/microsoft-outlook-automatic-replies";
    private const string CalendarGroupsEndpoint = Base + "/microsoft-outlook-calendar-groups";
    private const string TodoEndpoint = Base + "/microsoft-todo";
    private const string ProfileCardEndpoint = Base + "/microsoft-profile-card";

    [Theory]
    [InlineData(RepliesEndpoint, 2, 1, 1, "https://graph.microsoft.com/beta/me/mailboxSettings?$select=automaticRepliesSetting")]
    [InlineData(CalendarGroupsEndpoint, 2, 0, 3, "https://graph.microsoft.com/v1.0/me/calendarGroups/group-1?$select=id,name,classId,changeKey")]
    [InlineData(TodoEndpoint, 12, 1, 4, "https://graph.microsoft.com/beta/me/todo/lists/list-1/tasks/task-1/checklistItems")]
    [InlineData(ProfileCardEndpoint, 3, 1, 1, "https://graph.microsoft.com/beta/admin/people/profileCardProperties/costCenter")]
    public async Task NewGraphServersExposeToolsAndReadCatalogResources(string endpoint, int tools, int resources, int templates, string uri)
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new { id = "test-read" }));
        await using var host = await Fixture.StartAsync(graphReads: graph);
        var token = await GraphToken(host, endpoint);
        foreach (var (method, key, count) in new[]
        {
            ("tools/list", "tools", tools), ("resources/list", "resources", resources),
            ("resources/templates/list", "resourceTemplates", templates),
        })
        {
            var listing = await ReadRpc(await host.McpAsync(endpoint, token, method));
            var entries = listing.GetProperty("result").GetProperty(key);
            Assert.Equal(count, entries.GetArrayLength());
            Assert.DoesNotContain("ui://", entries.GetRawText());
        }
        var rpc = await ReadRpc(await host.McpAsync(endpoint, token, "resources/read", uri, new() { ["uri"] = uri }));
        Assert.Equal(uri, rpc.GetProperty("result").GetProperty("contents")[0].GetProperty("uri").GetString());
        Assert.Equal(uri, Assert.Single(graph.Calls).Uri.AbsoluteUri);

        if (endpoint != TodoEndpoint) return;
        var prompts = await ReadRpc(await host.McpAsync(endpoint, token, "prompts/list"));
        var availablePrompts = prompts.GetProperty("result").GetProperty("prompts");
        Assert.Equal(6, availablePrompts.GetArrayLength());
        var overdue = Assert.Single(availablePrompts.EnumerateArray(), entry => entry.GetProperty("name").GetString() == "overdue-tasks");
        Assert.Equal(new[] { "taskListId", "maxTasks", "dueDateThreshold" },
            overdue.GetProperty("arguments").EnumerateArray().Select(arg => arg.GetProperty("name").GetString()));
        var prompt = await ReadRpc(await host.McpAsync(endpoint, token, "prompts/get", "overdue-tasks", new()
        {
            ["name"] = "overdue-tasks",
            ["arguments"] = new { taskListId = "list-1", maxTasks = "4", dueDateThreshold = "2026-12-01T00:00:00Z" },
        }));
        var text = prompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString();
        Assert.StartsWith("Retrieve all overdue tasks from the specified task list.", text);
    }

    [Fact]
    public async Task CalendarGroupCreateReviewsTheNameAndDeleteRequiresAnExactMatchOnlyWithForms()
    {
        using var graph = new ToolGraphStub(call => call.Method == "DELETE" ? new(HttpStatusCode.NoContent) : GraphJson(new { id = "group-1" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, CalendarGroupsEndpoint);
        const string create = "graph_outlook_calendar_groups_create";
        var args = Tool(create, new { name = "Before" });
        var pending = await CallReviewedAsync(host, CalendarGroupsEndpoint, token, create, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, CalendarGroupsEndpoint, token, create, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new { name = "After" });
        AssertToolSucceeded(await CallReviewedAsync(host, CalendarGroupsEndpoint, token, create, args));
        Assert.Equal("After", Body(Assert.Single(graph.Calls)).GetProperty("name").GetString());

        const string delete = "graph_outlook_calendar_groups_delete";
        args = Tool(delete, new { calendarGroupId = "group-1" });
        pending = await CallReviewedAsync(host, CalendarGroupsEndpoint, token, delete, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "cancel", new { });
        Assert.True((await CallReviewedAsync(host, CalendarGroupsEndpoint, token, delete, args)).GetProperty("isError").GetBoolean());
        ResumeReview(args, pending, "accept", new Dictionary<string, string> { ["Name"] = "GROUP-1" });
        Assert.True((await CallReviewedAsync(host, CalendarGroupsEndpoint, token, delete, args)).GetProperty("isError").GetBoolean());
        Assert.Single(graph.Calls);
        ResumeReview(args, pending, "accept", new Dictionary<string, string> { ["Name"] = "group-1" });
        AssertToolSucceeded(await CallReviewedAsync(host, CalendarGroupsEndpoint, token, delete, args));
        AssertToolSucceeded(await GraphCall(host, CalendarGroupsEndpoint, token, delete, new { calendarGroupId = "group-2" }));
        Assert.Equal(new[] { "/beta/me/calendarGroups/group-1", "/beta/me/calendarGroups/group-2" },
            graph.Calls.Where(call => call.Method == "DELETE").Select(call => call.Uri.AbsolutePath));
    }

    [Fact]
    public async Task TodoCreatesTasksAndOriginalLinkedResourcesWithoutForms()
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new { id = "created" }, HttpStatusCode.Created));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, TodoEndpoint);
        const string link = "https://example.com/document";
        var result = await GraphCall(host, TodoEndpoint, token, "graph_todo_create_task",
            new { listId = "list-1", title = "Check links", linkedResources = new[] { link } });
        AssertToolSucceeded(result);
        Assert.Equal("created", result.GetProperty("structuredContent").GetProperty("id").GetString());
        var calls = graph.Calls.ToArray();
        Assert.Equal(new[] { "/beta/me/todo/lists/list-1/tasks", "/beta/me/todo/lists/list-1/tasks/created/linkedResources" },
            calls.Select(call => call.Uri.AbsolutePath));
        Assert.All(calls, call => Assert.Equal("POST", call.Method));
        Assert.Equal("Check links", Body(calls[0]).GetProperty("title").GetString());
        Assert.Equal(link, Body(calls[1]).GetProperty("webUrl").GetString());
    }

    [Fact]
    public async Task AutomaticRepliesAndProfileCardPatchWithDelegatedGraphAccess()
    {
        using var graph = new ToolGraphStub(call => call.Uri.AbsolutePath.Contains("/admin/", StringComparison.Ordinal)
            ? new(HttpStatusCode.NoContent) : GraphJson(new { automaticRepliesSetting = new { status = "scheduled" } }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var replies = await GraphToken(host, RepliesEndpoint);
        AssertToolSucceeded(await GraphCall(host, RepliesEndpoint, replies, "graph_outlook_automatic_replies_set", new
        {
            status = "Scheduled", internalReplyMessage = "Away", scheduledStartDateTime = "2026-12-01T09:00:00+01:00",
            scheduledEndDateTime = "2026-12-01T18:00:00+01:00", timeZone = "W. Europe Standard Time",
        }));
        var profile = await GraphToken(host, ProfileCardEndpoint);
        AssertToolSucceeded(await GraphCall(host, ProfileCardEndpoint, profile, "graph_profile_card_properties_update",
            new { propertyId = "costCenter", displayName = "Cost centre", languageTag = "en-GB" }));
        var calls = graph.Calls.ToArray();
        Assert.Equal(new[] { "/beta/me/mailboxSettings", "/beta/admin/people/profileCardProperties/costCenter" },
            calls.Select(call => call.Uri.AbsolutePath));
        Assert.All(calls, call => Assert.Equal("PATCH", call.Method));
        var setting = Body(calls[0]).GetProperty("automaticRepliesSetting");
        Assert.Equal("scheduled", setting.GetProperty("status").GetString());
        var start = setting.GetProperty("scheduledStartDateTime");
        Assert.Equal("2026-12-01T09:00:00", start.GetProperty("dateTime").GetString());
        Assert.Equal("W. Europe Standard Time", start.GetProperty("timeZone").GetString());
        var label = Body(calls[1]).GetProperty("annotations")[0].GetProperty("localizations")[0];
        Assert.Equal("en-GB", label.GetProperty("languageTag").GetString());
        Assert.Equal("Cost centre", label.GetProperty("displayName").GetString());
    }
}

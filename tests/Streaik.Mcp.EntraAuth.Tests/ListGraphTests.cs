using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string Lists = Base + "/microsoft-lists";
    private const string ListItems = Base + "/microsoft-list-items";
    private const string ListPath = "/beta/sites/site-1/lists/list-1";

    [Fact]
    public async Task ListAndColumnWritesUseGraphRoutesAndOmitUnchangedFields()
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new { id = "id-1" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, Lists);
        foreach (var (name, args) in new (string, object)[]
        {
            ("graph_lists_create_list", new { siteId = "site-1", listTitle = "Projects" }),
            ("graph_lists_add_column", new { siteId = "site-1", listId = "list-1", columnName = "State", columnDisplayName = "State", columnType = "Choice", choices = "Open, Closed" }),
            ("graph_lists_update_list", new { siteId = "site-1", listId = "list-1", hidden = false }),
            ("graph_lists_update_column", new { siteId = "site-1", listId = "list-1", columnId = "col-1", required = true }),
        })
        {
            var result = await GraphCall(host, Lists, token, name, args);
            Assert.True(result.TryGetProperty("structuredContent", out _), result.GetRawText());
        }

        Assert.Equal([
            ("POST", "/beta/sites/site-1/lists"), ("POST", ListPath + "/columns"),
            ("PATCH", ListPath), ("PATCH", ListPath + "/columns/col-1"),
        ], graph.Calls.Select(call => (call.Method, call.Uri.AbsolutePath)));
        var bodies = graph.Calls.Select(call => JsonSerializer.Deserialize<JsonElement>(call.Body!)).ToArray();
        Assert.Equal("genericList", bodies[0].GetProperty("list").GetProperty("template").GetString());
        Assert.Equal("Closed", bodies[1].GetProperty("choice").GetProperty("choices")[1].GetString());
        Assert.False(bodies[2].GetProperty("list").GetProperty("hidden").GetBoolean());
        Assert.False(bodies[2].TryGetProperty("displayName", out _));
        Assert.True(bodies[3].GetProperty("required").GetBoolean());
        Assert.False(bodies[3].TryGetProperty("choice", out _));
    }

    [Fact]
    public async Task ItemWritesUseWritableColumnsAndAcceptReviewedValues()
    {
        using var graph = new ToolGraphStub(call => (call.Method, call.Uri.AbsolutePath) switch
        {
            ("GET", ListPath) => GraphJson(new { displayName = "Projects" }),
            ("GET", ListPath + "/columns") => GraphJson(new { value = new object[]
            {
                new { name = "Title", displayName = "Project title", required = true, text = new { } },
                new { name = "States", choice = new { displayAs = "checkBoxes", choices = new[] { "Open", "Closed" } } },
                new { name = "Complete", boolean = new { } },
                new { name = "Link", hyperlinkOrPicture = new { isPicture = false } },
                new { name = "ReadOnly", readOnly = true, text = new { } },
            } }),
            ("GET", ListPath + "/items/7") => GraphJson(new { fields = new Dictionary<string, object> { ["Title"] = "Current", ["Complete"] = true } }),
            ("POST", ListPath + "/items") or ("PATCH", ListPath + "/items/7/fields") => GraphJson(new { id = "7" }),
            _ => throw new InvalidOperationException("Unexpected Graph request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, ListItems);

        var created = await GraphCall(host, ListItems, token, "graph_lists_create_list_item", new
        {
            siteId = "site-1", listId = "list-1", defaultValues = new Dictionary<string, object>
            {
                ["Title"] = "New", ["States"] = "Open, Closed", ["Complete"] = false,
                ["ReadOnly"] = "ignored", ["Link"] = "https://example.test/",
            },
        });
        Assert.True(created.TryGetProperty("structuredContent", out var content) && content.TryGetProperty("id", out _), created.GetRawText());
        var payload = JsonSerializer.Deserialize<JsonElement>(Assert.Single(graph.Calls, call => call.Method == "POST").Body!).GetProperty("fields");
        Assert.Equal("New", payload.GetProperty("Title").GetString());
        Assert.Equal("Collection(Edm.String)", payload.GetProperty("States@odata.type").GetString());
        Assert.Equal("Closed", payload.GetProperty("States")[1].GetString());
        Assert.False(payload.GetProperty("Complete").GetBoolean());
        Assert.Equal("https://example.test/", payload.GetProperty("Link").GetProperty("Url").GetString());
        Assert.False(payload.TryGetProperty("ReadOnly", out _));

        const string tool = "graph_lists_update_list_item";
        var parameters = Tool(tool, new { siteId = "site-1", listId = "list-1", itemId = "7" });
        var capabilities = new { elicitation = new { form = new { } } };
        async Task<JsonElement> CallAsync() => (await ReadRpc(await host.McpAsync(ListItems, token, "tools/call", tool, parameters, capabilities))).GetProperty("result");
        var pending = await CallAsync();
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Contains("Project title", pending.GetRawText());
        Assert.Contains("Current", pending.GetRawText());
        Assert.DoesNotContain("ReadOnly", pending.GetRawText());
        Assert.DoesNotContain(graph.Calls, call => call.Method == "PATCH");
        var key = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject()).Name;
        parameters["requestState"] = pending.GetProperty("requestState").GetString()!;
        parameters["inputResponses"] = new Dictionary<string, object>
        {
            [key] = new { action = "accept", content = new Dictionary<string, object> { ["Title"] = "Reviewed", ["Complete"] = false } },
        };
        var updated = await CallAsync();
        Assert.True(updated.TryGetProperty("structuredContent", out _), updated.GetRawText());
        var patch = JsonSerializer.Deserialize<JsonElement>(Assert.Single(graph.Calls, call => call.Method == "PATCH").Body!);
        Assert.Equal("Reviewed", patch.GetProperty("Title").GetString());
        Assert.False(patch.GetProperty("Complete").GetBoolean());
    }

    [Theory]
    [InlineData("graph_lists_delete_list", "list-1", ListPath)]
    [InlineData("graph_lists_delete_column", "col-1", ListPath + "/columns/col-1")]
    [InlineData("graph_lists_delete_list_item", "7", ListPath + "/items/7")]
    public async Task ListDeletesRequireMatchingConfirmationOnlyWhenFormsAreSupported(string tool, string expected, string path)
    {
        using var graph = new ToolGraphStub(_ => new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var endpoint = expected == "7" ? ListItems : Lists;
        var token = await GraphToken(host, endpoint);
        var args = new Dictionary<string, string> { ["siteId"] = "site-1", ["listId"] = "list-1" };
        if (expected == "7") args["itemId"] = expected;
        if (expected == "col-1") args["columnId"] = expected;
        var parameters = Tool(tool, args);
        var capabilities = new { elicitation = new { form = new { } } };
        async Task<JsonElement> CallAsync() => (await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, parameters, capabilities))).GetProperty("result");

        var pending = await CallAsync();
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        var key = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject()).Name;
        var field = expected == "7" ? "name" : "Name";
        parameters["requestState"] = pending.GetProperty("requestState").GetString()!;
        foreach (var action in new[] { "decline", "cancel", "accept" })
        {
            parameters["inputResponses"] = new Dictionary<string, object> { [key] = new { action, content = new Dictionary<string, string> { [field] = "different" } } };
            var blocked = await CallAsync();
            Assert.True(blocked.GetProperty("isError").GetBoolean());
        }
        Assert.Empty(graph.Calls);
        parameters["inputResponses"] = new Dictionary<string, object> { [key] = new { action = "accept", content = new Dictionary<string, string> { [field] = expected } } };
        var confirmed = await CallAsync();
        Assert.False(confirmed.TryGetProperty("isError", out var error) && error.GetBoolean(), confirmed.GetRawText());
        var direct = await GraphCall(host, endpoint, token, tool, args);
        Assert.False(direct.TryGetProperty("isError", out error) && error.GetBoolean(), direct.GetRawText());
        Assert.Equal(2, graph.Calls.Count);
        Assert.All(graph.Calls, call => Assert.Equal(("DELETE", path), (call.Method, call.Uri.AbsolutePath)));
    }
}

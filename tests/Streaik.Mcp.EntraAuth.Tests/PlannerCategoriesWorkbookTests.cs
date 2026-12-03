using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string PlannerEndpoint = Base + "/microsoft-planner";
    private const string CategoriesEndpoint = Base + "/microsoft-outlook-categories";
    private const string WorkbooksEndpoint = Base + "/microsoft-workbooks";
    private const string TestWorkbookUrl = "https://contoso.sharepoint.com/sites/work/Documents/project.xlsx";
    private static readonly object ReviewCapabilities = new { elicitation = new { form = new { } } };

    [Theory]
    [InlineData(PlannerEndpoint, 11, "graph_planner_update_task", "taskId")]
    [InlineData(CategoriesEndpoint, 3, "graph_outlook_master_categories_create", "displayName", "color")]
    [InlineData(WorkbooksEndpoint, 34, "graph_workbooks_add_row_to_table", "excelFileUrl", "tableName")]
    [InlineData(Base + "/openxml-excel", 6, "openxml_excel_set_cell", "url", "sheet", "address", "value", "type")]
    [InlineData(Base + "/openxml-word", 8, "openxml_word_append_from_file", "targetUrl", "inputFileUrl")]
    [InlineData(Base + "/openxml-powerpoint", 9, "open_xml_power_point_move_slide", "url", "fromIndex", "toIndex")]
    public async Task MicrosoftGraphToolsCanBeDiscovered(string endpoint, int count, string name, params string[] required)
    {
        await using var host = await Fixture.StartAsync();
        var token = await GraphToken(host, endpoint);
        var listed = (await ReadRpc(await host.McpAsync(endpoint, token, "tools/list"))).GetProperty("result").GetProperty("tools");
        Assert.Equal(count, listed.GetArrayLength());
        var tool = Assert.Single(listed.EnumerateArray(), item => item.GetProperty("name").GetString() == name);
        Assert.Equal(required, tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(arg => arg.GetString()));
        Assert.DoesNotContain("serviceProvider", tool.GetRawText());
        Assert.DoesNotContain("requestContext", tool.GetRawText());
    }

    [Fact]
    public async Task PlannerPromptSubstitutesPlanName()
    {
        await using var host = await Fixture.StartAsync();
        var token = await GraphToken(host, PlannerEndpoint);
        const string name = "plan-bucket-completion";
        var rpc = await ReadRpc(await host.McpAsync(PlannerEndpoint, token, "prompts/get", name, new()
        {
            ["name"] = name,
            ["arguments"] = new { plannerName = "Migration rollout" },
        }));
        Assert.Contains("Migration rollout", rpc.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString());
    }

    [Fact]
    public async Task PlannerPatchUsesEditedFormValuesAndGraphEtag()
    {
        using var graph = new ToolGraphStub(call => call.Method switch
        {
            "GET" => GraphJson(new Dictionary<string, object> { ["id"] = "task-1", ["@odata.etag"] = "W/\"planner-etag\"" }),
            "PATCH" => GraphJson(new { id = "task-1", title = "Reviewed", percentComplete = 50 }),
            _ => throw new InvalidOperationException("Unexpected Graph request."),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, PlannerEndpoint);
        const string name = "graph_planner_update_task";
        var args = Tool(name, new { taskId = "task-1", title = "Initial", percentComplete = 20 });
        var pending = await CallReviewedAsync(host, PlannerEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new { title = "Reviewed", percentComplete = 50 });
        var outcome = await CallReviewedAsync(host, PlannerEndpoint, token, name, args);
        Assert.Equal("Reviewed", outcome.GetProperty("structuredContent").GetProperty("title").GetString());
        var patch = Assert.Single(graph.Calls, call => call.Method == "PATCH");
        Assert.Equal("/beta/planner/tasks/task-1", patch.Uri.AbsolutePath);
        Assert.Equal("W/\"planner-etag\"", patch.IfMatch);
        Assert.Equal(50, JsonSerializer.Deserialize<JsonElement>(patch.Body!).GetProperty("percentComplete").GetInt32());
    }

    [Fact]
    public async Task CategoryWritesWorkWithoutFormsAndDeleteRequiresExactConfirmationWithForms()
    {
        using var graph = new ToolGraphStub(call => call.Method == "DELETE"
            ? new(HttpStatusCode.NoContent) : GraphJson(new { id = "cat-1", displayName = "Work", color = "preset0" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, CategoriesEndpoint);
        var created = await GraphCall(host, CategoriesEndpoint, token, "graph_outlook_master_categories_create",
            new { displayName = "Work", color = "Preset0" });
        Assert.Equal("cat-1", created.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Equal("/beta/me/outlook/masterCategories", Assert.Single(graph.Calls).Uri.AbsolutePath);

        const string name = "graph_outlook_master_categories_delete";
        var args = Tool(name, new { categoryId = "cat-1" });
        var pending = await CallReviewedAsync(host, CategoriesEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "accept", new Dictionary<string, string> { ["Name"] = "CAT-1" });
        var mismatch = await CallReviewedAsync(host, CategoriesEndpoint, token, name, args);
        Assert.True(mismatch.GetProperty("isError").GetBoolean());
        Assert.Contains("did not match", mismatch.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain(graph.Calls, call => call.Method == "DELETE");
        ResumeReview(args, pending, "accept", new Dictionary<string, string> { ["Name"] = "cat-1" });
        var deleted = await CallReviewedAsync(host, CategoriesEndpoint, token, name, args);
        Assert.Contains("deleted", deleted.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("/beta/me/outlook/masterCategories/cat-1", Assert.Single(graph.Calls, call => call.Method == "DELETE").Uri.AbsolutePath);
    }

    [Fact]
    public async Task ExcelRangeDeleteDoesNotWriteOnDeclineAndRunsDirectlyWithoutForms()
    {
        using var graph = new ToolGraphStub(call => call.Method == "GET"
            ? GraphJson(new { id = "item-1", parentReference = new { driveId = "drive-1" } })
            : new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, WorkbooksEndpoint);
        const string name = "graph_workbooks_delete_range";
        var arguments = new { excelFileUrl = TestWorkbookUrl, worksheetId = "Sheet 1", address = "A2:B3", shift = "Up" };
        var args = Tool(name, arguments);
        var pending = await CallReviewedAsync(host, WorkbooksEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Contains("Sheet 1/A2:B3", pending.GetRawText());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, WorkbooksEndpoint, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(graph.Calls, call => call.Method == "POST");

        var result = await GraphCall(host, WorkbooksEndpoint, token, name, arguments);
        Assert.True(result.GetProperty("structuredContent").GetProperty("success").GetBoolean());
        var post = Assert.Single(graph.Calls, call => call.Method == "POST");
        Assert.Equal("/beta/drives/drive-1/items/item-1/workbook/worksheets/Sheet 1/range(address='A2:B3')/delete",
            Uri.UnescapeDataString(post.Uri.AbsolutePath));
    }

    private static async Task<JsonElement> CallReviewedAsync(Fixture host, string endpoint, string token, string tool,
        Dictionary<string, object> arguments) =>
        (await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, arguments, ReviewCapabilities))).GetProperty("result");

    private static void ResumeReview(Dictionary<string, object> arguments, JsonElement pending, string action, object content)
    {
        arguments["requestState"] = pending.GetProperty("requestState").GetString()!;
        var key = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject()).Name;
        arguments["inputResponses"] = new Dictionary<string, object> { [key] = new { action, content } };
    }
}

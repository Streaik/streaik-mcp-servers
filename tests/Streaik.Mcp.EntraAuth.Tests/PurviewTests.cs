using System.Net;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string CasesEndpoint = Base + "/microsoft-purview-ediscovery";
    private const string LabelsEndpoint = Base + "/microsoft-records-management";
    private const string CasesPath = "/v1.0/security/cases/ediscoveryCases";
    private const string LabelsPath = "/v1.0/security/labels/retentionLabels";
    private const string CasesTool = "graph_purview_ediscovery_cases_";
    private const string LabelsTool = "graph_purview_retention_labels_";

    [Fact]
    public async Task PurviewWritesProceedWithoutFormSupport()
    {
        using var graph = new ToolGraphStub(call => call.Method == "POST" ? GraphJson(new { id = "created" }, HttpStatusCode.Created) : new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var casesToken = await GraphToken(host, CasesEndpoint);
        var labelsToken = await GraphToken(host, LabelsEndpoint);

        var created = await GraphCall(host, CasesEndpoint, casesToken, CasesTool + "create",
            new { displayName = " Investigation ", externalId = "ref-1" });
        Assert.Equal("created", created.GetProperty("structuredContent").GetProperty("id").GetString());
        AssertToolSucceeded(await GraphCall(host, CasesEndpoint, casesToken, CasesTool + "update",
            new { caseId = "case-1", description = "" }));
        AssertToolSucceeded(await GraphCall(host, CasesEndpoint, casesToken, CasesTool + "delete", new { caseId = "case-1" }));

        AssertToolSucceeded(await GraphCall(host, LabelsEndpoint, labelsToken, LabelsTool + "create", new
        {
            displayName = "Seven days", descriptionForUsers = "Project notes", descriptionForAdmins = "Project notes retention",
            behaviorDuringRetentionPeriod = "Retain", actionAfterRetentionPeriod = "StartDispositionReview",
            retentionTrigger = "DateOfCreation", retentionDurationDays = 7,
        }));
        AssertToolSucceeded(await GraphCall(host, LabelsEndpoint, labelsToken, LabelsTool + "update",
            new { labelId = "label-1", descriptionForUsers = "Revised description" }));
        AssertToolSucceeded(await GraphCall(host, LabelsEndpoint, labelsToken, LabelsTool + "delete", new { labelId = "label-1" }));

        var calls = graph.Calls.ToArray();
        Assert.Equal(new[] { "POST", "PATCH", "DELETE", "POST", "PATCH", "DELETE" }, calls.Select(call => call.Method));
        Assert.Equal(new[] { CasesPath, CasesPath + "/case-1", CasesPath + "/case-1", LabelsPath, LabelsPath + "/label-1", LabelsPath + "/label-1" },
            calls.Select(call => call.Uri.AbsolutePath));
        Assert.All(calls, call => Assert.Equal("downstream-token", call.Bearer));
        Assert.Equal("Investigation", Body(calls[0]).GetProperty("displayName").GetString());
        Assert.Equal("ref-1", Body(calls[0]).GetProperty("externalId").GetString());
        Assert.Equal("", Assert.Single(Body(calls[1]).EnumerateObject()).Value.GetString());
        var label = Body(calls[3]);
        Assert.Equal("retain", label.GetProperty("behaviorDuringRetentionPeriod").GetString());
        Assert.Equal("startDispositionReview", label.GetProperty("actionAfterRetentionPeriod").GetString());
        Assert.Equal("dateOfCreation", label.GetProperty("retentionTrigger").GetString());
        Assert.Equal(7, label.GetProperty("retentionDuration").GetProperty("days").GetInt32());
        Assert.False(label.GetProperty("isInUse").GetBoolean());
        Assert.Equal("descriptionForUsers", Assert.Single(Body(calls[4]).EnumerateObject()).Name);
    }

    [Theory]
    [InlineData(CasesEndpoint, CasesTool, CasesPath, "caseId", "description")]
    [InlineData(LabelsEndpoint, LabelsTool, LabelsPath, "labelId", "descriptionForUsers")]
    public async Task PurviewReviewsEditsAndConfirmsExactDeleteIdsOnlyWithForms(string endpoint, string prefix, string path, string idField, string descriptionField)
    {
        using var graph = new ToolGraphStub(_ => new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, endpoint);
        const string id = "Item-1";
        var update = prefix + "update";
        var args = Tool(update, new Dictionary<string, string> { [idField] = id, [descriptionField] = "Before" });
        var pending = await CallReviewedAsync(host, endpoint, token, update, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new Dictionary<string, string> { [descriptionField] = "After" });
        AssertToolSucceeded(await CallReviewedAsync(host, endpoint, token, update, args));
        Assert.Equal("After", Body(Assert.Single(graph.Calls)).GetProperty(descriptionField).GetString());

        var delete = prefix + "delete";
        args = Tool(delete, new Dictionary<string, string> { [idField] = id });
        pending = await CallReviewedAsync(host, endpoint, token, delete, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, endpoint, token, delete, args)).GetProperty("isError").GetBoolean());
        ResumeReview(args, pending, "accept", new { name = "item-1" });
        Assert.True((await CallReviewedAsync(host, endpoint, token, delete, args)).GetProperty("isError").GetBoolean());
        Assert.Single(graph.Calls);
        ResumeReview(args, pending, "accept", new { name = id });
        AssertToolSucceeded(await CallReviewedAsync(host, endpoint, token, delete, args));
        Assert.Equal(path + "/" + id, Assert.Single(graph.Calls, call => call.Method == "DELETE").Uri.AbsolutePath);
    }
}

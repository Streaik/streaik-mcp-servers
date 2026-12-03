using Microsoft.Extensions.DependencyInjection;
using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphPlanner
{
    [Description("Copy a Planner")]
    [McpServerTool(Title = "Copy a Planner",
    OpenWorld = false,
    UseStructuredContent = true,
    OutputSchemaType = typeof(PlannerPlan),
    Destructive = true)]
    public static async Task<CallToolResult?> GraphPlanner_CopyPlan(
        [Description("The id of the original Planner to copy.")]
        string plannerId,
        [Description("Target group id. Where the new Planner should be created.")]
        string groupId,
         [Description("The title of the new Planner.")]
        string title,
     IServiceProvider serviceProvider,
     RequestContext<CallToolRequestParams> requestContext,
     CancellationToken cancellationToken = default) =>
            await GraphToolSupport.WithExceptionCheck(async () =>
            await requestContext.WithOboGraphClient(async graphClient =>
            await requestContext.WithStructuredContent(async () =>
    {
        var plan = await graphClient.Planner.Plans[plannerId].GetAsync((config) => { }, cancellationToken)
            ?? throw new InvalidOperationException($"Planner plan '{plannerId}' could not be found.");
        _ = await graphClient.Groups[groupId].GetAsync((config) => { }, cancellationToken)
            ?? throw new InvalidOperationException($"Target group '{groupId}' could not be found.");

        var input = requestContext.Elicit(new GraphCopyPlanner { Title = title }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Title);

        var httpClient = await serviceProvider.GetRequiredService<GraphToolSession>().GetHttpAsync(cancellationToken);
        var buckets = await graphClient.Planner.Plans[plannerId].Buckets.GetAsync((config) => { }, cancellationToken);
        var tasks = await graphClient.Planner.Plans[plannerId].Tasks.GetAsync((config) => { }, cancellationToken);

        var newPlan = await graphClient.Planner.Plans
            .PostAsync(new PlannerPlan
            {
                Title = input.Title,
                Owner = groupId
            }, cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Graph did not return the newly created Planner plan.");
        var newPlanId = newPlan.Id ?? throw new InvalidOperationException("The new Planner plan did not expose an id.");

        var bucketMap = new Dictionary<string, string>();
        var bucketsToCopy = buckets?.Value ?? [];
        bucketsToCopy.Reverse();

        foreach (var bucket in bucketsToCopy)
        {
            var newBucket = await graphClient.Planner.Buckets
                .PostAsync(new PlannerBucket
                {
                    Name = bucket.Name,
                    PlanId = newPlanId
                }, cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException($"Graph did not return the copied bucket '{bucket.Name}'.");

            var sourceBucketId = bucket.Id ?? throw new InvalidOperationException($"Source bucket '{bucket.Name}' does not expose an id.");
            var newBucketId = newBucket.Id ?? throw new InvalidOperationException($"New bucket '{bucket.Name}' does not expose an id.");
            bucketMap[sourceBucketId] = newBucketId;
        }

        foreach (var task in tasks?.Value ?? [])
        {
            var sourceTaskId = task.Id ?? throw new InvalidOperationException($"Task '{task.Title}' does not expose an id.");
            var sourceBucketId = task.BucketId ?? throw new InvalidOperationException($"Task '{task.Title}' is missing a bucket id.");
            if (!bucketMap.TryGetValue(sourceBucketId, out var targetBucketId))
                throw new InvalidOperationException($"Could not resolve a copied bucket for source bucket '{sourceBucketId}'.");

            var newTask = await graphClient.Planner.Tasks
                .PostAsync(new PlannerTask
                {
                    Title = task.Title,
                    PlanId = newPlanId,
                    BucketId = targetBucketId,
                    Assignments = task.Assignments,
                    StartDateTime = task.StartDateTime,
                    DueDateTime = task.DueDateTime,
                    PercentComplete = task.PercentComplete,
                }, cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException($"Graph did not return the copied task '{task.Title}'.");
            var newTaskId = newTask.Id ?? throw new InvalidOperationException($"New task '{task.Title}' does not expose an id.");

            var details = await httpClient.GetFromJsonAsync<JsonObject>(TaskDetailsUrl(sourceTaskId), cancellationToken)
                ?? throw new GraphToolException("Microsoft Graph returned no Planner task details.");
            var patch = new JsonObject
            {
                ["description"] = details["description"]?.DeepClone() ?? JsonValue.Create(""),
                ["previewType"] = "checklist",
            };
            if (details["checklist"] is JsonObject sourceChecklist)
            {
                var checklist = new JsonObject();
                foreach (var (_, item) in sourceChecklist)
                    if (item is JsonObject entry)
                        checklist[Guid.NewGuid().ToString()] = new JsonObject
                        {
                            ["@odata.type"] = "#microsoft.graph.plannerChecklistItem",
                            ["title"] = entry["title"]?.DeepClone() ?? JsonValue.Create(""),
                            ["isChecked"] = entry["isChecked"]?.DeepClone() ?? JsonValue.Create(false),
                        };
                if (checklist.Count != 0) patch["checklist"] = checklist;
            }

            var newDetailsUrl = TaskDetailsUrl(newTaskId);
            using var current = await httpClient.GetAsync(newDetailsUrl, cancellationToken);
            current.EnsureSuccessStatusCode();
            var etag = current.Headers.ETag?.ToString() ??
                (await current.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))?["@odata.etag"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(etag)) throw new GraphToolException("Planner task details did not contain an ETag.");
            using var update = new HttpRequestMessage(HttpMethod.Patch, newDetailsUrl) { Content = JsonContent.Create(patch) };
            update.Headers.TryAddWithoutValidation("If-Match", etag);
            using var response = await httpClient.SendAsync(update, cancellationToken);
            response.EnsureSuccessStatusCode();
        }

        var newPlanner = await graphClient.Planner.Plans[newPlanId].GetAsync((config) => { }, cancellationToken)
            ?? throw new InvalidOperationException($"Could not reload the copied Planner plan '{newPlanId}'.");
        return newPlanner;
    })));

    private static string TaskDetailsUrl(string taskId) =>
        $"{MicrosoftGraphTools.Origin}/beta/planner/tasks/{Uri.EscapeDataString(GraphToolSupport.ValidateId(taskId))}/details";

}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphRetentionLabels
{
    private const string Path = "/v1.0/security/labels/retentionLabels";

    [Description("Create a Microsoft Purview retention label with an explicit retention or deletion behavior.")]
    [McpServerTool(Title = "Create Purview retention label", Name = "graph_purview_retention_labels_create",
        Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphRetentionLabels_Create(
        string displayName,
        string descriptionForUsers,
        string descriptionForAdmins,
        RetentionBehavior behaviorDuringRetentionPeriod,
        RetentionAction actionAfterRetentionPeriod,
        RetentionEventType retentionTrigger,
        int retentionDurationDays,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Whether content can be explicitly marked as a record with this label.")] bool isInUse = false,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new RetentionLabelInput
        {
            DisplayName = displayName, DescriptionForUsers = descriptionForUsers, DescriptionForAdmins = descriptionForAdmins,
            BehaviorDuringRetentionPeriod = behaviorDuringRetentionPeriod, ActionAfterRetentionPeriod = actionAfterRetentionPeriod,
            RetentionTrigger = retentionTrigger, RetentionDurationDays = retentionDurationDays, IsInUse = isInUse,
        }, cancellationToken);

        ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DescriptionForUsers);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DescriptionForAdmins);
        if (input.RetentionDurationDays < 1)
            throw new ValidationException("retentionDurationDays must be at least one day.");

        return GraphPurview.WriteAsync(requestContext, HttpMethod.Post, Path, new
        {
            displayName = input.DisplayName.Trim(),
            descriptionForUsers = input.DescriptionForUsers,
            descriptionForAdmins = input.DescriptionForAdmins,
            behaviorDuringRetentionPeriod = ToGraphValue(input.BehaviorDuringRetentionPeriod),
            actionAfterRetentionPeriod = ToGraphValue(input.ActionAfterRetentionPeriod),
            retentionTrigger = ToGraphValue(input.RetentionTrigger),
            retentionDuration = new { days = input.RetentionDurationDays },
            isInUse = input.IsInUse,
        }, "Microsoft Purview retention label created.", cancellationToken);
    });

    [Description("Update editable descriptions of a Microsoft Purview retention label. Published or in-use labels have Graph service restrictions.")]
    [McpServerTool(Title = "Update Purview retention label", Name = "graph_purview_retention_labels_update",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphRetentionLabels_Update(
        string labelId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Replacement user-facing description.")] string? descriptionForUsers = null,
        [Description("Replacement administrator-facing description.")] string? descriptionForAdmins = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var id = GraphToolSupport.ValidateId(labelId.Trim());
        const string required = "At least one retention-label description must be supplied.";
        if (descriptionForUsers is null && descriptionForAdmins is null)
            throw new ValidationException(required);

        var input = requestContext.Elicit(new RetentionLabelPatchInput
        {
            DescriptionForUsers = descriptionForUsers, DescriptionForAdmins = descriptionForAdmins,
        }, cancellationToken);
        var fields = new Dictionary<string, string>();
        if (input.DescriptionForUsers is not null) fields["descriptionForUsers"] = input.DescriptionForUsers;
        if (input.DescriptionForAdmins is not null) fields["descriptionForAdmins"] = input.DescriptionForAdmins;
        if (fields.Count == 0) throw new ValidationException(required);

        return GraphPurview.WriteAsync(requestContext, HttpMethod.Patch, ItemPath(id), fields,
            "Microsoft Purview retention label updated.", cancellationToken);
    });

    [Description("Delete an unused Microsoft Purview retention label after explicit confirmation.")]
    [McpServerTool(Title = "Delete Purview retention label", Name = "graph_purview_retention_labels_delete",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphRetentionLabels_Delete(
        string labelId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var id = GraphToolSupport.ValidateId(labelId.Trim());
        return requestContext.ConfirmAndDeleteAsync<DeleteRetentionLabelInput>(id,
            ct => GraphPurview.DeleteAsync(requestContext, ItemPath(id), ct),
            "Microsoft Purview retention label deleted.", cancellationToken, exactMatch: true);
    });

    private static string ItemPath(string id) => $"{Path}/{Uri.EscapeDataString(id)}";

    private static string ToGraphValue<T>(T value) where T : struct, Enum => Enum.IsDefined(value)
        ? JsonNamingPolicy.CamelCase.ConvertName(value.ToString())
        : throw new ValidationException($"Invalid retention-label value for {typeof(T).Name}.");

    [Description("Please review the Microsoft Purview retention-label settings.")]
    public sealed class RetentionLabelInput
    {
        [Required, JsonPropertyName("displayName")] public string DisplayName { get; set; } = default!;
        [Required, JsonPropertyName("descriptionForUsers")] public string DescriptionForUsers { get; set; } = default!;
        [Required, JsonPropertyName("descriptionForAdmins")] public string DescriptionForAdmins { get; set; } = default!;
        [Required, JsonPropertyName("behaviorDuringRetentionPeriod")] public RetentionBehavior BehaviorDuringRetentionPeriod { get; set; }
        [Required, JsonPropertyName("actionAfterRetentionPeriod")] public RetentionAction ActionAfterRetentionPeriod { get; set; }
        [Required, JsonPropertyName("retentionTrigger")] public RetentionEventType RetentionTrigger { get; set; }
        [Range(1, int.MaxValue), JsonPropertyName("retentionDurationDays")] public int RetentionDurationDays { get; set; }
        [JsonPropertyName("isInUse")] public bool IsInUse { get; set; }
    }

    [Description("Please review the Microsoft Purview retention-label description changes.")]
    public sealed class RetentionLabelPatchInput
    {
        [JsonPropertyName("descriptionForUsers")] public string? DescriptionForUsers { get; set; }
        [JsonPropertyName("descriptionForAdmins")] public string? DescriptionForAdmins { get; set; }
    }

    [Description("Please confirm the unused retention-label ID to delete: {0}")]
    public sealed class DeleteRetentionLabelInput : IHasName
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum RetentionBehavior { DoNotRetain, Retain, RetainAsRecord, RetainAsRegulatoryRecord }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum RetentionAction { None, Delete, StartDispositionReview, Relabel, PermanentlyDelete }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum RetentionEventType { DateOfEvent, DateOfCreation, DateOfLastModification, DateOfLabeling }
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphEdiscoveryCases
{
    private const string Path = "/v1.0/security/cases/ediscoveryCases";

    [Description("Create a Microsoft Purview eDiscovery case.")]
    [McpServerTool(Title = "Create Purview eDiscovery case", Name = "graph_purview_ediscovery_cases_create",
        Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphEdiscoveryCases_Create(
        [Description("Display name of the new eDiscovery case.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional case description.")] string? description = null,
        [Description("Optional external case reference used by another system.")] string? externalId = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new EdiscoveryCaseInput
        {
            DisplayName = displayName, Description = description, ExternalId = externalId,
        }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
        return GraphPurview.WriteAsync(requestContext, HttpMethod.Post, Path, new
        {
            displayName = input.DisplayName.Trim(), description = input.Description, externalId = input.ExternalId,
        }, "Microsoft Purview eDiscovery case created.", cancellationToken);
    });

    [Description("Update the editable metadata of a Microsoft Purview eDiscovery case. Only supplied values are changed.")]
    [McpServerTool(Title = "Update Purview eDiscovery case", Name = "graph_purview_ediscovery_cases_update",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphEdiscoveryCases_Update(
        [Description("eDiscovery case ID.")] string caseId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Replacement display name.")] string? displayName = null,
        [Description("Replacement description. Supply an empty string to clear it.")] string? description = null,
        [Description("Replacement external case reference. Supply an empty string to clear it.")] string? externalId = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var id = GraphToolSupport.ValidateId(caseId.Trim());
        const string required = "At least one case field must be supplied.";
        if (displayName is null && description is null && externalId is null)
            throw new ValidationException(required);

        var input = requestContext.Elicit(new EdiscoveryCasePatchInput
        {
            DisplayName = displayName, Description = description, ExternalId = externalId,
        }, cancellationToken);
        var fields = new Dictionary<string, string>();
        if (input.DisplayName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(input.DisplayName);
            fields["displayName"] = input.DisplayName.Trim();
        }
        if (input.Description is not null) fields["description"] = input.Description;
        if (input.ExternalId is not null) fields["externalId"] = input.ExternalId;
        if (fields.Count == 0) throw new ValidationException(required);

        return GraphPurview.WriteAsync(requestContext, HttpMethod.Patch, ItemPath(id), fields,
            "Microsoft Purview eDiscovery case updated.", cancellationToken);
    });

    [Description("Permanently delete a Microsoft Purview eDiscovery case after explicit confirmation.")]
    [McpServerTool(Title = "Delete Purview eDiscovery case", Name = "graph_purview_ediscovery_cases_delete",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphEdiscoveryCases_Delete(
        [Description("eDiscovery case ID.")] string caseId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var id = GraphToolSupport.ValidateId(caseId.Trim());
        return requestContext.ConfirmAndDeleteAsync<DeleteEdiscoveryCaseInput>(id,
            ct => GraphPurview.DeleteAsync(requestContext, ItemPath(id), ct),
            "Microsoft Purview eDiscovery case deleted.", cancellationToken, exactMatch: true);
    });

    private static string ItemPath(string id) => $"{Path}/{Uri.EscapeDataString(id)}";

    [Description("Please review the new Microsoft Purview eDiscovery case.")]
    public sealed class EdiscoveryCaseInput
    {
        [Required, JsonPropertyName("displayName")] public string DisplayName { get; set; } = default!;
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("externalId")] public string? ExternalId { get; set; }
    }

    [Description("Please review the Microsoft Purview eDiscovery case changes.")]
    public sealed class EdiscoveryCasePatchInput
    {
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("externalId")] public string? ExternalId { get; set; }
    }

    [Description("Please confirm the eDiscovery case ID to permanently delete: {0}")]
    public sealed class DeleteEdiscoveryCaseInput : IHasName
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }
}

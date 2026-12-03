using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphOutlookCalendarGroups
{
    [Description("Create a personal Outlook calendar group for the signed-in user. This is not a Microsoft 365 Group.")]
    [McpServerTool(Title = "Create Outlook calendar group", Name = "graph_outlook_calendar_groups_create",
        UseStructuredContent = true, OutputSchemaType = typeof(CalendarGroup), Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> Create(
        [Description("Calendar-group name.")] string name,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new CalendarGroupInput { Name = name }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Name);
        return requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(() =>
            client.Me.CalendarGroups.PostAsync(new CalendarGroup { Name = input.Name.Trim() }, cancellationToken: cancellationToken)));
    });

    [Description("Delete a personal Outlook calendar group. This does not delete Microsoft 365 Groups.")]
    [McpServerTool(Title = "Delete Outlook calendar group", Name = "graph_outlook_calendar_groups_delete",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> Delete(
        [Description("Outlook calendar-group ID to delete.")] string calendarGroupId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<DeleteCalendarGroupInput>(GraphToolSupport.ValidateId(calendarGroupId),
            ct => client.Me.CalendarGroups[calendarGroupId].DeleteAsync(cancellationToken: ct),
            "Outlook calendar group deleted.", cancellationToken, exactMatch: true));

    [Description("Review the new personal Outlook calendar group.")]
    public sealed class CalendarGroupInput
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }

    [Description("Please confirm the personal Outlook calendar-group ID to delete: {0}")]
    public sealed class DeleteCalendarGroupInput : IHasName
    {
        [Required] public string Name { get; set; } = default!;
    }
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models.Security;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphAudit
{
    [Description("Create a Purview audit log query. Please select a date range less than 6 months.")]
    [McpServerTool(Title = "Create audit log query", UseStructuredContent = true,
        OutputSchemaType = typeof(AuditLogQuery), OpenWorld = false, Destructive = true)]
    public static async Task<CallToolResult?> GraphAudit_CreateLogQuery(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The audit query filter.")] string filter,
        [Description("The audit query display name.")] string? displayName = null,
        [Description("The audit query start date.")] DateTimeOffset? startTime = null,
        [Description("The audit query end date.")] DateTimeOffset? endTime = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new GraphNewAuditLogQuery
            {
                Filter = filter ?? string.Empty,
                DisplayName = displayName ?? string.Empty,
                StartDateTime = startTime,
                EndDateTime = endTime,
            }, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var query = new AuditLogQuery
            {
                KeywordFilter = input.Filter,
                DisplayName = string.IsNullOrWhiteSpace(input.DisplayName)
                    ? now.ToString("'Audit query 'yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) : input.DisplayName,
                FilterStartDateTime = input.StartDateTime ?? now.AddDays(-7),
                FilterEndDateTime = input.EndDateTime ?? now,
                RecordTypeFilters = ParseRecordTypes(input.RecordTypeFilters),
                OperationFilters = Split(input.OperationFilters),
                UserPrincipalNameFilters = Split(input.UserPrincipalNameFilters),
                IpAddressFilters = Split(input.IpAddressFilters),
                ObjectIdFilters = Split(input.ObjectIdFilters),
                AdministrativeUnitIdFilters = Split(input.AdministrativeUnitIdFilters),
            };
            return await client.Security.AuditLog.Queries.PostAsync(query, cancellationToken: cancellationToken);
        }));

    private static List<string>? Split(string? values) => string.IsNullOrWhiteSpace(values) ? null :
        [.. values.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

    private static List<AuditLogRecordType?> ParseRecordTypes(string? values)
    {
        var types = new List<AuditLogRecordType?>();
        foreach (var value in Split(values) ?? [])
        {
            if (!Enum.TryParse<AuditLogRecordType>(value, ignoreCase: true, out var type) || !Enum.IsDefined(type))
                throw new ValidationException("Invalid audit log record type.");
            types.Add(type);
        }
        return types;
    }

    [Description("Please fill in the audit log query details.")]
    private sealed class GraphNewAuditLogQuery
    {
        [JsonPropertyName("displayName"), Description("Optional display name for the saved query.")]
        public string? DisplayName { get; set; }

        [JsonPropertyName("startDateTime"), Description("Start of time range (UTC). Default: now minus seven days.")]
        public DateTimeOffset? StartDateTime { get; set; }

        [JsonPropertyName("endDateTime"), Description("End of time range (UTC). Default: now.")]
        public DateTimeOffset? EndDateTime { get; set; }

        [JsonPropertyName("filter"), Required, Description("The query filter.")]
        public string Filter { get; set; } = string.Empty;

        // MCP form inputs are primitive; use comma-separated fields for the Graph collections.
        [JsonPropertyName("recordTypeFilters"), Description("Comma-separated record types, e.g. sharePoint, sharePointFileOperation, oneDrive.")]
        public string? RecordTypeFilters { get; set; }

        [JsonPropertyName("operationFilters"), Description("Comma-separated operation names, e.g. FileRecycled, FileDeleted, FileDownloaded.")]
        public string? OperationFilters { get; set; }

        [JsonPropertyName("userPrincipalNameFilters"), Description("Comma-separated user principal names.")]
        public string? UserPrincipalNameFilters { get; set; }

        [JsonPropertyName("ipAddressFilters"), Description("Comma-separated IP addresses.")]
        public string? IpAddressFilters { get; set; }

        [JsonPropertyName("objectIdFilters"), Description("Comma-separated object IDs (for SharePoint/OneDrive, full file or folder paths).")]
        public string? ObjectIdFilters { get; set; }

        [JsonPropertyName("administrativeUnitIdFilters"), Description("Comma-separated administrative unit IDs.")]
        public string? AdministrativeUnitIdFilters { get; set; }
    }
}

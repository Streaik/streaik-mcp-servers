using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Simplicate.Hours.Models;

namespace Streaik.Mcp.Servers.Simplicate.Hours;

public static partial class SimplicateHours
{
    [Description("Get registered hours in Simplicate optionally filtered by date range, project, or employee.")]
    [McpServerTool(Title = "Get Simplicate hours",
        Name = "simplicate_hours_get_hours",
        UseStructuredContent = true,
        OutputSchemaType = typeof(SimplicateData<SimplicateHourItem>),
        OpenWorld = false, ReadOnly = true)]
    public static async Task<CallToolResult> SimplicateHours_GetHours(
        IServiceProvider serviceProvider,
        [Description("Start date for filtering (inclusive), format yyyy-MM-dd. Optional.")] string? fromDate = null,
        [Description("End date for filtering (inclusive), format yyyy-MM-dd. Optional.")] string? toDate = null,
        [Description("Approval status label to filter by. Optional.")] ApprovalStatusLabel? approvalStatusLabel = null,
        [Description("Invoiced status label to filter by. Optional.")] InvoiceStatus? invoiceStatus = null,
        [Description("Project name to filter by. Optional.")] string? projectName = null,
        [Description("Employee name to filter by. Optional.")] string? employeeName = null,
        [Description("The limit of max allowed results.")] int? limit = null,
        [Description("The offset to search from.")] int? offset = null,
        CancellationToken cancellationToken = default)
    {
        var filters = new List<string>();

        if (!string.IsNullOrWhiteSpace(fromDate))
            filters.Add($"q[start_date][ge]={Uri.EscapeDataString(fromDate)}");
        if (!string.IsNullOrWhiteSpace(toDate))
            filters.Add($"q[start_date][le]={Uri.EscapeDataString(toDate)}");

        if (!string.IsNullOrWhiteSpace(projectName)) filters.Add($"q[project.name]=*{Uri.EscapeDataString(projectName)}*");
        if (!string.IsNullOrWhiteSpace(employeeName)) filters.Add($"q[employee.name]=*{Uri.EscapeDataString(employeeName)}*");
        if (approvalStatusLabel.HasValue) filters.Add($"q[approvalstatus.label]=*{Uri.EscapeDataString(approvalStatusLabel.Value.ToString())}*");
        if (invoiceStatus.HasValue) filters.Add($"q[invoice_status]=*{Uri.EscapeDataString(invoiceStatus.Value.ToString())}*");
        return LocalToolSupport.Structured(await serviceProvider.Simplicate().ReadSearchAsync<SimplicateHourItem>(
            "/hours/hours", string.Join("&", filters), limit, offset, cancellationToken));
    }
}

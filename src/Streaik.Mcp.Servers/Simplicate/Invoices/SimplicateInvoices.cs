using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Simplicate.Invoices.Models;

namespace Streaik.Mcp.Servers.Simplicate.Invoices;

public static partial class SimplicateInvoices
{
    [McpServerTool(OpenWorld = false,
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(SimplicateData<SimplicateInvoice>),
        Name = "simplicate_invoices_get_invoices",
        Title = "Get Simplicate invoices",
        ReadOnly = true)]
    [Description("Get Simplicate invoices with optional filters.")]
    public static async Task<CallToolResult> SimplicateInvoices_GetInvoices(
        IServiceProvider serviceProvider,
        [Description("Optional organization name filter")] string? organizationName = null,
        [Description("Optional status label filter")] string? statusLabel = null,
        [Description("The limit of max allowed results.")] int? limit = null,
        [Description("The offset to search from.")] int? offset = null,
        CancellationToken cancellationToken = default)
    {
        var filters = new List<string>();

        if (!string.IsNullOrWhiteSpace(organizationName))
            filters.Add($"q[organization.name]=*{Uri.EscapeDataString(organizationName)}*");

        if (!string.IsNullOrWhiteSpace(statusLabel))
            filters.Add($"q[status.label]={Uri.EscapeDataString(statusLabel)}");
        return LocalToolSupport.Structured(await serviceProvider.Simplicate().ReadSearchAsync<SimplicateInvoice>(
            "/invoices/invoice", string.Join("&", filters), limit, offset, cancellationToken));
    }
}

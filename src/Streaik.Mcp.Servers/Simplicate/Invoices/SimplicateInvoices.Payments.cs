using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Simplicate.Invoices.Models;

namespace Streaik.Mcp.Servers.Simplicate.Invoices;

public static partial class SimplicateInvoices
{
    [McpServerTool(Name = "simplicate_invoices_get_payments", OpenWorld = false, Destructive = false, ReadOnly = true,
        UseStructuredContent = true, OutputSchemaType = typeof(SimplicateData<SimplicatePayment>))]
    [Description("Returns a list of payments received on the given date.")]
    public static async Task<CallToolResult> SimplicateInvoices_GetPayments(IServiceProvider serviceProvider,
        [Description("Payment date (yyyy-MM-dd).")] string paymentDate, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentDate);
        var payments = await serviceProvider.Simplicate().ReadSearchAsync<SimplicatePayment>("/invoices/payment",
            $"q[date]={Uri.EscapeDataString(paymentDate)}", null, null, cancellationToken);
        return LocalToolSupport.Structured(new SimplicateData<SimplicatePayment> { Data = payments.Data });
    }
}

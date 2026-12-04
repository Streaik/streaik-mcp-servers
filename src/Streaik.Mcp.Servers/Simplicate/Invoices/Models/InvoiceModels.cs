using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Streaik.Mcp.Servers.Simplicate.Invoices.Models;

public class SimplicateInvoice
{
    [JsonPropertyName("my_organization_profile")]
    public MyOrganizationProfile? MyOrganizationProfile { get; set; }

    [JsonPropertyName("organization")]
    public SimplicateOrganization? Organization { get; set; }

    [JsonPropertyName("payment_term")]
    public SimplicatePaymentTerm? PaymentTerm { get; set; }

    [JsonPropertyName("projects")]
    public IEnumerable<SimplicateProject>? Projects { get; set; }

    [JsonPropertyName("total_including_vat")]
    public decimal TotalIncludingVat { get; set; }

    [JsonPropertyName("total_excluding_vat")]
    public decimal TotalExcludingVat { get; set; }

    [JsonPropertyName("total_outstanding")]
    public decimal TotalOutstanding { get; set; }

    [JsonPropertyName("date")]
    public string? Date { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("days_open")]
    public int? DaysOpen
    {
        get
        {
            return TryParseInvoiceDate(out var date) ? (int)(DateTime.UtcNow - date).TotalDays : null;
        }
    }

    [JsonPropertyName("days_overdue")]
    public int? DaysOverdue
    {
        get
        {
            return TryParseInvoiceDate(out var date) && int.TryParse(PaymentTerm?.Days, CultureInfo.InvariantCulture, out var days)
                ? (int)((DateTime.UtcNow - date).TotalDays - days) : null;
        }
    }


    [JsonPropertyName("invoice_number")]
    public string? InvoiceNumber { get; set; }

    private bool TryParseInvoiceDate(out DateTime date) =>
        DateTime.TryParse(Date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date);
}

public class SimplicatePayment
{
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("date")]
    public string Date { get; set; } = null!;

    [JsonPropertyName("invoice_id")]
    public string InvoiceId { get; set; } = null!;
}

public class MyOrganizationProfile
{
    [JsonPropertyName("organization")]
    public SimplicateOrganization? Organization { get; set; }
}

public class SimplicateOrganization
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public class SimplicateProjectManager
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public class SimplicateProject
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("project_manager")]
    public SimplicateProjectManager? ProjectManager { get; set; }
}

public class SimplicatePaymentTerm
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("days")]
    public string Days { get; set; } = string.Empty;

}

public enum InvoiceStatusLabel
{
    [EnumMember(Value = "Payed")]
    Payed,
    [EnumMember(Value = "Sended")]
    Sended,
    [EnumMember(Value = "Expired")]
    Expired,
    [EnumMember(Value = "Concept")]
    Concept
}

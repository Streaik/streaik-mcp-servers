using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Simplicate.Sales;

public static partial class SimplicateSales
{
    [Description("Get Simplicate sales with optional filters.")]
    [McpServerTool(Title = "Get Simplicate sales",
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(SimplicateData<SimplicateSalesItem>),
        ReadOnly = true)]
    public static async Task<CallToolResult> SimplicateSales_GetSales(
        IServiceProvider serviceProvider,
        [Description("Status label filter (e.g. open/scored/missed). Optional.")] string? statusLabel = null,
        [Description("Progress (stage) label filter. Optional.")] string? progressLabel = null,
        [Description("Responsible employee name (contains). Optional.")] string? responsibleEmployeeName = null,
        [Description("Organization name (contains). Optional.")] string? organisationName = null,
        [Description("Person full name (exact). Optional.")] string? personName = null,
        [Description("Team name (contains). Optional.")] string? teamName = null,
        [Description("Source name (exact). Optional.")] string? sourceName = null,
        [Description("The limit of max allowed results.")] int? limit = null,
        [Description("The offset to search from.")] int? offset = null,
        CancellationToken cancellationToken = default)
    {
        var filters = new List<string>();

        if (!string.IsNullOrWhiteSpace(statusLabel)) filters.Add($"q[status.label]={Uri.EscapeDataString(statusLabel)}");
        if (!string.IsNullOrWhiteSpace(progressLabel)) filters.Add($"q[progress.label]={Uri.EscapeDataString(progressLabel)}");
        if (!string.IsNullOrWhiteSpace(responsibleEmployeeName)) filters.Add($"q[responsible_employee.name]=*{Uri.EscapeDataString(responsibleEmployeeName)}*");
        if (!string.IsNullOrWhiteSpace(organisationName)) filters.Add($"q[organization.name]=*{Uri.EscapeDataString(organisationName)}*");
        if (!string.IsNullOrWhiteSpace(personName)) filters.Add($"q[person.full_name]={Uri.EscapeDataString(personName)}");
        if (!string.IsNullOrWhiteSpace(teamName)) filters.Add($"q[teams.name]=*{Uri.EscapeDataString(teamName)}*");
        if (!string.IsNullOrWhiteSpace(sourceName)) filters.Add($"q[source.name]={Uri.EscapeDataString(sourceName)}");
        return LocalToolSupport.Structured(await serviceProvider.Simplicate().ReadSearchAsync<SimplicateSalesItem>(
            "/sales/sales", string.Join("&", filters), limit, offset, cancellationToken));
    }

    [Description("Get Simplicate sales quotes with optional pagination.")]
    [McpServerTool(Title = "Get Simplicate sales quotes",
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(SimplicateData<SimplicateQuoteItem>),
        ReadOnly = true)]
    public static async Task<CallToolResult> SimplicateSales_GetSalesQuotes(
        IServiceProvider serviceProvider,
        [Description("The limit of max allowed results.")] int? limit = null,
        [Description("The offset to search from.")] int? offset = null,
        CancellationToken cancellationToken = default)
        => LocalToolSupport.Structured(await serviceProvider.Simplicate().ReadSearchAsync<SimplicateQuoteItem>(
            "/sales/quote", "", limit, offset, cancellationToken));
}

public sealed class SimplicateSalesItem
{
    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? created_at { get; set; }

    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? updated_at { get; set; }

    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? expected_closing_date { get; set; }

    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? start_date { get; set; }

    public SalesStatus? status { get; set; }
    public SalesProgress? progress { get; set; }
    public decimal? expected_revenue { get; set; }
    public Organization? organization { get; set; }
    public Employee? responsible_employee { get; set; }
    public Team[]? teams { get; set; }
    public Source? source { get; set; }
    public decimal? chance_to_score { get; set; }

}

public sealed class SimplicateQuoteItem
{
    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? quote_date { get; set; }     // aka date

    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? created_at { get; set; }

    [JsonConverter(typeof(SimplicateDateTimeConverter))]
    public DateTime? updated_at { get; set; }
    public QuoteStatus? quotestatus { get; set; }
    public decimal? total_excl { get; set; }
    public QuoteTemplate? quotetemplate { get; set; }
    public Organization? organization { get; set; }
    public Employee? responsible_employee { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement> AdditionalProperties { get; set; } = [];
}

public sealed class SalesStatus { public string? label { get; set; } }
public sealed class SalesProgress { public string? label { get; set; } }
public sealed class QuoteStatus { public string? label { get; set; } }
public sealed class QuoteTemplate { public string? label { get; set; } }
public sealed class Organization
{
    public string? id { get; set; }
    public string? name { get; set; }
    public string? relation_number { get; set; }
}
public sealed class Employee { public string? name { get; set; } }
public sealed class Team { public string? name { get; set; } }
public sealed class Source { public string? name { get; set; } }


public class SimplicateDateTimeConverter : JsonConverter<DateTime?>
{
    private const string Format = "yyyy-MM-dd HH:mm:ss";

    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        var str = reader.GetString();
        if (string.IsNullOrWhiteSpace(str))
            return null;

        if (DateTime.TryParseExact(str,
                                   Format,
                                   CultureInfo.InvariantCulture,
                                   DateTimeStyles.AssumeLocal,
                                   out var dt))
        {
            return dt;
        }

        // fallback: try normal parsing
        if (DateTime.TryParse(str, out dt))
            return dt;

        return null;
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value.HasValue)
            writer.WriteStringValue(value.Value.ToString(Format));
        else
            writer.WriteNullValue();
    }
}

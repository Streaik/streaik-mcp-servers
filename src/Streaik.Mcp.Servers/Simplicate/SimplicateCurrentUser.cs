using System.ComponentModel;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class SimplicateCurrentUser
{
    [Description("Get current user profile from Simplicate. Requires the Entra host because legacy employee resolution uses the signed-in Microsoft profile.")]
    [McpServerTool(ReadOnly = true)]
    public static async Task<CallToolResult> Simplicate_GetCurrentUser(IServiceProvider services, CancellationToken ct)
    {
        var obo = services.GetService<IMcpOnBehalfOf>() ?? throw new McpException("Current user lookup requires Microsoft Entra sign-in. Use resources to read Simplicate records with API credentials.");
        const string select = "id,name,employment_status,function,work_email,work_phone,hourly_sales_tariff";
        var token = await obo.GetAccessTokenAsync("graph.microsoft.com", ct);
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(SimplicateHosting.RestClient);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=mail,userPrincipalName");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new McpException("Unable to read the signed-in Microsoft profile.");
        var profile = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        var email = profile?["mail"]?.GetValue<string>() ?? profile?["userPrincipalName"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(email)) throw new McpException("The signed-in Microsoft profile has no work email.");
        var result = await services.Simplicate().PageAsync<Employee>($"/hrm/employee?q[work_email]=*{Uri.EscapeDataString(email)}&select={select}&limit=10", ct);
        var employee = result?.Data?.FirstOrDefault(item => string.Equals(item.WorkEmail, email, StringComparison.OrdinalIgnoreCase));
        return employee is null ? LocalToolSupport.Text("No Simplicate employee matches the signed-in Microsoft profile.", error: true) : LocalToolSupport.Structured(employee);
    }

    private sealed record Employee(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("function")] string? Function,
        [property: JsonPropertyName("employment_status")] string? EmploymentStatus,
        [property: JsonPropertyName("hourly_sales_tariff")] string? HourlySalesTariff,
        [property: JsonPropertyName("work_phone")] string? WorkPhone,
        [property: JsonPropertyName("work_email")] string? WorkEmail);
}

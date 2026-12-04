using System.Text.Json.Nodes;
using Streaik.Mcp.Servers.Simplicate.Hours.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.Simplicate.Hours;

public static partial class SimplicateHours
{
    private static string Label(JsonObject item)
        => Text(item, "full_name") ?? Text(item, "name") ?? Text(item, "label") ?? Text(item, "id")!;

    // This method is called only while building the initial form, never on resume or after a write.
    private static async Task<Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildOverridesAsync<T>(
        IServiceProvider services, RequestContext<CallToolRequestParams> context, T dto, CancellationToken ct)
    {
        var overrides = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>();
        var tables = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var property in typeof(T).GetProperties())
        {
            var key = property.GetJsonPropertyName();
            var current = property.GetValue(dto) as string;
            string[]? choices = key == "source" ? ["schedule", "timer", "timesheet"]
                : key == "type" && typeof(T) == typeof(SimplicateHoursTypeWrite) ? ["Work Type"]
                : key == "type" && typeof(T) == typeof(SimplicateTimesheetRowWrite) ? ["hours", "costs", "mileage"] : null;
            if (choices is not null)
            {
                overrides[key] = SimplicateFormFields.LookupSchema(property.Name, current,
                    choices.Select(value => new JsonObject { ["id"] = value, ["label"] = value }), Label);
                continue;
            }
            var endpoint = key switch
            {
                "employee_id" => "/hrm/employee",
                "project_id" => "/projects/project",
                "projectservice_id" or "project_service_id" => "/projects/service",
                "type_id" => "/hours/hourstype",
                "approvalstatus_id" => "/hours/approvalstatus",
                "absence_type_id" => "/hrm/absencetype",
                "leave_type_id" => "/hrm/leavetype",
                "vatclass_id" => "/invoices/vatclass",
                "itemtype_id" when dto is SimplicateTimesheetRowWrite { Type: "hours" } => "/hours/hourstype",
                _ => null
            };
            if (endpoint is null) continue;
            if (!tables.TryGetValue(endpoint, out var items))
            {
                try { items = await services.Simplicate().FormLookupAsync(endpoint, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { items = []; }
                tables[endpoint] = items;
            }
            var options = items.Where(item => Text(item, "id") is not null && item["blocked"]?.GetValue<bool>() != true).ToList();
            if (options.Count == 0)
            {
                overrides[key] = new ElicitRequestParams.StringSchema
                {
                    Title = property.Name, Description = property.GetDescription(), Default = current
                };
                continue;
            }
            // Services include their project in the label so duplicate service names remain distinguishable.
            overrides[key] = SimplicateFormFields.LookupSchema(property.Name, current, options,
                item => endpoint == "/projects/service" && Text(item["project"], "name") is string project
                    ? $"{Label(item)} — {project}" : Label(item));
        }
        return overrides;
    }
}

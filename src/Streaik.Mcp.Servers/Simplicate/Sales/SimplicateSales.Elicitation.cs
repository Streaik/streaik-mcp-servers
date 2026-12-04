using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Servers.Simplicate.Sales;

public static partial class SimplicateSales
{
    private static async Task<List<JsonObject>> ReadChoicesAsync(SimplicateApi api, string endpoint, string query, CancellationToken ct)
    {
        try { return await api.FormLookupAsync(endpoint, ct, query); }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; }
    }

    private static async Task<Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildSalesOverridesAsync(
        SimplicateApi api, SimplicateNewSales dto, CancellationToken ct)
    {
        var overrides = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>();
        // Each table is downloaded once even when several form fields use it.
        var organizations = await ReadChoicesAsync(api, "/crm/organization", "sort=name", ct);
        foreach (var (key, title, value) in new[]
        {
            ("organization_id", "Customer organization", dto.OrganizationId),
            ("lost_to_competitor_id", "Lost to competitor", dto.LostToCompetitorId),
            ("invoice_recipient_organization_id", "Invoice-recipient organization", dto.InvoiceRecipientOrganizationId)
        }) overrides[key] = SimplicateFormFields.LookupSchema(title, value, organizations, item => Text(item, "name"));

        var persons = await ReadChoicesAsync(api, "/crm/person", "sort=full_name", ct);
        foreach (var (key, title, value) in new[]
        {
            ("person_id", "Customer person", dto.PersonId),
            ("contact_person_id", "Person in sales contact", dto.ContactPersonId),
            ("invoice_recipient_person_id", "Invoice-recipient person", dto.InvoiceRecipientPersonId)
        }) overrides[key] = SimplicateFormFields.LookupSchema(title, value, persons, item => Text(item, "full_name"));

        var contacts = await ReadChoicesAsync(api, "/crm/contactperson", "", ct);
        foreach (var (key, title, value) in new[]
        {
            ("contact_id", "Customer contact", dto.ContactId),
            ("invoice_recipient_contact_id", "Invoice-recipient contact", dto.InvoiceRecipientContactId)
        }) overrides[key] = SimplicateFormFields.LookupSchema(title, value, contacts,
            item => $"{Text(item["person"], "full_name") ?? Text(item, "person_id")} — {Text(item["organization"], "name")}");

        foreach (var (key, title, endpoint, label, value) in new[]
        {
            ("my_organization_profile_id", "Own organization profile", "/crm/myorganizationprofile", "name", dto.MyOrganizationProfileId),
            ("progress_id", "Sales progress", "/sales/salesprogress", "label", dto.ProgressId),
            ("source_id", "Sales source", "/sales/salessource", "name", dto.SourceId),
            ("status_id", "Sales status", "/sales/salesstatus", "label", dto.StatusId),
            ("reason_id", "Sales reason", "/sales/salesreason", "name", dto.ReasonId)
        })
        {
            var items = await ReadChoicesAsync(api, endpoint, "sort=" + label, ct);
            overrides[key] = SimplicateFormFields.LookupSchema(title, value, items, item => Text(item, label));
        }

        var teams = await ReadChoicesAsync(api, "/hrm/team", "sort=name&select=id,name,blocked,employees.", ct);
        var employees = teams.SelectMany(team => (team["employees"] as JsonArray)?.OfType<JsonObject>() ?? [])
            .Where(employee => Text(employee, "id") is not null && employee["blocked"]?.GetValue<bool>() != true)
            .DistinctBy(employee => Text(employee, "id"), StringComparer.Ordinal).Take(201).ToArray();
        overrides["responsible_employee_id"] = SimplicateFormFields.LookupSchema("Responsible employee", dto.ResponsibleEmployeeId,
            employees.Length <= 200 ? employees : [], employee => Text(employee, "name") ?? Text(employee, "full_name"));

        var options = SimplicateFormFields.LookupOptions(teams, item => Text(item, "name")).ToList();
        if (options.Count > 0)
        {
            foreach (var id in SplitTeamIds(dto.TeamIds ?? ""))
                if (options.All(option => option.Const != id)) options.Add(new() { Const = id, Title = $"Current team ({id})" });
            overrides["team_ids"] = new ElicitRequestParams.TitledMultiSelectEnumSchema
            {
                Title = "Teams", Description = "Select teams; deselect a team to remove its assignment.",
                Default = SplitTeamIds(dto.TeamIds ?? ""),
                Items = new ElicitRequestParams.TitledEnumItemsSchema { AnyOf = [.. options] }
            };
        }
        return overrides;
    }

    private static async Task<Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>> BuildServiceOverridesAsync(
        SimplicateApi api, SimplicateSalesServiceWrite dto, CancellationToken ct)
    {
        var defaults = await ReadChoicesAsync(api, "/services/defaultservice", "sort=name", ct);
        var groups = await ReadChoicesAsync(api, "/sales/revenuegroup", "sort=label", ct);
        return new()
        {
            ["default_service_id"] = SimplicateFormFields.LookupSchema("Default service", dto.DefaultServiceId, defaults, item => Text(item, "name")),
            ["revenue_group_id"] = SimplicateFormFields.LookupSchema("Revenue group", dto.RevenueGroupId, groups, item => Text(item, "label")),
            ["invoice_method"] = FixedChoiceSchema("Invoice method", dto.InvoiceMethod, ["FixedFee"]),
            ["subscription_cycle"] = FixedChoiceSchema("Subscription cycle", dto.SubscriptionCycle, ["Month", "Quarter", "Half_a_year", "Year"])
        };
    }

    private static ElicitRequestParams.TitledSingleSelectEnumSchema FixedChoiceSchema(string title, string? current, string[] values)
        => new() { Title = title, Default = current, OneOf = [.. values.Concat(current is null ? [] : [current]).Distinct(StringComparer.Ordinal).Select(value => new ElicitRequestParams.EnumSchemaOption
        { Const = value, Title = value == "Half_a_year" ? "Half a year" : value })] };
}

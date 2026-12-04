using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.Simplicate.SimplicateOutlook;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class SimplicateContactSync
{
    private const string Folder = "Simplicate";
    private const string Marker = "SimplicateContactpersonId:";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    [McpServerTool(Name = "simplicate_crm_sync_contacts_to_outlook", Title = "Sync Simplicate contacts to Outlook",
        ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sync active Simplicate contactpersons assigned to you or selected teams into your own Outlook Simplicate folder. Unmanaged contacts are never changed.")]
    public static async Task<CallToolResult> SyncContactsToOutlook(IServiceProvider services, RequestContext<CallToolRequestParams> context,
        [Description("Optional comma-separated Simplicate team names to include alongside your relation-manager contacts.")] string? teamNamesCsv = null,
        [Description("Optionally remove stale contacts previously managed by the sync. Requires a separate user confirmation form.")] bool pruneStale = false,
        CancellationToken ct = default)
    {
        var teams = (teamNamesCsv ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(Names).ToArray();
        if (teams.Length > 20 || teams.Any(name => name.Length > 200 || name.Contains('*') || name.Any(char.IsControl)))
            throw new McpException("Supply up to 20 exact Simplicate team names (no wildcard characters).");

        var obo = services.GetService<IMcpOnBehalfOf>() ?? throw new McpException("This sync requires Microsoft Entra sign-in.");
        string token;
        try { token = await obo.GetAccessTokenAsync(Host, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
        { throw new McpException("Microsoft Graph delegated access was not granted. Check User.Read and Contacts.ReadWrite consent."); }

        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        var outlook = new SimplicateOutlook(client, token);
        var me = await outlook.SendAsync(HttpMethod.Get, "/v1.0/me?$select=mail,userPrincipalName", null, ct);
        var email = (Text(me, "mail") ?? Text(me, "userPrincipalName"))?.Trim();
        if (email is null) throw new McpException("The signed-in Outlook user has no usable work email.");

        var api = services.Simplicate();
        var employees = await ReadAllAsync(api, "/hrm/employee", $"q[work_email]={Uri.EscapeDataString(email)}&select=id,name,work_email&sort=id", ct);
        var employee = employees.Where(row => Names.Equals(Text(row, "work_email")?.Trim(), email)).ToArray();
        if (employee.Length != 1 || Text(employee[0], "id") is not { } employeeId)
            throw new McpException("Expected exactly one Simplicate employee matching the signed-in Microsoft profile.");

        const string personFields = "id,first_name,family_name,full_name,email,is_active,teams.,linked_as_contact_to_organization.";
        Task<List<JsonObject>> Persons(string filter) => ReadAllAsync(api, "/crm/person",
            $"q[is_active]=true&{filter}&select={personFields}&sort=id", ct);
        var owned = await Persons($"q[relation_manager.id]={Uri.EscapeDataString(employeeId)}");
        var persons = new List<JsonObject>(owned);
        var teamFetch = new List<object>();
        foreach (var team in teams)
        {
            var rows = await Persons($"q[teams.name]={Uri.EscapeDataString(team)}");
            persons.AddRange(rows);
            teamFetch.Add(new { Team = team, Persons = rows.Count });
        }

        var candidates = new Dictionary<string, Candidate>(Names);
        var organizations = new Dictionary<string, string?>(Names);
        var flattened = 0;
        var skipped = 0;
        foreach (var person in persons)
        {
            var categories = (person["teams"] as JsonArray)?.OfType<JsonObject>()
                .Where(team => !IsFalse(team, "value")).Select(team => Text(team, "name")?.Trim()).OfType<string>() ?? [];
            if (IsFalse(person, "is_active") || person["linked_as_contact_to_organization"] is not JsonArray links) continue;
            foreach (var node in links)
            {
                flattened++;
                if (node is not JsonObject link || Text(link, "id")?.Trim() is not { } id || id.Any(char.IsControl)) { skipped++; continue; }
                if (IsFalse(link, "is_active")) continue;
                var givenName = Text(person, "first_name");
                var surname = Text(person, "family_name");
                var address = (Text(link, "work_email") ?? Text(person, "email"))?.Trim();
                var displayName = Text(person, "full_name") ?? string.Join(' ', new[] { givenName, surname }.OfType<string>());
                if (displayName.Length == 0) displayName = address ?? Text(person, "id") ?? id;
                var company = Text(link, "organization_id");
                var candidate = new Candidate(id, givenName, surname, displayName, address, Text(link, "work_function"),
                    Text(link, "work_mobile"), company, new HashSet<string>(categories, Names));
                if (candidates.TryGetValue(id, out var previous))
                {
                    previous.Categories.UnionWith(candidate.Categories);
                    candidates[id] = previous with
                    {
                        Email = previous.Email ?? candidate.Email, Job = previous.Job ?? candidate.Job,
                        Mobile = previous.Mobile ?? candidate.Mobile, Organization = previous.Organization ?? candidate.Organization,
                    };
                }
                else candidates.Add(id, candidate);
            }
        }

        foreach (var organization in candidates.Values.Select(contact => contact.Organization).OfType<string>().Distinct(Names))
        {
            var id = organization.StartsWith("organization:", StringComparison.OrdinalIgnoreCase) ? organization : "organization:" + organization;
            var result = await api.ItemAsync<JsonObject>("/crm/organization/" + Uri.EscapeDataString(id), ct);
            if (result?.Errors?.Any() == true) throw new McpException("Simplicate could not resolve a contact's organization.");
            organizations[organization] = Text(result?.Data, "name") ?? organization;
        }

        var folders = await outlook.ListAsync(Folders, "id,displayName", ct);
        var matchingFolders = folders.Where(row => Names.Equals(Text(row, "displayName"), Folder)).ToArray();
        if (matchingFolders.Length > 1) throw new McpException("More than one Outlook contact folder is named Simplicate. No contacts were changed.");
        string? path = matchingFolders.Length == 1 ? $"{Folders}/{Segment(Text(matchingFolders[0], "id"))}/contacts" : null;
        var existing = path is null ? [] : await outlook.ListAsync(path, "id,personalNotes", ct);
        var marked = existing.Select(row => (Id: Text(row, "id"), Marker: MarkerId(row))).Where(item => item.Marker is not null).ToArray();
        var managed = marked.ToLookup(item => item.Marker!, Names);
        var stale = marked.Where(item => !candidates.ContainsKey(item.Marker!)).Select(item => Segment(item.Id))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        var prune = pruneStale && stale.Length > 0 && candidates.Count > 0 && skipped == 0;
        if (prune)
        {
            if (!context.SupportsFormElicitation() && context.Params?.InputResponses is null && context.Params?.RequestState is null)
                return LocalToolSupport.Text("Pruning requires a client that supports MCP form elicitation. Run without pruning to upsert.", error: true);
            var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { path, stale, teams })))[..12];
            var expected = $"PRUNE {stale.Length} {fingerprint}";
            var answer = context.Elicit(new ConfirmPrune(), message: $"Remove {stale.Length} previously synced Outlook contacts not in the current Simplicate selection? Type {expected} to confirm.");
            if (!string.Equals(answer.Confirmation?.Trim(), expected, StringComparison.Ordinal))
                return LocalToolSupport.Text("Pruning was not confirmed. No contacts were changed.", error: true);
        }

        if (path is null && candidates.Count > 0)
        {
            var createdFolder = await outlook.SendAsync(HttpMethod.Post, Folders, new() { ["displayName"] = Folder }, ct);
            path = $"{Folders}/{Segment(Text(createdFolder, "id"))}/contacts";
        }

        var created = 0;
        var updated = 0;
        var deleted = 0;
        var errors = 0;
        var diagnostics = new List<object>();
        foreach (var contact in candidates.Values)
        {
            var match = managed[contact.Id].FirstOrDefault();
            try
            {
                var body = new JsonObject
                {
                    ["givenName"] = contact.GivenName, ["surname"] = contact.Surname, ["displayName"] = contact.DisplayName,
                    ["jobTitle"] = contact.Job, ["mobilePhone"] = contact.Mobile,
                    ["companyName"] = contact.Organization is { } organization ? organizations[organization] : null,
                    ["categories"] = new JsonArray([.. contact.Categories.Order(Names).Select(category => (JsonNode?)JsonValue.Create(category))]),
                    ["emailAddresses"] = contact.Email is null ? new JsonArray() : new JsonArray(new JsonObject { ["address"] = contact.Email, ["name"] = contact.DisplayName }),
                };
                if (match.Marker is not null)
                {
                    await outlook.SendAsync(HttpMethod.Patch, $"{path}/{Segment(match.Id)}", body, ct);
                    updated++;
                }
                else
                {
                    body["personalNotes"] = Marker + contact.Id;
                    await outlook.SendAsync(HttpMethod.Post, path!, body, ct);
                    created++;
                }
            }
            catch (McpException error) { errors++; diagnostics.Add(new { ContactpersonId = contact.Id, Error = error.Message }); }
        }

        var pruneApplied = prune && errors == 0;
        if (pruneApplied)
            foreach (var id in stale)
            {
                ct.ThrowIfCancellationRequested();
                try { await outlook.SendAsync(HttpMethod.Delete, $"{path}/{id}", null, ct); deleted++; }
                catch (McpException error) { errors++; diagnostics.Add(new { Error = error.Message }); break; }
            }

        return LocalToolSupport.Structured(new
        {
            Folder, ExecutedBy = email, RelationManager = Text(employee[0], "name"), OptionalTeamFilters = teams, TeamFilterFetch = teamFetch,
            Source = new { RelationManagerPersons = owned.Count, ContactLinksFlattened = flattened, ContactLinksWithoutId = skipped, UniqueContactpersons = candidates.Count },
            ExistingFolderContacts = existing.Count, StaleManagedContacts = stale.Length, PruneRequested = pruneStale, PruneApplied = pruneApplied,
            Summary = new { Created = created, Updated = updated, Deleted = deleted, Errors = errors }, Diagnostics = diagnostics,
        });
    }

    private static async Task<List<JsonObject>> ReadAllAsync(SimplicateApi api, string path, string filter, CancellationToken ct)
    {
        const int pageSize = 100;
        var rows = new List<JsonObject>();
        for (var offset = 0; offset < 10_000; offset += pageSize)
        {
            var page = await api.PageAsync<JsonObject>($"{path}?{filter}&limit={pageSize}&offset={offset}&metadata=count", ct);
            if (page?.Data is null || page.Errors?.Any() == true) throw new McpException("Simplicate did not return a complete contact source list.");
            var batch = page.Data.ToArray();
            if (batch.Length > pageSize || batch.Any(row => row is null)) throw new McpException("Simplicate returned an invalid contact source page.");
            rows.AddRange(batch);
            if (page.Metadata?.Count is int count && count == rows.Count) return rows;
            if (batch.Length == pageSize && (page.Metadata?.Count is not int total || rows.Count < total)) continue;
            if (batch.Length < pageSize && page.Metadata?.Count is null) return rows;
            throw new McpException("Simplicate returned inconsistent contact pagination. No contacts were changed.");
        }
        throw new McpException("The Simplicate contact source exceeded the sync pagination limit. No contacts were changed.");
    }

    private static bool IsFalse(JsonObject row, string field) => row[field] is JsonValue value && value.TryGetValue<bool>(out var flag) && !flag;

    private static string? MarkerId(JsonObject contact)
    {
        var lines = Text(contact, "personalNotes")?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        var markers = lines.Where(line => line.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)).ToArray();
        return markers.Length == 1 && markers[0][Marker.Length..].Trim() is { Length: > 0 } id ? id : null;
    }

    private sealed record Candidate(string Id, string? GivenName, string? Surname, string DisplayName, string? Email,
        string? Job, string? Mobile, string? Organization, HashSet<string> Categories);

    [Description("{0}")]
    private sealed class ConfirmPrune
    {
        [JsonPropertyName("confirmation")]
        [Description("Type the exact confirmation shown in the prompt to remove stale managed Outlook contacts.")]
        public string? Confirmation { get; set; }
    }
}

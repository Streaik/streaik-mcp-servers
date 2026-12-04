using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;

namespace Streaik.Mcp.Custom;

internal static class CustomSecurityTools
{
    [McpServerTool(Name = "list_owned_custom_mcps", ReadOnly = true, OpenWorld = false), Description("List all custom MCPs you own, including hidden servers. Optionally filter IDs by substring.")]
    public static Task<CallToolResult> List(RequestContext<CallToolRequestParams> request, CancellationToken ct, string? search = null) =>
        ListOwned(request, search, ct);

    [McpServerTool(Name = "get_custom_mcp_access", ReadOnly = true, OpenWorld = false), Description("Read the owners, allowed Entra groups, tenant access and discovery visibility for an MCP you own.")]
    public static Task<CallToolResult> GetAccess(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct) =>
        Run(request, async (editor, user) => Policy(id, (await editor.OwnedAsync(user, id, ct)).Manifest));

    [McpServerTool(Name = "add_custom_mcp_owner", Destructive = true, Idempotent = true, OpenWorld = false), Description("Grant management and connection access to one user by their Entra object ID in this tenant.")]
    public static Task<CallToolResult> AddOwner(RequestContext<CallToolRequestParams> request, string id, string ownerId, CancellationToken ct) =>
        ChangePolicy(request, id, "Confirm the Entra user to grant ownership to.", policy =>
            policy with { Owners = ChangeMembers(policy.Owners, ownerId, add: true) }, ct, new("ownerId", ownerId));

    [McpServerTool(Name = "remove_custom_mcp_owner", Destructive = true, Idempotent = true, OpenWorld = false), Description("Remove one owner by Entra user object ID. The last owner cannot be removed.")]
    public static Task<CallToolResult> RemoveOwner(RequestContext<CallToolRequestParams> request, string id, string ownerId, CancellationToken ct) =>
        ChangePolicy(request, id, "Confirm the Entra user whose ownership will be removed.", policy =>
        {
            var owners = ChangeMembers(policy.Owners, ownerId, add: false);
            if (owners.Length == 0) throw new ArgumentException("A custom MCP must have at least one owner.");
            return policy with { Owners = owners };
        }, ct, new("ownerId", ownerId));

    [McpServerTool(Name = "add_custom_mcp_group", Destructive = true, Idempotent = true, OpenWorld = false), Description("Allow one Entra group to connect by group object ID. Membership grants no edit rights.")]
    public static Task<CallToolResult> AddGroup(RequestContext<CallToolRequestParams> request, string id, string groupId, CancellationToken ct) =>
        ChangePolicy(request, id, "Confirm the Entra group to allow to connect.", policy =>
            policy with { Groups = ChangeMembers(policy.Groups, groupId, add: true) }, ct, new("groupId", groupId));

    [McpServerTool(Name = "remove_custom_mcp_group", Destructive = true, Idempotent = true, OpenWorld = false), Description("Remove one Entra group's connection grant by group object ID. Other grants remain in effect.")]
    public static Task<CallToolResult> RemoveGroup(RequestContext<CallToolRequestParams> request, string id, string groupId, CancellationToken ct) =>
        ChangePolicy(request, id, "Confirm the Entra group's connection grant to remove.", policy =>
            policy with { Groups = ChangeMembers(policy.Groups, groupId, add: false) }, ct, new("groupId", groupId));

    [McpServerTool(Name = "set_custom_mcp_tenant_access", Destructive = true, Idempotent = true, OpenWorld = false), Description("Allow or disallow all delegated Entra users in your tenant to connect. Owners and allowed groups retain access.")]
    public static Task<CallToolResult> SetTenantAccess(RequestContext<CallToolRequestParams> request, string id, bool tenantVisible, CancellationToken ct) =>
        ChangePolicy(request, id, "Confirm whether every delegated user in this tenant may connect.", policy =>
            policy with { TenantVisible = tenantVisible }, ct, new("tenantVisible", tenantVisible));

    [McpServerTool(Name = "set_custom_mcp_discovery", Destructive = true, Idempotent = true, OpenWorld = false), Description("Hide or show public catalog metadata. This does not change who can connect at the stable URL.")]
    public static Task<CallToolResult> SetDiscovery(RequestContext<CallToolRequestParams> request, string id, bool hidden, CancellationToken ct) =>
        ChangePolicy(request, id, "Confirm whether to hide server metadata from the public catalog.", policy =>
            policy with { Hidden = hidden }, ct, new("hidden", hidden));

    private static Task<CallToolResult> ChangePolicy(RequestContext<CallToolRequestParams> request, string id, string message,
        Func<CustomManifest, CustomManifest> change, CancellationToken ct, ReviewField field) => Run(request, async (editor, user) =>
    {
        var entry = await editor.OwnedAsync(user, id, ct);
        var updated = change(entry.Manifest);
        Review(request, user, entry.ETag, message, ct, new("id", id), field);
        await editor.SavePolicyAsync(entry, updated, ct);
        return Policy(id, updated);
    });

    private static object Policy(string id, CustomManifest policy) => new { id, policy.Owners, policy.Groups, policy.TenantVisible, policy.Hidden };

    private static Guid[] ChangeMembers(Guid[] members, string objectId, bool add)
    {
        if (!Guid.TryParseExact(objectId, "D", out var id) || id == Guid.Empty)
            throw new ArgumentException("Specify a valid Entra object ID (GUID).");
        if (!add) return members.Where(member => member != id).ToArray();
        if (members.Contains(id)) return members;
        if (members.Length >= 200) throw new ArgumentException("A custom MCP allows up to 200 owners and 200 groups.");
        return [.. members, id];
    }
}

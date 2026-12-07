using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;

namespace Streaik.Mcp.Custom;

// Legacy wire signatures. Keep the current store, identity checks and optimistic concurrency.
internal static class LegacySecurityTools
{
    [Description("Adds an owner to a MCP-server")]
    [McpServerTool(Title = "Add an owner to an MCP-server", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    public static Task<CallToolResult> ModelContextSecurityEditor_AddOwner(
        [Description("Name of the server")] string serverName,
        [Description("User id of new owner")] string ownerUserId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) =>
        ChangeMembership(requestContext, serverName, ownerUserId, owner: true, add: true, cancellationToken);

    [Description("Removes an owner from a MCP-server")]
    [McpServerTool(Title = "Remove an owner from an MCP-server", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    public static Task<CallToolResult> ModelContextSecurityEditor_RemoveOwner(
        [Description("Name of the server")] string serverName,
        [Description("User id of owner")] string ownerUserId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) =>
        ChangeMembership(requestContext, serverName, ownerUserId, owner: true, add: false, cancellationToken);

    [Description("Updates the security of a MCP-server")]
    [McpServerTool(Title = "Update the security of an MCP-server", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    public static Task<CallToolResult> ModelContextSecurityEditor_UpdateServerSecurity(
        [Description("Name of the server")] string serverName,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) =>
        Run(requestContext, async (editor, user) =>
        {
            var entry = await editor.OwnedAsync(user, Id(serverName), cancellationToken);
            // Legacy Secured=false could make an endpoint anonymous. Custom MCPs remain tenant-bound.
            Review(requestContext, user, entry.ETag, "Custom MCP servers must remain secured. Confirm the security setting.",
                cancellationToken, new ReviewField("secured", true));
            return new { name = entry.Id, entry.Manifest.Owners, secured = true, securityGroups = entry.Manifest.Groups };
        });

    [Description("Adds a security group to a MCP-server")]
    [McpServerTool(Title = "Add a security group to an MCP-server", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    public static Task<CallToolResult> ModelContextSecurityEditor_AddSecurityGroup(
        [Description("Name of the server")] string serverName,
        [Description("Entra id of security group to add")] string securityGroupId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) =>
        ChangeMembership(requestContext, serverName, securityGroupId, owner: false, add: true, cancellationToken);

    [Description("Removes a security group from a MCP-server")]
    [McpServerTool(Title = "Remove a security group from an MCP-server", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    public static Task<CallToolResult> ModelContextSecurityEditor_RemoveSecurityGroup(
        [Description("Name of the server")] string serverName,
        [Description("Entra id of security group to remove")] string securityGroupId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) =>
        ChangeMembership(requestContext, serverName, securityGroupId, owner: false, add: false, cancellationToken);

    private static async Task<CallToolResult> ChangeMembership(RequestContext<CallToolRequestParams> request,
        string serverName, string objectId, bool owner, bool add, CancellationToken ct)
    {
        var result = await Run(request, async (editor, user) =>
        {
            var entry = await editor.OwnedAsync(user, Id(serverName), ct);
            if (!Guid.TryParseExact(objectId, "D", out var id) || id == Guid.Empty)
                throw new McpException("Specify a valid Entra object ID (GUID).");

            var members = owner ? entry.Manifest.Owners : entry.Manifest.Groups;
            if (!add && owner && members.Length <= 1) throw new McpException("MCP servers need at least 1 owner.");
            if (members.Contains(id) == add) throw new McpException((owner, add) switch
            {
                (true, true) => $"Owner {objectId} already exists on server {serverName}.",
                (true, false) => $"User {objectId} is not an owner on server {serverName}.",
                (false, true) => $"Group {objectId} already assigned.",
                _ => $"Group {objectId} not assigned.",
            });
            if (add && members.Length >= 200) throw new McpException("A custom MCP allows up to 200 owners and 200 groups.");
            Review(request, user, entry.ETag, $"Confirm the change to the {(owner ? "owner" : "security group")}.", ct,
                new("serverName", serverName), new(owner ? "userId" : "groupId", objectId));
            Guid[] changed = add ? [.. members, id] : members.Where(member => member != id).ToArray();
            await editor.SavePolicyAsync(entry, owner ? entry.Manifest with { Owners = changed } : entry.Manifest with { Groups = changed }, ct);
            return $"{(owner ? "Owner" : "Security group")} {objectId} {(add ? "added to" : "deleted from")} MCP server {serverName}";
        });
        return new() { Content = [new TextContentBlock { Text = result.StructuredContent!.Value.GetString()! }] };
    }

    internal static string Id(string serverName) => serverName.ToLowerInvariant();
}

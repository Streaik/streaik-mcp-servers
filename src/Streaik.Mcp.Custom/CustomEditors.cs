using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Custom;

internal sealed class CustomEditors(ICustomMcpStore store, CustomMcpRoutes routes)
{
    internal async Task<CustomDefinition?> ReadCurrentAsync(CustomUser user, string id, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } entry || !entry.Manifest.CanRead(user.Tenant, user.Id, user.Groups) ||
            entry.Manifest.GetActive() is not { } active) return null;
        return await ReadAsync(id, active, ct);
    }

    internal async IAsyncEnumerable<OwnedMcp> ListOwnedEntriesAsync(CustomUser user,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var id in store.ListAsync(ct))
            if (routes.IsServerId(id) && await store.GetAsync(id, ct) is { } entry &&
                entry.Manifest.IsOwner(user.Tenant, user.Id) && entry.Manifest.GetActive() is { } active)
                yield return new(id, entry.Manifest, active, entry.ETag);
    }

    internal async Task<object> ListOwnedAsync(CustomUser user, string origin, string? search, CancellationToken ct)
    {
        var results = new List<(string Id, bool Hidden)>();
        await foreach (var id in store.ListAsync(ct))
        {
            if (!routes.IsServerId(id) || (search is not null && !id.Contains(search, StringComparison.OrdinalIgnoreCase))) continue;
            if (await store.GetAsync(id, ct) is { } entry && entry.Manifest.IsOwner(user.Tenant, user.Id) && entry.Manifest.GetActive() is not null)
                results.Add((id, entry.Manifest.Hidden));
        }
        return results.OrderBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => new { id = item.Id, url = origin + CustomMcpRoutes.ServerPath(item.Id), hidden = item.Hidden }).ToArray();
    }

    internal async Task<OwnedMcp> OwnedAsync(CustomUser user, string id, CancellationToken ct)
    {
        if (!routes.IsServerId(id) || await store.GetAsync(id, ct) is not { } entry ||
            !entry.Manifest.IsOwner(user.Tenant, user.Id) || entry.Manifest.GetActive() is not { } active)
            throw new ArgumentException("MCP not found or you are not an owner.");
        return new(id, entry.Manifest, active, entry.ETag);
    }

    internal async Task RequireAvailableAsync(string id, CancellationToken ct)
    {
        if (!CustomDefinition.IsId(id)) throw new ArgumentException("Use a lowercase URL-safe name up to 80 characters.");
        if (!routes.IsServerId(id)) throw new ArgumentException("This MCP name is reserved by the host. Choose another name.");
        if (await store.GetAsync(id, ct) is not null) throw new CustomMcpConflict();
    }

    internal async Task CreateAsync(CustomUser user, string id, CustomDefinition definition, CancellationToken ct, bool hidden = true)
    {
        var active = await PutAsync(id, definition, ct);
        await store.SaveAsync(id, new(user.Tenant, [user.Id], [], TenantVisible: false, Hidden: hidden, active), null, ct);
    }

    internal Task<CustomDefinition> ReadAsync(OwnedMcp entry, CancellationToken ct) => ReadAsync(entry.Id, entry.Active, ct);

    internal async Task SaveAsync(OwnedMcp entry, CustomDefinition definition, CancellationToken ct) =>
        await store.SaveAsync(entry.Id, entry.Manifest.WithActive(await PutAsync(entry.Id, definition, ct)), entry.ETag, ct);

    internal async Task SaveAsync(OwnedMcp entry, CustomDefinition definition, bool hidden, CancellationToken ct) =>
        await store.SaveAsync(entry.Id, (entry.Manifest with { Hidden = hidden }).WithActive(await PutAsync(entry.Id, definition, ct)), entry.ETag, ct);

    internal Task SavePolicyAsync(OwnedMcp entry, CustomManifest policy, CancellationToken ct) =>
        store.SaveAsync(entry.Id, policy.WithActive(entry.Active), entry.ETag, ct);

    internal Task DeleteAsync(OwnedMcp entry, CancellationToken ct) => store.DeleteAsync(entry.Id, entry.ETag, ct);

    private async Task<CustomDefinition> ReadAsync(string id, CustomRevision active, CancellationToken ct)
    {
        var definition = await store.ReadAsync(id, active.Hash, ct) ?? throw new InvalidDataException("Referenced custom MCP definition is missing.");
        definition.Validate(id, active.Version);
        return definition;
    }

    private async Task<CustomRevision> PutAsync(string id, CustomDefinition definition, CancellationToken ct)
    {
        var version = definition.ServerInfo.Version;
        return new(version, await store.PutDefinitionAsync(id, version, definition, ct));
    }

    internal sealed record OwnedMcp(string Id, CustomManifest Manifest, CustomRevision Active, string ETag);
}

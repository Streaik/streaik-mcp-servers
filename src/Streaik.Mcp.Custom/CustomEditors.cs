using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Custom;

internal sealed class CustomEditors(ICustomMcpStore store, CustomMcpRoutes routes)
{
    internal async Task<CustomDefinition?> ReadCurrentAsync(CustomUser user, string id, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } entry || !entry.Manifest.CanRead(user.Tenant, user.Id, user.Groups) ||
            entry.Manifest.GetCurrentRelease() is not { } release) return null;
        var definition = await store.ReadAsync(id, release.Hash, ct);
        definition?.Validate(id, release.Version);
        return definition;
    }

    internal async Task<object> ListAsync(CustomUser user, string origin, bool ownedOnly, CancellationToken ct)
    {
        var results = new List<object>();
        await foreach (var id in store.ListAsync(ct))
        {
            if (await store.GetAsync(id, ct) is not { } entry) continue;
            var url = routes.IsServerId(id) && entry.Manifest.GetCurrentRelease() is not null ? origin + CustomMcpRoutes.ServerPath(id) : null;
            if (ownedOnly ? !entry.Manifest.IsOwner(user.Tenant, user.Id) :
                entry.Manifest.Hidden || !entry.Manifest.CanRead(user.Tenant, user.Id, user.Groups) || url is null) continue;
            results.Add(new { id, url, current = entry.Manifest.Current, draft = ownedOnly ? entry.Manifest.Draft?.Version : null,
                releases = entry.Manifest.Releases.Keys.Order(StringComparer.Ordinal).Select(version => new { version }).ToArray() });
        }
        return results;
    }

    internal async Task<object> CreateAsync(CustomUser user, string id, string? title, CancellationToken ct)
    {
        if (!CustomDefinition.IsId(id)) throw new ArgumentException("Use a lowercase URL-safe name up to 80 characters.");
        RequireAvailableId(id);
        if (await store.GetAsync(id, ct) is not null) throw new CustomMcpConflict();
        var version = CustomDefinition.InitialVersion;
        var hash = await store.PutDefinitionAsync(id, version, new(new() { Name = id, Title = title, Version = version }, null, [], [], []), ct);
        await store.SaveAsync(id, new(user.Tenant, [user.Id], [], false, false, new(version, hash), null, []), null, ct);
        return await GetDraftAsync(user, id, ct);
    }

    internal async Task<object> GetDraftAsync(CustomUser user, string id, CancellationToken ct)
    {
        var (manifest, etag) = await OwnedAsync(user, id, ct);
        var draft = manifest.Draft;
        return new { id, version = draft?.Version, etag, definition = draft is null ? null : await DefinitionAsync(id, draft.Hash, ct) };
    }

    internal async Task<object> SaveDraftAsync(CustomUser user, string id, string etag, CustomDefinition definition, CancellationToken ct)
    {
        var (manifest, current) = await OwnedAsync(user, id, ct, etag);
        var draft = manifest.Draft ?? throw new ArgumentException("Fork a published version to create a draft first.");
        var hash = await store.PutDefinitionAsync(id, draft.Version, definition, ct);
        await store.SaveAsync(id, manifest with { Draft = draft with { Hash = hash } }, current, ct);
        return await GetDraftAsync(user, id, ct);
    }

    internal async Task<object> ForkAsync(CustomUser user, string id, string from, string version, string etag, CancellationToken ct)
    {
        var (manifest, current) = await OwnedAsync(user, id, ct, etag);
        if (manifest.Draft is not null) throw new ArgumentException("Publish the current draft before starting another one.");
        if (!manifest.Releases.TryGetValue(from, out var source)) throw new ArgumentException("The source version is not published.");
        if (!CustomDefinition.IsVersion(version) || manifest.Releases.ContainsKey(version)) throw new ArgumentException("Use an unpublished numeric version.");
        var definition = await DefinitionAsync(id, source, ct);
        var info = definition.ServerInfo;
        var hash = await store.PutDefinitionAsync(id, version, definition with { ServerInfo = new()
        { Name = info.Name, Title = info.Title, Version = version, Description = info.Description, WebsiteUrl = info.WebsiteUrl, Icons = info.Icons } }, ct);
        await store.SaveAsync(id, manifest with { Draft = new(version, hash) }, current, ct);
        return await GetDraftAsync(user, id, ct);
    }

    internal async Task<object> PublishAsync(CustomUser user, string id, string etag, string origin, CancellationToken ct)
    {
        var (manifest, current) = await OwnedAsync(user, id, ct, etag);
        RequireAvailableId(id);
        var draft = manifest.Draft ?? throw new ArgumentException("There is no draft to publish.");
        var releases = new Dictionary<string, string>(manifest.Releases, StringComparer.Ordinal);
        if (!releases.TryAdd(draft.Version, draft.Hash)) throw new ArgumentException("That version is already published.");
        await store.SaveAsync(id, manifest with { Current = draft.Version, Draft = null, Releases = releases }, current, ct);
        return new { id, version = draft.Version, url = origin + CustomMcpRoutes.ServerPath(id) };
    }

    internal async Task<object> GetAccessAsync(CustomUser user, string id, CancellationToken ct)
    {
        var (manifest, etag) = await OwnedAsync(user, id, ct);
        return new { id, etag, manifest.Owners, manifest.Groups, manifest.TenantVisible, manifest.Hidden };
    }

    internal async Task<object> SetAccessAsync(CustomUser user, string id, string etag, Guid[] owners, Guid[] groups, bool tenantVisible, bool hidden, CancellationToken ct)
    {
        var (manifest, current) = await OwnedAsync(user, id, ct, etag);
        if (owners is not { Length: > 0 and <= 200 } || groups is not { Length: <= 200 } || owners.Contains(Guid.Empty) || groups.Contains(Guid.Empty))
            throw new ArgumentException("Specify 1–200 owners and up to 200 groups by Entra object ID.");
        owners = owners.Distinct().ToArray();
        groups = groups.Distinct().ToArray();
        await store.SaveAsync(id, manifest with { Owners = owners, Groups = groups, TenantVisible = tenantVisible, Hidden = hidden }, current, ct);
        return new { id, owners, groups, tenantVisible, hidden };
    }

    private async Task<(CustomManifest Manifest, string ETag)> OwnedAsync(CustomUser user, string id, CancellationToken ct, string? etag = null)
    {
        if (!CustomDefinition.IsId(id) || await store.GetAsync(id, ct) is not { } entry || !entry.Manifest.IsOwner(user.Tenant, user.Id))
            throw new ArgumentException("MCP not found or you are not an owner.");
        if (etag is not null && etag != entry.ETag) throw new CustomMcpConflict();
        return entry;
    }

    private async Task<CustomDefinition> DefinitionAsync(string id, string hash, CancellationToken ct) =>
        await store.ReadAsync(id, hash, ct) ?? throw new InvalidDataException("Referenced custom MCP definition is missing.");

    private void RequireAvailableId(string id)
    {
        if (!routes.IsServerId(id)) throw new ArgumentException("This MCP name is reserved by the host. Choose another name.");
    }
}

internal static class CustomEditorTools
{
    internal sealed record EditorOrigin(string Url);

    internal static McpServerPrimitiveCollection<McpServerTool> Create(bool security)
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in (security ? typeof(Security) : typeof(Content)).GetMethods(BindingFlags.Static | BindingFlags.Public))
            tools.Add(McpServerTool.Create(method));
        return tools;
    }

    private static HttpContext Context(IServiceProvider services) => services.GetRequiredService<IHttpContextAccessor>().HttpContext!;
    private static string Origin(IServiceProvider services) => Context(services).GetEndpoint()!.Metadata.GetMetadata<EditorOrigin>()!.Url;

    private static async Task<CallToolResult> Run(IServiceProvider services, Func<CustomEditors, CustomUser, Task<object>> action)
    {
        if (CustomUser.From(Context(services).User) is not { } user) throw new McpException("A delegated user identity is required.");
        try
        {
            var value = JsonSerializer.SerializeToElement(await action(services.GetRequiredService<CustomEditors>(), user), CustomDefinition.Json);
            return new() { StructuredContent = value, Content = [new TextContentBlock { Text = value.GetRawText() }] };
        }
        catch (Exception error) when (error is ArgumentException or CustomMcpConflict or JsonException)
        { throw new McpException(error is JsonException ? "Invalid MCP definition JSON." : error.Message); }
    }

    private static class Content
    {
        [McpServerTool(Name = "list_custom_mcps", ReadOnly = true, OpenWorld = false), Description("Discover custom MCPs you can use, with stable URLs and release history. Use ownedOnly to list your drafts and hidden servers.")]
        public static Task<CallToolResult> List(IServiceProvider services, CancellationToken ct, bool ownedOnly = false) =>
            Run(services, (editor, user) => editor.ListAsync(user, Origin(services), ownedOnly, ct));

        [McpServerTool(Name = "create_custom_mcp", Destructive = false, OpenWorld = false), Description("Create a private 1.0.0 draft.")]
        public static Task<CallToolResult> Create(IServiceProvider services, string id, CancellationToken ct, string? title = null) =>
            Run(services, (editor, user) => editor.CreateAsync(user, id, title, ct));

        [McpServerTool(Name = "get_custom_mcp_draft", ReadOnly = true, OpenWorld = false), Description("Read the draft definition and its edit ETag.")]
        public static Task<CallToolResult> Get(IServiceProvider services, string id, CancellationToken ct) =>
            Run(services, (editor, user) => editor.GetDraftAsync(user, id, ct));

        [McpServerTool(Name = "save_custom_mcp_draft", Destructive = true, OpenWorld = false), Description("Replace a draft using its ETag and plain MCP definition JSON.")]
        public static Task<CallToolResult> Save(IServiceProvider services, string id, string etag, JsonElement definition, CancellationToken ct) =>
            Run(services, (editor, user) => editor.SaveDraftAsync(user, id, etag, definition.Deserialize<CustomDefinition>(CustomDefinition.Json) ?? throw new JsonException(), ct));

        [McpServerTool(Name = "fork_custom_mcp_version", Destructive = false, OpenWorld = false), Description("Start a new draft from an existing fixed version.")]
        public static Task<CallToolResult> Fork(IServiceProvider services, string id, string fromVersion, string version, string etag, CancellationToken ct) =>
            Run(services, (editor, user) => editor.ForkAsync(user, id, fromVersion, version, etag, ct));

        [McpServerTool(Name = "publish_custom_mcp_version", Destructive = true, OpenWorld = false), Description("Freeze the current draft as a release and serve it at the server's stable URL.")]
        public static Task<CallToolResult> Publish(IServiceProvider services, string id, string etag, CancellationToken ct) =>
            Run(services, (editor, user) => editor.PublishAsync(user, id, etag, Origin(services), ct));
    }

    private static class Security
    {
        [McpServerTool(Name = "get_custom_mcp_access", ReadOnly = true, OpenWorld = false), Description("Read the private owners and visibility settings for a server you own.")]
        public static Task<CallToolResult> Get(IServiceProvider services, string id, CancellationToken ct) =>
            Run(services, (editor, user) => editor.GetAccessAsync(user, id, ct));

        [McpServerTool(Name = "set_custom_mcp_access", Destructive = true, OpenWorld = false), Description("Replace owners and groups by Entra object ID. Access applies to all released versions; hidden only removes the server from discovery.")]
        public static Task<CallToolResult> Set(IServiceProvider services, string id, string etag, Guid[] owners, Guid[] groups, bool tenantVisible, bool hidden, CancellationToken ct) =>
            Run(services, (editor, user) => editor.SetAccessAsync(user, id, etag, owners, groups, tenantVisible, hidden, ct));
    }
}

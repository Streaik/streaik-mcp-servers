using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;

namespace Streaik.Mcp.Custom;

internal static class CustomContentTools
{
    [McpServerTool(Name = "list_owned_custom_mcps", ReadOnly = true, OpenWorld = false), Description("List all custom MCPs you own, including hidden servers. Optionally filter IDs by substring.")]
    public static Task<CallToolResult> List(RequestContext<CallToolRequestParams> request, CancellationToken ct, string? search = null) =>
        ListOwned(request, search, ct);

    [McpServerTool(Name = "get_custom_mcp", ReadOnly = true, OpenWorld = false), Description("Get metadata and content counts for an MCP you own. Use the individual list and get tools for its content.")]
    public static Task<CallToolResult> GetServer(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct) =>
        Read(request, id, definition => new
        {
            id, url = Url(request, id), definition.ServerInfo, definition.Instructions,
            promptCount = definition.Prompts.Length, resourceCount = definition.Resources.Length,
            resourceTemplateCount = definition.ResourceTemplates.Length,
        }, ct);

    [McpServerTool(Name = "create_custom_mcp", Destructive = false, OpenWorld = false), Description("Create a live, owner-only MCP hidden from discovery. The ID is a lowercase URL-safe name and does not change.")]
    public static Task<CallToolResult> CreateServer(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct,
        string? title = null, string? description = null, string? instructions = null, string? websiteUrl = null) => Run(request, async (editor, user) =>
    {
        await editor.RequireAvailableAsync(id, ct);
        var definition = new CustomDefinition(new()
        {
            Name = id, Version = CustomDefinition.InitialVersion,
            Title = Text(title), Description = Text(description), WebsiteUrl = Website(websiteUrl),
        }, Text(instructions), [], [], []);
        Review(request, user, null, "Review the new owner-only custom MCP.", ct,
            new("id", id), new("title", title), new("description", description),
            new("instructions", instructions, MaxLength: CustomDefinition.MaxBytes), new("websiteUrl", websiteUrl));
        await editor.CreateAsync(user, id, definition, ct);
        return new { id, url = Url(request, id) };
    });

    [McpServerTool(Name = "clone_custom_mcp", Destructive = false, OpenWorld = false), Description("Copy a custom MCP you own to a new live ID. The copy is hidden and owner-only; no access grants are copied.")]
    public static Task<CallToolResult> CloneServer(RequestContext<CallToolRequestParams> request, string id, string newId,
        CancellationToken ct, string? title = null) => Run(request, async (editor, user) =>
    {
        var source = await editor.OwnedAsync(user, id, ct);
        await editor.RequireAvailableAsync(newId, ct);
        var definition = await editor.ReadAsync(source, ct);
        var info = definition.ServerInfo;
        Review(request, user, source.ETag, "Confirm the source and new ID for the owner-only copy.", ct,
            new("id", id), new("newId", newId), new("title", title));
        var copy = definition with { ServerInfo = new()
        {
            Name = newId, Version = CustomDefinition.InitialVersion, Title = Text(title, info.Title),
            Description = info.Description, WebsiteUrl = info.WebsiteUrl, Icons = info.Icons,
        } };
        await editor.CreateAsync(user, newId, copy, ct);
        return new { id = newId, url = Url(request, newId) };
    });

    [McpServerTool(Name = "update_custom_mcp", Destructive = true, OpenWorld = false), Description("Update live server metadata or instructions. Omit properties to leave them alone; pass an empty string to clear one.")]
    public static Task<CallToolResult> UpdateServer(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct,
        string? title = null, string? description = null, string? instructions = null, string? websiteUrl = null) =>
        Change(request, id, "Review the live server metadata changes.", definition =>
        {
            RequireChanges(title, description, instructions, websiteUrl);
            var info = definition.ServerInfo;
            return definition with
            {
                Instructions = Text(instructions, definition.Instructions),
                ServerInfo = new()
                {
                    Name = info.Name, Version = info.Version, Title = Text(title, info.Title), Icons = info.Icons,
                    Description = Text(description, info.Description), WebsiteUrl = websiteUrl is null ? info.WebsiteUrl : Website(websiteUrl),
                },
            };
        }, ct, new("title", title), new("description", description),
            new("instructions", instructions, MaxLength: CustomDefinition.MaxBytes), new("websiteUrl", websiteUrl));

    [McpServerTool(Name = "delete_custom_mcp", Destructive = true, OpenWorld = false), Description("Delete an MCP you own and stop serving it at its stable URL.")]
    public static Task<CallToolResult> DeleteServer(RequestContext<CallToolRequestParams> request, string id, CancellationToken ct) =>
        Run(request, async (editor, user) =>
        {
            var entry = await editor.OwnedAsync(user, id, ct);
            Review(request, user, entry.ETag, $"Type the exact server ID to confirm deletion: {id}", ct, new ReviewField("id", id, TypeToConfirm: true));
            await editor.DeleteAsync(entry, ct);
            return new { id, deleted = true };
        });

    private static string? Website(string? value) => Text(value) switch
    {
        null => null,
        var url when CustomResourceUris.TryHttps(url, out _) => url,
        _ => throw new ArgumentException("Website URL must use HTTPS."),
    };
}

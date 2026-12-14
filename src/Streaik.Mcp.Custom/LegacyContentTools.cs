using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Custom.CustomEditorTools;
using static Streaik.Mcp.Custom.LegacySecurityTools;

namespace Streaik.Mcp.Custom;

/// <summary>Optional host inventory used to count the fixed catalog for the legacy statistics tool.</summary>
public sealed record LegacyStaticMcpCounts(int TotalServers, int TotalPrompts, int TotalResources, int TotalResourceTemplates);

internal static partial class LegacyContentTools
{
    private static Task<CallToolResult> CreateServer(RequestContext<CallToolRequestParams> request, string name,
        string description, string title, string? instructions, string? website, bool? hidden, CancellationToken ct) => Run(request, async (editor, user) =>
    {
        var id = Id(name);
        await editor.RequireAvailableAsync(id, ct);
        var definition = new CustomDefinition(new()
        {
            Name = id, Version = CustomDefinition.InitialVersion,
            Title = RequiredText(title), Description = RequiredText(description), WebsiteUrl = Website(website),
        }, instructions, [], [], []);
        definition.Validate(id, CustomDefinition.InitialVersion);
        Review(request, user, null, "Review the new MCP server.", ct, new("serverName", name),
            new("title", title), new("description", description), new("instructions", instructions, MaxLength: CustomDefinition.MaxBytes),
            new("websiteUrl", website), new("hidden", hidden));
        await editor.CreateAsync(user, id, definition, ct, hidden ?? false);
        return new { name = id, owners = new[] { user.Id }, secured = true, websiteUrl = definition.ServerInfo.WebsiteUrl,
            hidden = hidden ?? false, securityGroups = Array.Empty<Guid>() };
    });

    private static Task<CallToolResult> CloneServer(RequestContext<CallToolRequestParams> request, string source, string? target,
        CancellationToken ct) => Run(request, async (editor, user) =>
    {
        var entry = await editor.OwnedAsync(user, Id(source), ct);
        var id = Id(target ?? source + "-copy");
        await editor.RequireAvailableAsync(id, ct);
        var definition = await editor.ReadAsync(entry, ct);
        var copy = definition with { ServerInfo = CopyInfo(definition.ServerInfo, id, CustomDefinition.InitialVersion) };
        copy.Validate(id, CustomDefinition.InitialVersion);
        Review(request, user, entry.ETag, "Confirm the source and new server name.", ct, new("cloneServerName", source), new("newServerName", id));
        await editor.CreateAsync(user, id, copy, ct);
        return new { name = id, owners = new[] { user.Id }, secured = true, securityGroups = Array.Empty<Guid>() };
    });

    private static Task<CallToolResult> UpdateServer(RequestContext<CallToolRequestParams> request, string name,
        string? title, string? description, string? website, string? instructions, bool? hidden, CancellationToken ct) => Run(request, async (editor, user) =>
    {
        var entry = await editor.OwnedAsync(user, Id(name), ct);
        var definition = await editor.ReadAsync(entry, ct);
        var info = CopyInfo(definition.ServerInfo, entry.Id, entry.Active.Version, title, description, website);
        var updated = definition with { ServerInfo = info, Instructions = Text(instructions, definition.Instructions) };
        var hide = hidden ?? entry.Manifest.Hidden;
        Review(request, user, entry.ETag, "Confirm changes to the MCP server.", ct, new("serverName", name),
            new("title", title), new("description", description), new("websiteUrl", website),
            new("instructions", instructions, MaxLength: CustomDefinition.MaxBytes), new("hidden", hidden));
        await editor.SaveAsync(entry, updated, hide, ct);
        return new { name = entry.Id, entry.Manifest.Owners, secured = true, info.Description, info.WebsiteUrl, securityGroups = entry.Manifest.Groups, hidden = hide };
    });

    private static Task<CallToolResult> DeleteServer(RequestContext<CallToolRequestParams> request, string name, CancellationToken ct) =>
        TextResult(Run(request, async (editor, user) =>
        {
            var entry = await editor.OwnedAsync(user, Id(name), ct);
            Review(request, user, entry.ETag, "Type the server name to delete it.", ct, new ReviewField("name", name, TypeToConfirm: true));
            await editor.DeleteAsync(entry, ct);
            return "Server deleted.";
        }));

    private static Task<CallToolResult> ListServers(RequestContext<CallToolRequestParams> request, string? query, bool details, CancellationToken ct) =>
        Run(request, async (editor, user) =>
        {
            var servers = new List<(string Name, object Result)>();
            await foreach (var entry in editor.ListOwnedEntriesAsync(user, ct))
            {
                var definition = await editor.ReadAsync(entry, ct);
                var info = definition.ServerInfo;
                if (query is not null && !new[] { info.Name, info.Title, info.Description }.Any(value => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)) continue;
                servers.Add((entry.Id, new
                {
                    info.Name, info.Title, info.Description, info.WebsiteUrl, secured = true, entry.Manifest.Hidden,
                    owners = entry.Manifest.Owners.Order(), securityGroups = entry.Manifest.Groups.Order(),
                    details = details ? new
                    {
                        prompts = definition.Prompts.OrderBy(p => p.Template.Name), resources = definition.Resources.OrderBy(r => r.Name),
                        resourceTemplates = definition.ResourceTemplates.OrderBy(t => t.Name), tools = Array.Empty<string>(),
                    } : null,
                }));
            }
            var listed = servers.OrderBy(item => item.Name).Select(item => item.Result).ToArray();
            return query is null ? (object)new { includeDetails = details, servers = listed } : new { query, includeDetails = details, servers = listed };
        });

    private static Task<CallToolResult> StaticStats(RequestContext<CallToolRequestParams> request) => Run(request, (_, _) =>
    {
        var counts = request.Services!.GetService<LegacyStaticMcpCounts>()
            ?? throw new ArgumentException("This host does not expose its fixed catalog statistics to the editor.");
        return Task.FromResult<object>(new
        {
            counts.TotalServers, counts.TotalPrompts, counts.TotalResources, counts.TotalResourceTemplates,
            averagePromptsPerServer = Average(counts.TotalPrompts, counts.TotalServers),
            averageResourcesPerServer = Average(counts.TotalResources, counts.TotalServers),
            averageResourceTemplatesPerServer = Average(counts.TotalResourceTemplates, counts.TotalServers),
        });
    });

    private static Task<CallToolResult> DynamicStats(RequestContext<CallToolRequestParams> request, CancellationToken ct) => Run(request, async (editor, user) =>
    {
        int totalServers = 0, totalPrompts = 0, totalResources = 0, totalResourceTemplates = 0;
        var perOwner = new Dictionary<Guid, int>();
        await foreach (var entry in editor.ListOwnedEntriesAsync(user, ct))
        {
            var d = await editor.ReadAsync(entry, ct);
            totalServers++;
            totalPrompts += d.Prompts.Length;
            totalResources += d.Resources.Length;
            totalResourceTemplates += d.ResourceTemplates.Length;
            foreach (var owner in entry.Manifest.Owners) perOwner[owner] = perOwner.GetValueOrDefault(owner) + 1;
        }
        return new
        {
            totalServers, totalPrompts, totalResources, totalResourceTemplates,
            averagePromptsPerServer = Average(totalPrompts, totalServers), averageResourcesPerServer = Average(totalResources, totalServers),
            averageResourceTemplatesPerServer = Average(totalResourceTemplates, totalServers), totalUniqueOwners = perOwner.Count,
            averageServersPerOwner = Average(totalServers, perOwner.Count),
            minServersPerOwner = perOwner.Values.DefaultIfEmpty().Min(), maxServersPerOwner = perOwner.Values.DefaultIfEmpty().Max(),
        };
    });

    private static double Average(int count, int total) => total == 0 ? 0 : (double)count / total;

    private static Task<CallToolResult> ChangePrompt(RequestContext<CallToolRequestParams> request, string server, string name,
        string? body, string? title, string? description, bool add, CancellationToken ct) => ChangeItem(request, server, "Review the prompt.", d =>
    {
        var previous = add ? null : FindPrompt(d, name);
        var text = string.IsNullOrEmpty(body) && !add ? previous!.Prompt : body ?? "";
        var prompt = new CustomPrompt(text, new Prompt
        {
            Name = previous?.Template.Name ?? Slug(name), Title = title ?? previous?.Template.Title,
            Description = description ?? previous?.Template.Description, Icons = previous?.Template.Icons, Meta = previous?.Template.Meta,
            Arguments = Regex.Matches(text, @"\{([A-Za-z0-9_-]+)\}").Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal)
                .Select(key => previous?.Template.Arguments?.FirstOrDefault(a => a.Name == key) ?? new PromptArgument { Name = key, Required = true }).ToArray(),
        });
        var items = add ? Add(d.Prompts, prompt, p => p.Template.Name, "Prompt") : Update(d.Prompts, previous!.Template.Name, p => p.Template.Name, "Prompt", _ => prompt);
        return (d with { Prompts = items }, prompt);
    }, ct, new("name", name), new("prompt", body, MaxLength: CustomDefinition.MaxBytes), new("title", title), new("description", description));

    private static Task<CallToolResult> ChangePromptArgument(RequestContext<CallToolRequestParams> request, string server,
        string name, string argumentName, bool? required, string? description, CancellationToken ct) => ChangeItem(request, server, "Review the prompt argument.", d =>
    {
        var prompt = FindPrompt(d, name);
        var old = Find(prompt.Template.Arguments ?? [], argumentName, a => a.Name, "Prompt argument");
        var arg = new PromptArgument { Name = old.Name, Title = old.Title, Description = description ?? old.Description, Required = required ?? old.Required };
        var args = Update(prompt.Template.Arguments!.ToArray(), old.Name, a => a.Name, "Prompt argument", _ => arg);
        var p = prompt.Template;
        var updated = prompt with { Template = new Prompt { Name = p.Name, Title = p.Title, Description = p.Description, Arguments = args, Icons = p.Icons, Meta = p.Meta } };
        return (d with { Prompts = Update(d.Prompts, p.Name, item => item.Template.Name, "Prompt", _ => updated) }, arg);
    }, ct, new("promptName", name), new("argumentName", argumentName), new("required", required), new("description", description));

    private static Task<CallToolResult> DeletePrompt(RequestContext<CallToolRequestParams> request, string server, string name, CancellationToken ct) =>
        TextResult(ChangeItem(request, server, "Type the prompt name to delete it.", d =>
            (d with { Prompts = Remove(d.Prompts, FindPrompt(d, name).Template.Name, p => p.Template.Name, "Prompt") }, $"Prompt {name} deleted."),
            ct, new ReviewField("name", name, TypeToConfirm: true)));

    private static Task<CallToolResult> ListPrompts(RequestContext<CallToolRequestParams> request, string server, bool details, CancellationToken ct) =>
        Read(request, Id(server), d => new
        {
            server = Id(server), includeDetails = details,
            prompts = d.Prompts.OrderBy(p => p.Template.Name).Select(p => new
            {
                p.Template.Name, p.Template.Title, p.Template.Description,
                details = details ? new { p.Prompt, arguments = p.Template.Arguments } : null,
            }),
        }, ct);

    private static Task<CallToolResult> ChangeResource(RequestContext<CallToolRequestParams> request, string server,
        string name, string? uri, string? title, string? description, string? mime, float? priority, bool? assistant, bool? user,
        bool add, CancellationToken ct) => ChangeItem(request, server, "Review the resource.", d =>
    {
        var old = add ? null : Find(d.Resources, name, r => r.Name, "Resource");
        var item = new Resource
        {
            Name = old?.Name ?? Slug(name), Uri = uri ?? old?.Uri ?? "", Title = title ?? old?.Title,
            Description = description ?? old?.Description, MimeType = mime ?? old?.MimeType,
            Annotations = Annotate(old?.Annotations, priority, assistant, user), Size = old?.Size, Icons = old?.Icons, Meta = old?.Meta,
        };
        var items = add ? Add(d.Resources, item, r => r.Uri, "Resource") : Update(d.Resources, old!.Uri, r => r.Uri, "Resource", _ => item);
        return (d with { Resources = items }, item);
    }, ct, new("name", name), new("uri", uri), new("title", title), new("description", description), new("mimeType", mime),
        new("priority", priority?.ToString(CultureInfo.InvariantCulture)), new("assistantAudience", assistant), new("userAudience", user));

    private static Task<CallToolResult> ChangeTemplate(RequestContext<CallToolRequestParams> request, string server,
        string name, string? uri, string? title, string? description, float? priority, bool? assistant, bool? user,
        bool add, CancellationToken ct) => ChangeItem(request, server, "Review the resource template.", d =>
    {
        var old = add ? null : Find(d.ResourceTemplates, name, r => r.Name, "Resource template");
        var item = new ResourceTemplate
        {
            Name = old?.Name ?? Slug(name), UriTemplate = uri ?? old?.UriTemplate ?? "", Title = title ?? old?.Title,
            Description = description ?? old?.Description, MimeType = old?.MimeType,
            Annotations = Annotate(old?.Annotations, priority, assistant, user), Icons = old?.Icons, Meta = old?.Meta,
        };
        var items = add ? Add(d.ResourceTemplates, item, r => r.UriTemplate, "Resource template") :
            Update(d.ResourceTemplates, old!.UriTemplate, r => r.UriTemplate, "Resource template", _ => item);
        return (d with { ResourceTemplates = items }, item);
    }, ct, new("name", name), new("uriTemplate", uri), new("title", title), new("description", description),
        new("priority", priority?.ToString(CultureInfo.InvariantCulture)), new("assistantAudience", assistant), new("userAudience", user));

    private static Task<CallToolResult> DeleteResource(RequestContext<CallToolRequestParams> request, string server,
        string name, bool template, CancellationToken ct) => TextResult(ChangeItem(request, server, "Type the resource name to delete it.", d =>
    {
        var updated = template ? d with { ResourceTemplates = Remove(d.ResourceTemplates, Find(d.ResourceTemplates, name, t => t.Name, "Resource template").UriTemplate, t => t.UriTemplate, "Resource template") } :
            d with { Resources = Remove(d.Resources, Find(d.Resources, name, r => r.Name, "Resource").Uri, r => r.Uri, "Resource") };
        return (updated, $"Resource {name} has been deleted.");
    }, ct, new ReviewField("name", name, TypeToConfirm: true)));

    private static Task<CallToolResult> ChangeItem(RequestContext<CallToolRequestParams> request, string server, string message,
        Func<CustomDefinition, (CustomDefinition Definition, object Result)> change, CancellationToken ct, params ReviewField[] fields) =>
        Run(request, async (editor, user) =>
        {
            var entry = await editor.OwnedAsync(user, Id(server), ct);
            var (updated, result) = change(await editor.ReadAsync(entry, ct));
            updated.Validate(entry.Id, entry.Active.Version);
            Review(request, user, entry.ETag, message, ct, [new("serverName", server), .. fields]);
            await editor.SaveAsync(entry, updated, ct);
            return result;
        });

    private static T Find<T>(IEnumerable<T> items, string name, Func<T, string> key, string label) where T : class =>
        items.FirstOrDefault(item => key(item).Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"{label} '{name}' not found.");
    private static CustomPrompt FindPrompt(CustomDefinition definition, string name) => Find(definition.Prompts, name, p => p.Template.Name, "Prompt");
    private static string Slug(string name) => RequiredText(Regex.Replace(RequiredText(name).ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-'));

    private static string? Website(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new ArgumentException("Supply an HTTP or HTTPS website URL.");
        return uri.AbsoluteUri;
    }

    private static Implementation CopyInfo(Implementation info, string id, string version, string? title = null,
        string? description = null, string? website = null) => new()
    {
        Name = id, Version = version, Title = title ?? info.Title, Description = description ?? info.Description,
        WebsiteUrl = website is null ? info.WebsiteUrl : Website(website), Icons = info.Icons,
    };

    private static Annotations? Annotate(Annotations? old, float? priority, bool? assistant, bool? user)
    {
        if (priority is < 0 or > 1) throw new ArgumentException("Priority must be between 0 and 1.");
        if (priority is null && assistant is null && user is null) return old;
        var roles = new List<Role>();
        if (assistant ?? old?.Audience?.Contains(Role.Assistant) == true) roles.Add(Role.Assistant);
        if (user ?? old?.Audience?.Contains(Role.User) == true) roles.Add(Role.User);
        return new() { Priority = priority ?? old?.Priority, Audience = roles, LastModified = old?.LastModified };
    }

    private static async Task<CallToolResult> TextResult(Task<CallToolResult> pending) =>
        new() { Content = [new TextContentBlock { Text = (await pending).StructuredContent!.Value.GetString()! }] };
}

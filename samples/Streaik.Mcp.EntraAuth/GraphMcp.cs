using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;
using Streaik.Mcp.Servers.MicrosoftGraph;
using Streaik.Mcp.Servers.SharePoint;

namespace Streaik.Mcp.EntraAuth;

internal sealed class GraphMcp
{
    private static readonly Lazy<Dictionary<string, GraphMcp>> Catalog = new(() => McpCatalog.Servers.Values
        .Where(entry => entry.Obo is not null && !entry.Simplicate && !McpHosting.ServerIds.Contains(entry.Id, StringComparer.Ordinal))
        .ToDictionary(entry => entry.Id, entry => new GraphMcp(entry), StringComparer.Ordinal));
    private readonly McpCatalog.Entry _entry;
    private readonly ListResourcesResult _resources;
    private readonly ListResourceTemplatesResult _templates;
    private readonly List<CatalogPrompt> _prompts;
    private readonly GraphResource[] _graphResources;
    private readonly SharePointResource[] _sharePointResources;

    private GraphMcp(McpCatalog.Entry entry)
    {
        _entry = entry;

        _resources = entry.Capabilities.Deserialize<ListResourcesResult>(McpJsonUtilities.DefaultOptions)!;
        _templates = entry.Capabilities.Deserialize<ListResourceTemplatesResult>(McpJsonUtilities.DefaultOptions)!;
        _prompts = entry.Capabilities.GetProperty("prompts").Deserialize<List<CatalogPrompt>>(McpJsonUtilities.DefaultOptions)!;
        _graphResources = _resources.Resources.Select(resource => (resource.Uri, resource.MimeType))
            .Concat(_templates.ResourceTemplates.Select(template => (Uri: template.UriTemplate, template.MimeType)))
            .Where(item => GraphResource.HasGraphPrefix(item.Uri)).Select(item => new GraphResource(item.Uri, item.MimeType)).ToArray();
        _sharePointResources = SharePointMcpTools.IsClassicServer(entry.Id)
            ? _templates.ResourceTemplates.Select(template => new SharePointResource(template.UriTemplate, template.MimeType)).ToArray() : [];
    }

    internal static GraphMcp? Find(string id) => Catalog.Value.GetValueOrDefault(id);

    internal void Configure(McpServerOptions session)
    {
        session.ServerInfo = _entry.CreateServerInfo();
        if (_entry.Instructions is { } instructions) session.ServerInstructions = instructions;
        session.ToolCollection = SharePointMcpTools.IsClassicServer(_entry.Id)
            ? SharePointMcpTools.Create(_entry.Id, session.ServerInfo.Icons) : MicrosoftGraphTools.Create(_entry.Id, session.ServerInfo.Icons);
        // Handlers preserve order and multiple catalog entries with the same URI template.
        session.Handlers = new McpServerHandlers();
        if (_resources.Resources.Count != 0 || _templates.ResourceTemplates.Count != 0)
        {
            session.Handlers.ListResourcesHandler = (_, _) => ValueTask.FromResult(_resources);
            session.Handlers.ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(_templates);
        }
        session.Handlers.ReadResourceHandler = ReadAsync;
        PublicWebResources.ConfigureFallback(session, uri => uri.IdnHost == "graph.microsoft.com" ||
            PublicWebResources.IsWorkspaceHost(uri.IdnHost) || uri.IdnHost is "teams.microsoft.com" or "outlook.office.com" or "outlook.office365.com");
        if (_prompts.Count == 0) return;
        session.Handlers.ListPromptsHandler = (_, _) => ValueTask.FromResult(new ListPromptsResult { Prompts = _prompts.Select(item => item.Template).ToArray() });
        session.Handlers.GetPromptHandler = (request, _) => ValueTask.FromResult(GetPrompt(request.Params!));
    }

    private async ValueTask<ReadResourceResult> ReadAsync(RequestContext<ReadResourceRequestParams> request, CancellationToken ct)
    {
        var input = request.Params?.Uri ?? "";
        if (SharePointMcpTools.IsClassicServer(_entry.Id))
        {
            if (!SharePointMcpTools.TryUri(input, out var sharePointUri))
                throw new McpProtocolException("Resource not found in this MCP catalog.", McpErrorCode.ResourceNotFound);
            if (_sharePointResources.FirstOrDefault(resource => resource.Matches(sharePointUri)) is { } sharePointMatch)
                return await SharePointMcpTools.ReadResourceAsync(request.Services!, sharePointUri, input, sharePointMatch.MimeType, ct);
            return await SharePointMcpTools.ReadFileLinkAsync(request.Services!, sharePointUri, input, ct);
        }
        if (!GraphResource.TryGraphUri(input, out var uri) || _graphResources.FirstOrDefault(resource => resource.Matches(uri)) is not { } match ||
            _entry.Id == "sharepoint" && uri.AbsolutePath.EndsWith("/contentTypes", StringComparison.Ordinal))
            return await MicrosoftGraphTools.ReadWorkspaceResourceAsync(_entry.Id, request, ct);

        var content = await request.Services!.GetRequiredService<GraphReads>().ReadAsync(uri, input, match.MimeType, ct,
            allowReportDownload: _entry.Id == "microsoft-reports",
            scopeRegistrationToMe: (_entry.Id is "microsoft-my-authentication-methods" or "microsoft-my-security") &&
                uri.AbsolutePath == GraphReads.RegistrationPath);
        return new() { Contents = [content] };
    }

    private GetPromptResult GetPrompt(GetPromptRequestParams request)
    {
        var prompt = _prompts.Find(item => item.Template.Name == request.Name)
            ?? throw new McpProtocolException("Prompt not found in this MCP catalog.", McpErrorCode.InvalidParams);
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var arg in prompt.Template.Arguments ?? [])
        {
            if (request.Arguments?.TryGetValue(arg.Name, out var value) == true && value.ValueKind == JsonValueKind.String)
                args[arg.Name] = value.GetString()!;
            else if (arg.Required == true)
                throw new McpProtocolException($"Missing prompt argument '{arg.Name}'.", McpErrorCode.InvalidParams);
        }

        var text = Regex.Replace(prompt.Prompt, "\\{([A-Za-z0-9_-]+)\\}", match => args.GetValueOrDefault(match.Groups[1].Value) ?? match.Value);
        return new() { Description = prompt.Template.Description, Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = text } }] };
    }

    private sealed record CatalogPrompt(string Prompt, Prompt Template);
}

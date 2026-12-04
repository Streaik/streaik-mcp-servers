using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Simplicate.Projects;
using Streaik.Mcp.Servers.Simplicate.Workflows;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class SimplicateModules
{
    internal static Action<McpServerOptions> Configure(McpCatalog.Entry entry, SimplicateOptions options)
    {
        var capabilities = JsonNode.Parse(entry.Capabilities.GetRawText().Replace("{organization}", options.Organization, StringComparison.Ordinal))!.AsObject();
        var resources = capabilities["resources"]!.AsArray();
        var templates = capabilities["resourceTemplates"]!.AsArray();
        foreach (var item in templates.ToArray())
        {
            var uri = item!["uriTemplate"]!.GetValue<string>();
            if (uri.Contains('{')) continue;
            var resource = item.DeepClone().AsObject();
            resource.Remove("uriTemplate");
            resource["uri"] = uri;
            resources.Add(resource);
            templates.Remove(item);
        }
        var paths = resources.Select(item => item!["uri"]!.GetValue<string>())
            .Concat(templates.Select(item => item!["uriTemplate"]!.GetValue<string>()))
            .Where(uri => uri.StartsWith(options.Api.AbsoluteUri, StringComparison.Ordinal))
            .Select(uri => new Regex(@"\A" + Regex.Replace(Regex.Escape(uri[options.Api.GetLeftPart(UriPartial.Authority).Length..].Split('?')[0]),
                @"\\\{[^}]+\}", "[^/%]+") + @"\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)).ToArray();
        var runtime = entry with { Capabilities = JsonSerializer.SerializeToElement(capabilities) };
        var catalogResources = new CatalogResources(runtime, async (request, ct) =>
        {
            var input = request.Params!.Uri;
            if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.IdnHost != options.Api.IdnHost ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                !paths.Any(path => path.IsMatch(Uri.UnescapeDataString(uri.AbsolutePath))))
                throw new McpProtocolException("This is not a listed Simplicate resource for the configured organization.", McpErrorCode.InvalidParams);

            using var response = await request.Services!.Simplicate().SendAsync(HttpMethod.Get, uri, null, ct);
            return new() { Contents = [new TextResourceContents { Uri = input, MimeType = "application/json", Text = await response.Content.ReadAsStringAsync(ct) }] };
        });
        var prompts = new CatalogPrompts(runtime);
        return session =>
        {
            session.ServerInfo = entry.CreateServerInfo();
            session.ServerInstructions = entry.Instructions;
            var tools = LocalToolSupport.CreateTools(entry.Id == "simplicate-projects" ? typeof(SimplicateProjects) : typeof(SimplicateWorkflows));
            foreach (var tool in LocalToolSupport.CreateTools(typeof(SimplicateCurrentUser))) tools.Add(tool);
            foreach (var tool in tools) tool.ProtocolTool.Icons ??= session.ServerInfo.Icons;
            session.ToolCollection = tools;
            session.Handlers = new();
            catalogResources.Configure(session.Handlers);
            prompts.Configure(session.Handlers);
        };
    }
}

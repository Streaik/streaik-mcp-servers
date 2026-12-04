using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Simplicate.CRM;
using Streaik.Mcp.Servers.Simplicate.Hours;
using Streaik.Mcp.Servers.Simplicate.HRM;
using Streaik.Mcp.Servers.Simplicate.Invoices;
using Streaik.Mcp.Servers.Simplicate.Projects;
using Streaik.Mcp.Servers.Simplicate.Sales;
using Streaik.Mcp.Servers.Simplicate.Workflows;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class SimplicateModules
{
    private static readonly IReadOnlyDictionary<string, (Type? Tools, bool CurrentUser)> Modules =
        new Dictionary<string, (Type?, bool)>(StringComparer.Ordinal)
        {
            ["simplicate-projects"] = (typeof(SimplicateProjects), true),
            ["simplicate-workflows"] = (typeof(SimplicateWorkflows), true),
            ["simplicate-hours"] = (typeof(SimplicateHours), true),
            ["simplicate-sales"] = (typeof(SimplicateSales), true),
            ["simplicate-invoices"] = (typeof(SimplicateInvoices), false),
            ["simplicate-crm"] = (typeof(SimplicateCRM), true),
            ["simplicate-hrm"] = (typeof(SimplicateHRM), true),
            ["simplicate-contact-sync"] = (typeof(SimplicateContactSync), false),
            ["simplicate-timeline"] = (null, false),
            ["simplicate-documents"] = (null, false),
            ["simplicate-project-settings"] = (null, false),
        };

    internal static bool Contains(string id) => Modules.ContainsKey(id);

    internal static Func<HttpContext, McpServerOptions, CancellationToken, Task> Configure(McpCatalog.Entry entry)
    {
        const string apiOrigin = "https://{organization}.simplicate.app";
        var module = Modules[entry.Id];
        var capabilities = JsonNode.Parse(entry.Capabilities.GetRawText())!.AsObject();
        var resources = capabilities["resources"]!.AsArray();
        var templates = capabilities["resourceTemplates"]!.AsArray();
        foreach (var item in templates.ToArray())
        {
            var uri = item!["uriTemplate"]!.GetValue<string>();
            if (uri.Replace("{organization}", "", StringComparison.Ordinal).Contains('{')) continue;
            var resource = item.DeepClone().AsObject();
            resource.Remove("uriTemplate");
            resource["uri"] = uri;
            resources.Add(resource);
            templates.Remove(item);
        }
        var paths = resources.Select(item => item!["uri"]!.GetValue<string>())
            .Concat(templates.Select(item => item!["uriTemplate"]!.GetValue<string>()))
            .Where(uri => uri.StartsWith(apiOrigin + "/api/v2/", StringComparison.Ordinal))
            .Select(uri => new Regex(@"\A" + Regex.Replace(Regex.Escape(uri[apiOrigin.Length..].Split('?')[0]),
                @"\\\{[^}]+\}", "[^/%]+") + @"\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)).ToArray();
        var capabilityTemplate = capabilities.ToJsonString();
        return (context, session, _) =>
        {
            var target = context.GetSimplicateAccess().Target;
            var runtime = entry with
            {
                Capabilities = JsonSerializer.Deserialize<JsonElement>(capabilityTemplate.Replace("{organization}", target.Organization, StringComparison.Ordinal)),
            };
            var catalogResources = new CatalogResources(runtime, async (request, ct) =>
            {
                var input = request.Params!.Uri;
                if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.IdnHost != target.Api.IdnHost ||
                    !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                    !paths.Any(path => path.IsMatch(Uri.UnescapeDataString(uri.AbsolutePath))))
                    throw new McpProtocolException("This is not a listed Simplicate resource for the request organization.", McpErrorCode.InvalidParams);

                using var response = await request.Services!.Simplicate().SendAsync(HttpMethod.Get, uri, null, ct);
                if (entry.Id == "simplicate-documents" && uri.AbsolutePath == "/api/v2/storage/loadfile")
                {
                    var mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                    if (mediaType != "application/json" && !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
                        return new() { Contents = [BlobResourceContents.FromBytes(await response.Content.ReadAsByteArrayAsync(ct), input, mediaType)] };
                }
                return new() { Contents = [new TextResourceContents { Uri = input, MimeType = "application/json", Text = await response.Content.ReadAsStringAsync(ct) }] };
            });
            session.ServerInfo = entry.CreateServerInfo();
            session.ServerInstructions = entry.Instructions;
            if (module.Tools is { } type)
            {
                var tools = LocalToolSupport.CreateTools(type);
                if (module.CurrentUser)
                    foreach (var tool in LocalToolSupport.CreateTools(typeof(SimplicateCurrentUser))) tools.Add(tool);
                foreach (var tool in tools) tool.ProtocolTool.Icons ??= session.ServerInfo.Icons;
                session.ToolCollection = tools;
            }
            session.Handlers = new();
            catalogResources.Configure(session.Handlers);
            new CatalogPrompts(runtime).Configure(session.Handlers);
            return Task.CompletedTask;
        };
    }
}

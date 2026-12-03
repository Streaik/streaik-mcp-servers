using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using Microsoft.Graph.Beta.Sites.Item.ContentTypes.AddCopyFromContentTypeHub;
using Microsoft.Graph.Beta.Sites.Item.Lists.Item.ContentTypes.AddCopy;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharePointList = Microsoft.Graph.Beta.Models.List;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphSites
{
    [Description("Enable or disable content types on a SharePoint list or document library.")]
    [McpServerTool(Title = "Configure SharePoint list content types", Name = "graph_sites_set_list_content_types_enabled",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> SetListContentTypesEnabled(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Microsoft Graph site ID containing the list or document library.")] string? siteId = null,
        [Description("Microsoft Graph list ID of the SharePoint list or document library.")] string? listId = null,
        [Description("True to enable content types; false to disable them.")] bool enabled = true,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent<object>(async () =>
        {
            var input = requestContext.Elicit(new SetEnabledInput { SiteId = siteId, ListId = listId, Enabled = enabled }, cancellationToken);
            var list = client.Sites[RequiredId(input.SiteId, nameof(siteId))].Lists[RequiredId(input.ListId, nameof(listId))];
            var current = await list.GetAsync(config => config.QueryParameters.Select = ["id", "displayName", "list"], cancellationToken)
                ?? throw new GraphToolException("Microsoft Graph returned no SharePoint list.");
            var currentValue = current.ListProp?.ContentTypesEnabled == true;
            if (currentValue == input.Enabled)
            {
                return new
                {
                    input.SiteId, input.ListId, current.DisplayName, ContentTypesEnabled = currentValue, Updated = false,
                    Status = currentValue ? "Content types are already enabled." : "Content types are already disabled.",
                };
            }

            var updated = await list.PatchAsync(new SharePointList { ListProp = new ListInfo { ContentTypesEnabled = input.Enabled } },
                cancellationToken: cancellationToken);
            var finalValue = updated?.ListProp?.ContentTypesEnabled ?? input.Enabled;
            return new
            {
                input.SiteId, input.ListId, DisplayName = updated?.DisplayName ?? current.DisplayName,
                PreviousContentTypesEnabled = currentValue, ContentTypesEnabled = finalValue, Updated = true,
                Status = finalValue ? "Enabled content types on the SharePoint list successfully."
                    : "Disabled content types on the SharePoint list successfully.",
            };
        }));

    [Description("Add an existing SharePoint site content type to a list or document library.")]
    [McpServerTool(Title = "Add site content type to SharePoint list", Name = "graph_sharepoint_add_site_content_type_to_list",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> AddSiteContentTypeToList(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Microsoft Graph site ID containing the list and site content type.")] string? siteId = null,
        [Description("Microsoft Graph list ID of the target SharePoint list or document library.")] string? listId = null,
        [Description("ID of the content type already available on the SharePoint site.")] string? contentTypeId = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent<object>(async () =>
        {
            var input = requestContext.Elicit(new AddToListInput { SiteId = siteId, ListId = listId, ContentTypeId = contentTypeId }, cancellationToken);
            var target = input.Validate();
            var site = client.Sites[target.SiteId];
            var types = await site.ContentTypes.GetAsync(config => config.QueryParameters.Select = ["id", "name", "group", "description"], cancellationToken);
            if (FindContentType(types, target.ContentTypeId) is null)
                throw new ValidationException($"Content type {target.ContentTypeId} is not available on site {target.SiteId}. " +
                    "Add it to the site first using graph_sharepoint_add_hub_content_type_to_site.");

            var listContentTypes = site.Lists[target.ListId].ContentTypes;
            var existing = FindContentType(await listContentTypes.GetAsync(
                config => config.QueryParameters.Select = ["id", "name", "group"], cancellationToken), target.ContentTypeId);
            if (existing is not null)
            {
                return new
                {
                    target.SiteId, target.ListId, target.ContentTypeId, existing.Name, existing.Group, Added = false,
                    AlreadyAvailable = true, Status = "The content type is already available on the target list.",
                };
            }

            var canonicalContentTypeUrl = $"{MicrosoftGraphTools.Origin}/beta/sites/{Uri.EscapeDataString(target.SiteId)}/contentTypes/{Uri.EscapeDataString(target.ContentTypeId)}";
            var added = await listContentTypes.AddCopy.PostAsync(new AddCopyPostRequestBody { ContentType = canonicalContentTypeUrl },
                cancellationToken: cancellationToken)
                ?? throw new GraphToolException("Microsoft Graph returned no content type after adding it to the list.");
            return new
            {
                target.SiteId, target.ListId, RequestedContentTypeId = target.ContentTypeId, ContentTypeId = added.Id,
                added.Name, added.Group, added.Description, CanonicalContentTypeUrl = canonicalContentTypeUrl,
                Added = true, AlreadyAvailable = false, Status = "Added the site content type to the target list successfully.",
            };
        }));

    [Description("Add or synchronize a published content type from the SharePoint Content Type Hub to a target SharePoint site.")]
    [McpServerTool(Title = "Add hub content type to SharePoint site", Name = "graph_sharepoint_add_hub_content_type_to_site",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> AddHubContentTypeToSite(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Microsoft Graph site ID of the target SharePoint site.")] string? siteId = null,
        [Description("Content type ID from the SharePoint Content Type Hub, e.g. 0x010100...")] string? contentTypeId = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent<object>(async () =>
        {
            var input = requestContext.Elicit(new AddFromHubInput { SiteId = siteId, ContentTypeId = contentTypeId }, cancellationToken);
            var id = ValidateContentTypeId(input.ContentTypeId);
            var types = client.Sites[RequiredId(input.SiteId, nameof(siteId))].ContentTypes;
            var existing = await types.GetAsync(config => config.QueryParameters.Select = ["id", "name", "group", "description"], cancellationToken);
            if (FindContentType(existing, id) is not null)
                throw new ValidationException("The content type is already available on the target site.");
            return await types.AddCopyFromContentTypeHub.PostAsync(new AddCopyFromContentTypeHubPostRequestBody { ContentTypeId = id },
                cancellationToken: cancellationToken);
        }));

    [Description("Set an existing content type as the default content type of a SharePoint list or document library.")]
    [McpServerTool(Title = "Set default SharePoint list content type", Name = "graph_sharepoint_set_default_content_type",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> SetDefaultContentType(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Microsoft Graph site ID containing the target list.")] string? siteId = null,
        [Description("Microsoft Graph list ID of the target list or document library.")] string? listId = null,
        [Description("ID of the content type already available on the target list.")] string? contentTypeId = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent<object>(async () =>
        {
            var input = requestContext.Elicit(new SetDefaultInput { SiteId = siteId, ListId = listId, ContentTypeId = contentTypeId }, cancellationToken);
            var target = input.Validate();
            var types = client.Sites[target.SiteId].Lists[target.ListId].ContentTypes;
            var existing = FindContentType(await types.GetAsync(config => config.QueryParameters.Select = ["id", "name", "order"],
                cancellationToken), target.ContentTypeId);
            if (existing is null)
                throw new ValidationException($"Content type {target.ContentTypeId} is not available on list {target.ListId}. Add it to the list first.");
            if (existing.Order?.Default == true)
                throw new ValidationException("The requested content type is already the default.");

            return await types[target.ContentTypeId].PatchAsync(new ContentType { Order = new ContentTypeOrder { Default = true, Position = 0 } },
                cancellationToken: cancellationToken);
        }));

    [Description("Remove a content type from a SharePoint list or document library.")]
    [McpServerTool(Title = "Remove content type from SharePoint list", Name = "graph_sharepoint_remove_content_type_from_list",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> RemoveContentTypeFromList(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Microsoft Graph site ID containing the target list.")] string? siteId = null,
        [Description("Microsoft Graph list ID of the target list or document library.")] string? listId = null,
        [Description("ID of the list content type to remove. Use the ID returned by the list's contentTypes collection.")] string? contentTypeId = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(async client =>
        {
            var input = new RemoveFromListInput { SiteId = siteId, ListId = listId, ContentTypeId = contentTypeId };
            // The tool allows omitted targets. Gather and confirm them in one resumable form.
            var needsTarget = string.IsNullOrWhiteSpace(siteId) || string.IsNullOrWhiteSpace(listId) || string.IsNullOrWhiteSpace(contentTypeId);
            if (needsTarget)
                input = requestContext.Elicit(input, cancellationToken);
            var target = input.Validate();
            if (needsTarget && !string.Equals(input.Confirmation, target.ContentTypeId, StringComparison.Ordinal))
                throw new ValidationException("Confirmation did not match the item ID. Nothing was deleted.");

            var types = client.Sites[target.SiteId].Lists[target.ListId].ContentTypes;
            var existing = FindContentType(await types.GetAsync(
                config => config.QueryParameters.Select = ["id", "name", "order", "readOnly", "sealed"], cancellationToken), target.ContentTypeId);
            if (existing is null)
            {
                return Structured(new
                {
                    target.SiteId, target.ListId, target.ContentTypeId, Removed = false, AlreadyAbsent = true,
                    Status = "The content type is not present on the target list.",
                });
            }
            if (existing.Order?.Default == true)
                throw new ValidationException($"Content type '{existing.Name}' is currently the default content type. Set another default content type before removing it.");

            const string success = "Removed the content type from the list successfully.";
            if (needsTarget)
                await types[target.ContentTypeId].DeleteAsync(cancellationToken: cancellationToken);
            else
            {
                var confirmed = await requestContext.ConfirmAndDeleteAsync<RemoveContentTypeConfirmation>(target.ContentTypeId,
                    ct => types[target.ContentTypeId].DeleteAsync(cancellationToken: ct), success, cancellationToken, exactMatch: true);
                if (confirmed.IsError == true) return confirmed;
            }
            return Structured(new
            {
                target.SiteId, target.ListId, target.ContentTypeId, existing.Name, Removed = true, AlreadyAbsent = false, Status = success,
            });
        });

    private static CallToolResult Structured(object value) => new() { StructuredContent = JsonSerializer.SerializeToElement(value, GraphToolSupport.OutputJson) };

    private static ContentType? FindContentType(ContentTypeCollectionResponse? response, string id) =>
        response?.Value?.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    private static string RequiredId(string? id, string name) => string.IsNullOrWhiteSpace(id)
        ? throw new ValidationException($"{name} is required.") : GraphToolSupport.ValidateId(id);

    private static string ValidateContentTypeId(string? value)
    {
        var id = RequiredId(value, "contentTypeId");
        return id.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? id : throw new ValidationException("contentTypeId must be a SharePoint content type ID starting with '0x'.");
    }

    [Description("Confirm configuring content types on a SharePoint list or document library.")]
    public sealed class SetEnabledInput
    {
        [Required, JsonPropertyName("siteId")] public string? SiteId { get; set; }
        [Required, JsonPropertyName("listId")] public string? ListId { get; set; }
        [Required, JsonPropertyName("enabled")] public bool Enabled { get; set; }
    }

    [Description("Confirm adding a published Content Type Hub content type to a SharePoint site.")]
    public sealed class AddFromHubInput
    {
        [Required, JsonPropertyName("siteId")] public string? SiteId { get; set; }
        [Required, JsonPropertyName("contentTypeId")] public string? ContentTypeId { get; set; }
    }

    public abstract class ListContentTypeInput
    {
        [Required, JsonPropertyName("siteId")] public string? SiteId { get; set; }
        [Required, JsonPropertyName("listId")] public string? ListId { get; set; }
        [Required, JsonPropertyName("contentTypeId")] public string? ContentTypeId { get; set; }

        internal (string SiteId, string ListId, string ContentTypeId) Validate() =>
            (RequiredId(SiteId, "siteId"), RequiredId(ListId, "listId"), ValidateContentTypeId(ContentTypeId));
    }

    [Description("Confirm adding an existing site content type to a SharePoint list or document library.")]
    public sealed class AddToListInput : ListContentTypeInput;

    [Description("Confirm setting the default content type of a SharePoint list or document library.")]
    public sealed class SetDefaultInput : ListContentTypeInput;

    [Description("Enter the SharePoint list content type to remove, then type the content type ID again to confirm.")]
    public sealed class RemoveFromListInput : ListContentTypeInput
    {
        [Required, JsonPropertyName("confirmation"), Description("Re-enter the exact content type ID to confirm removal.")]
        public string? Confirmation { get; set; }
    }

    [Description("Type the SharePoint list content type ID to confirm removal: {0}")]
    public sealed class RemoveContentTypeConfirmation : IHasName
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }
}

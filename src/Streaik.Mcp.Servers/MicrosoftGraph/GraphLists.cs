using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using GraphList = Microsoft.Graph.Beta.Models.List;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphLists
{
    [Description("Create a new Microsoft List")]
    [McpServerTool(Title = "Create a new Microsoft List", Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_CreateList(
        [Description("ID of the SharePoint site (e.g. 'contoso.sharepoint.com,GUID,GUID')")] string siteId,
        [Description("Title of the new list")] string listTitle,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Title of the new list")] SharePointListTemplate template = SharePointListTemplate.genericList,
        [Description("Description of the new list")] string? description = null,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(() =>
        {
            var input = requestContext.Elicit(new GraphNewSharePointList
            {
                Title = listTitle, Description = description, Template = template,
            }, cancellationToken);
            return client.Sites[siteId].Lists.PostAsync(new GraphList
            {
                DisplayName = input.Title,
                Description = input.Description,
                ListProp = new ListInfo { Template = input.Template.ToString() },
            }, cancellationToken: cancellationToken);
        }));

    [Description("Add a column to a Microsoft List")]
    [McpServerTool(Title = "Add a column to a Microsoft List", Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_AddColumn(
        [Description("ID of the SharePoint site (e.g. 'contoso.sharepoint.com,GUID,GUID')")] string siteId,
        [Description("ID of the Microsoft List")] string listId,
        [Description("Column name")] string columnName,
        [Description("Column display name")] string? columnDisplayName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("SharePoint column type")] SharePointColumnType columnType = SharePointColumnType.Text,
        [Description("Choices values. Comma seperated list.")] string? choices = null,
        [Description("Choice displayAs value: dropDownMenu, radioButtons or checkBoxes")] string? choiceSelect = null,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(() =>
        {
            var input = requestContext.Elicit(new GraphNewSharePointColumn
            {
                Name = columnName, DisplayName = columnDisplayName, ColumnType = columnType,
                Choices = choices, ChoiceSelect = choiceSelect,
            }, cancellationToken);
            return client.Sites[siteId].Lists[listId].Columns.PostAsync(CreateColumn(input), options =>
            {
                if (input.ColumnType is SharePointColumnType.Hyperlink or SharePointColumnType.Picture)
                    options.Headers.Add("Prefer", "apiversion=2.1");
            }, cancellationToken);
        }));

    [Description("Update a Microsoft List. Only supplied values are changed.")]
    [McpServerTool(Title = "Update Microsoft List", Name = "graph_lists_update_list",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_UpdateList(
        [Description("ID of the SharePoint site.")] string siteId,
        [Description("ID of the Microsoft List.")] string listId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Updated list display name.")] string? displayName = null,
        [Description("Updated list description.")] string? description = null,
        [Description("Whether list items can have content approval enabled.")] bool? contentTypesEnabled = null,
        [Description("Whether hidden list items are visible in search results.")] bool? hidden = null,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(() =>
        {
            var input = requestContext.Elicit(new GraphUpdateSharePointList
            {
                DisplayName = displayName, Description = description, ContentTypesEnabled = contentTypesEnabled, Hidden = hidden,
            }, cancellationToken);
            if (input is { DisplayName: null, Description: null, ContentTypesEnabled: null, Hidden: null })
                throw new ValidationException("At least one Microsoft List field must be supplied.");

            var patch = new GraphList();
            if (input.DisplayName is not null) patch.DisplayName = input.DisplayName;
            if (input.Description is not null) patch.Description = input.Description;
            if (input.ContentTypesEnabled is not null || input.Hidden is not null)
            {
                patch.ListProp = new ListInfo();
                if (input.ContentTypesEnabled is not null) patch.ListProp.ContentTypesEnabled = input.ContentTypesEnabled;
                if (input.Hidden is not null) patch.ListProp.Hidden = input.Hidden;
            }
            return client.Sites[siteId].Lists[listId].PatchAsync(patch, cancellationToken: cancellationToken);
        }));

    [Description("Delete a Microsoft List and all of its items.")]
    [McpServerTool(Title = "Delete Microsoft List", Name = "graph_lists_delete_list",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_DeleteList(
        [Description("ID of the SharePoint site.")] string siteId,
        [Description("ID of the Microsoft List to delete.")] string listId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteSharePointList>(listId,
            ct => client.Sites[siteId].Lists[listId].DeleteAsync(cancellationToken: ct),
            "Microsoft List deleted.", cancellationToken));

    [Description("Update an existing column in a Microsoft List. Only supplied values are changed.")]
    [McpServerTool(Title = "Update Microsoft List column", Name = "graph_lists_update_column",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_UpdateColumn(
        [Description("ID of the SharePoint site.")] string siteId,
        [Description("ID of the Microsoft List.")] string listId,
        [Description("ID of the column to update.")] string columnId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Updated display name.")] string? displayName = null,
        [Description("Updated column description.")] string? description = null,
        [Description("Whether the column is required.")] bool? required = null,
        [Description("Replacement comma-separated choices for an existing choice column.")] string? choices = null,
        [Description("Choice display mode: dropDownMenu, radioButtons, or checkBoxes.")] string? choiceSelect = null,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(() =>
        {
            var input = requestContext.Elicit(new GraphUpdateSharePointColumn
            {
                DisplayName = displayName, Description = description, Required = required, Choices = choices, ChoiceSelect = choiceSelect,
            }, cancellationToken);
            if (input is { DisplayName: null, Description: null, Required: null, Choices: null, ChoiceSelect: null })
                throw new ValidationException("At least one Microsoft List column field must be supplied.");

            var patch = new ColumnDefinition();
            if (input.DisplayName is not null) patch.DisplayName = input.DisplayName;
            if (input.Description is not null) patch.Description = input.Description;
            if (input.Required is not null) patch.Required = input.Required;
            if (input.Choices is not null || input.ChoiceSelect is not null)
            {
                patch.Choice = new ChoiceColumn();
                if (input.Choices is not null) patch.Choice.Choices = SplitChoices(input.Choices);
                if (input.ChoiceSelect is not null) patch.Choice.DisplayAs = input.ChoiceSelect;
            }
            return client.Sites[siteId].Lists[listId].Columns[columnId].PatchAsync(patch, cancellationToken: cancellationToken);
        }));

    [Description("Delete a column from a Microsoft List.")]
    [McpServerTool(Title = "Delete Microsoft List column", Name = "graph_lists_delete_column",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_DeleteColumn(
        [Description("ID of the SharePoint site.")] string siteId,
        [Description("ID of the Microsoft List.")] string listId,
        [Description("ID of the column to delete.")] string columnId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteSharePointColumn>(columnId,
            ct => client.Sites[siteId].Lists[listId].Columns[columnId].DeleteAsync(cancellationToken: ct),
            "Microsoft List column deleted.", cancellationToken));

    private static List<string>? SplitChoices(string? choices) =>
        choices?.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(value => value.Trim()).ToList();

    private static ColumnDefinition CreateColumn(GraphNewSharePointColumn input)
    {
        var column = new ColumnDefinition { Name = input.Name, DisplayName = input.DisplayName ?? input.Name };
        switch (input.ColumnType)
        {
            case SharePointColumnType.Text: column.Text = new(); break;
            case SharePointColumnType.MultiLineText: column.Text = new() { AllowMultipleLines = true, TextType = "plain" }; break;
            case SharePointColumnType.Number: column.Number = new(); break;
            case SharePointColumnType.Percentage: column.Number = new() { DisplayAs = "percentage" }; break;
            case SharePointColumnType.Currency: column.Currency = new() { Locale = "en-US" }; break;
            case SharePointColumnType.YesNo: column.Boolean = new(); break;
            case SharePointColumnType.Choice:
                column.Choice = new() { Choices = SplitChoices(input.Choices) ?? [], DisplayAs = input.ChoiceSelect ?? "dropDownMenu" };
                break;
            case SharePointColumnType.DateOnly: column.DateTime = new() { Format = "dateOnly" }; break;
            case SharePointColumnType.DateTime: column.DateTime = new() { Format = "dateTime" }; break;
            case SharePointColumnType.Hyperlink: column.HyperlinkOrPicture = new() { IsPicture = false }; break;
            case SharePointColumnType.Picture: column.HyperlinkOrPicture = new() { IsPicture = true }; break;
            default: throw new ValidationException($"Unsupported column type: {input.ColumnType}");
        }
        return column;
    }

    [Description("Please fill in the details for the new Microsoft List.")]
    private sealed class GraphNewSharePointList
    {
        [JsonPropertyName("title"), Required, Description("Name of the new list")] public string Title { get; set; } = "";
        [JsonPropertyName("description"), Description("Description of the list (optional)")] public string? Description { get; set; }
        [JsonPropertyName("template"), Required, Description("Template type for the new list")] public SharePointListTemplate Template { get; set; }
    }

    [Description("Please fill in the details for the new column.")]
    private sealed class GraphNewSharePointColumn
    {
        [JsonPropertyName("name"), Required, Description("Column name (no spaces, unique in list)")] public string Name { get; set; } = "";
        [JsonPropertyName("displayName"), Description("Column display name (optional, for UI)")] public string? DisplayName { get; set; }
        [JsonPropertyName("columnType"), Required, Description("Type of column")] public SharePointColumnType ColumnType { get; set; }
        [JsonPropertyName("choices"), Description("Choices (only for 'Choice' type), comma separated")] public string? Choices { get; set; }
        [JsonPropertyName("choiceSelect"), Description("Choice display mode: dropDownMenu, radioButtons, or checkBoxes.")] public string? ChoiceSelect { get; set; }
    }

    [Description("Please fill in the Microsoft List fields to update.")]
    private sealed class GraphUpdateSharePointList
    {
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("contentTypesEnabled")] public bool? ContentTypesEnabled { get; set; }
        [JsonPropertyName("hidden")] public bool? Hidden { get; set; }
    }

    [Description("Please fill in the Microsoft List column fields to update.")]
    private sealed class GraphUpdateSharePointColumn
    {
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("required")] public bool? Required { get; set; }
        [JsonPropertyName("choices")] public string? Choices { get; set; }
        [JsonPropertyName("choiceSelect")] public string? ChoiceSelect { get; set; }
    }

    [Description("Please confirm the Microsoft List ID to delete: {0}")]
    private sealed class GraphDeleteSharePointList : IHasName
    {
        [Required] public string Name { get; set; } = null!;
    }

    [Description("Please confirm the Microsoft List column ID to delete: {0}")]
    private sealed class GraphDeleteSharePointColumn : IHasName
    {
        [Required] public string Name { get; set; } = null!;
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SharePointColumnType { Text, MultiLineText, Number, Percentage, Currency, YesNo, Choice, DateOnly, DateTime, Hyperlink, Picture }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SharePointListTemplate { genericList, documentLibrary, tasks, issues, events }
}

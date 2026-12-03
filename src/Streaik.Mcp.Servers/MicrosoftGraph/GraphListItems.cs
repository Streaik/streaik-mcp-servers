using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphListItems
{
    [Description("Create a new Microsoft List item")]
    [McpServerTool(Title = "Create a new Microsoft List item", Destructive = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_CreateListItem(
        string siteId, string listId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Default values for the new list item fields. Use fieldname as key and defaultvalue as value. No nested objects. Use comma seperated strings for multivalue choice columns.")]
        Dictionary<string, object?>? defaultValues = null,
        CancellationToken cancellationToken = default) =>
        WriteItemAsync(requestContext, siteId, listId, itemId: null, defaultValues, cancellationToken);

    [Description("Update a Microsoft List item")]
    [McpServerTool(Title = "Update a Microsoft List item", Destructive = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_UpdateListItem(
        string siteId, string listId, string itemId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Default values for the list item fields. Use fieldname as key and defaultvalue as value. No nested objects. These override the current item values in the form. Use comma seperated strings for multivalue choice columns.")]
        Dictionary<string, object?>? defaultValues = null,
        CancellationToken cancellationToken = default) =>
        WriteItemAsync(requestContext, siteId, listId, itemId, defaultValues, cancellationToken);

    [Description("Delete a Microsoft List item")]
    [McpServerTool(Title = "Delete a Microsoft List item", Destructive = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphLists_DeleteListItem(
        [Description("ID of the SharePoint site (e.g. 'contoso.sharepoint.com,GUID,GUID')")] string siteId,
        [Description("ID of the Microsoft List")] string listId,
        [Description("ID of the list item to delete")] string itemId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<DeleteSharePointListItem>(itemId,
            ct => client.Sites[siteId].Lists[listId].Items[itemId].DeleteAsync(cancellationToken: ct),
            "List item deleted successfully.", cancellationToken));

    private static Task<CallToolResult> WriteItemAsync(RequestContext<CallToolRequestParams> requestContext,
        string siteId, string listId, string? itemId, Dictionary<string, object?>? defaultValues, CancellationToken ct) =>
        requestContext.WithOboGraphClient(async client =>
        {
            var target = client.Sites[siteId].Lists[listId];
            var list = await target.GetAsync(cancellationToken: ct);
            var current = itemId is null ? null : await target.Items[itemId].GetAsync(
                options => options.QueryParameters.Expand = ["fields"], ct);
            var columns = await target.Columns.GetAsync(options => options.Headers.Add("Prefer", "apiversion=2.1"), ct);

            var defaults = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (current?.Fields?.AdditionalData is { } existingFields)
                foreach (var (name, value) in existingFields) defaults[name] = value;
            foreach (var (name, value) in defaultValues ?? []) defaults[name] = value;

            var schema = new ElicitRequestParams.RequestSchema { Required = [] };
            var writable = new Dictionary<string, ColumnDefinition>(StringComparer.Ordinal);
            var prefills = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var column in columns?.Value ?? [])
            {
                if (column.Name is not { } name || name == "ID" || string.IsNullOrWhiteSpace(name) || column.ReadOnly == true)
                    continue;
                var value = Normalize(column, defaults.GetValueOrDefault(name));
                if (ColumnSchema(column, value) is not { } definition || !writable.TryAdd(name, column)) continue;
                schema.Properties.Add(name, definition);
                if (column.Required == true) schema.Required.Add(name);
                if (value is not null) prefills[name] = value;
            }

            var message = list?.DisplayName ?? list?.Name ?? (itemId is null ? "New SharePoint list item" : "Update SharePoint list item");
            var answers = requestContext.ElicitForm("elicitForm", message, schema, ct, requestContext.ElicitationStateSuffix());
            var fields = new FieldValueSet();
            var hasHyperlinkOrPicture = false;
            foreach (var (name, column) in writable)
            {
                var value = answers is null ? prefills.GetValueOrDefault(name)
                    : answers.TryGetValue(name, out var answer) ? Normalize(column, answer) : null;
                if (value is null) continue;

                if (column.HyperlinkOrPicture is not null && value is string url)
                {
                    value = new UntypedObject(new Dictionary<string, UntypedNode>
                    {
                        ["Description"] = new UntypedString(url),
                        ["Url"] = new UntypedString(url),
                    });
                    hasHyperlinkOrPicture = true;
                }
                if (value is string[])
                    fields.AdditionalData[$"{name}@odata.type"] = "Collection(Edm.String)";
                fields.AdditionalData[name] = value;
            }

            if (itemId is null)
            {
                var missing = schema.Required.Where(name => !fields.AdditionalData.ContainsKey(name)).ToArray();
                if (missing.Length > 0)
                {
                    var required = $"Provide values for required fields: {string.Join(", ", missing)}.";
                    if (answers is not null) throw new ValidationException(required);
                    return await requestContext.WithStructuredContent(() => Task.FromResult<object?>(new
                    {
                        Message = $"This client does not support elicitation. {required}",
                    }));
                }
                return await requestContext.WithStructuredContent(() => target.Items.PostAsync(new ListItem { Fields = fields },
                    options => AddLinkPreference(options.Headers, hasHyperlinkOrPicture), ct));
            }

            if (fields.AdditionalData.Count == 0) throw new ValidationException("No field values supplied.");
            return await requestContext.WithStructuredContent(() => target.Items[itemId].Fields.PatchAsync(fields,
                options => AddLinkPreference(options.Headers, hasHyperlinkOrPicture), ct));
        });

    private static void AddLinkPreference(Microsoft.Kiota.Abstractions.RequestHeaders headers, bool hasHyperlinkOrPicture)
    {
        if (hasHyperlinkOrPicture) headers.Add("Prefer", "apiversion=2.1");
    }

    private static ElicitRequestParams.PrimitiveSchemaDefinition? ColumnSchema(ColumnDefinition column, object? value)
    {
        var title = column.DisplayName ?? column.Name;
        var description = column.Description ?? "";
        if (column.Text is not null)
            return new ElicitRequestParams.StringSchema { Title = title, Description = description, Default = value as string };
        if (column.Number is not null || column.Currency is not null)
            return new ElicitRequestParams.NumberSchema
            {
                Title = title, Description = description, Minimum = column.Number?.Minimum, Maximum = column.Number?.Maximum,
                Default = value is null ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture),
            };
        if (column.Choice is { } choice)
        {
            var options = choice.Choices?.Select(option => new ElicitRequestParams.EnumSchemaOption { Title = option, Const = option }).ToArray() ?? [];
            return IsMultichoice(column)
                ? new ElicitRequestParams.TitledMultiSelectEnumSchema
                {
                    Title = title, Description = description, Default = value as string[], Items = new() { AnyOf = options },
                }
                : new ElicitRequestParams.TitledSingleSelectEnumSchema
                {
                    Title = title, Description = description, Default = value as string, OneOf = options,
                };
        }
        if (column.DateTime is not null)
            return new ElicitRequestParams.StringSchema
            {
                Title = title, Description = description, Default = value as string, Format = IsDateOnly(column) ? "date" : "date-time",
            };
        if (column.Boolean is not null)
            return new ElicitRequestParams.BooleanSchema
            {
                Title = title, Description = description,
                Default = value as bool? ?? (column.DefaultValue?.Value is { } fallback ? fallback == "1" : null),
            };
        return column.HyperlinkOrPicture is null ? null : new ElicitRequestParams.StringSchema
        {
            Title = title, Description = description, Default = value as string, Format = "uri",
        };
    }

    private static object? Normalize(ColumnDefinition column, object? raw)
    {
        var value = Unwrap(raw);
        if (column.HyperlinkOrPicture is not null)
            return value is IDictionary<string, UntypedNode> link && link.TryGetValue("Url", out var url)
                ? AsText(Unwrap(url)) : AsText(value);
        if (column.Text is not null) return AsText(value);
        if (column.Number is not null || column.Currency is not null)
        {
            if (value is int or long or decimal) return value;
            return double.TryParse(AsText(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                double.IsFinite(number) ? number : null;
        }
        if (column.Choice is { } choice)
        {
            if (!IsMultichoice(column)) return value is string single ? AsText(single) : null;
            var values = value switch
            {
                string text when choice.Choices?.Contains(text) == true => [text],
                string text => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                IEnumerable<object?> sequence => sequence.Select(item => AsText(Unwrap(item))).OfType<string>().ToArray(),
                _ => [],
            };
            return values.Length == 0 ? null : values;
        }
        if (column.DateTime is not null)
        {
            var text = AsText(value);
            if (IsDateOnly(column) && DateOnly.TryParse(text, CultureInfo.InvariantCulture, out var date))
                return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dateTime)) return null;
            return IsDateOnly(column) ? dateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : dateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }
        if (column.Boolean is not null)
            return value switch
            {
                bool boolean => boolean,
                int number => number != 0,
                long number => number != 0,
                _ => AsText(value) switch { "1" => true, "0" => false, var text when bool.TryParse(text, out var parsed) => parsed, _ => null },
            };
        return null;
    }

    private static bool IsMultichoice(ColumnDefinition column) => column.Choice?.DisplayAs == "checkBoxes";
    private static bool IsDateOnly(ColumnDefinition column) => string.Equals(column.DateTime?.Format, "dateOnly", StringComparison.OrdinalIgnoreCase);

    private static string? AsText(object? value) => value switch
    {
        string text when !string.IsNullOrWhiteSpace(text) => text,
        DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
        bool boolean => boolean ? "true" : "false",
        int or long or double or float or decimal => Convert.ToString(value, CultureInfo.InvariantCulture),
        _ => null,
    };

    private static object? Unwrap(object? raw) => raw switch
    {
        UntypedNode node => node.GetValue(),
        JsonElement json => json.ValueKind switch
        {
            JsonValueKind.String => json.GetString(),
            JsonValueKind.Number when json.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number when json.TryGetDouble(out var number) => number,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Array => json.EnumerateArray().Cast<object>().ToArray(),
            _ => null,
        },
        _ => raw,
    };

    [Description("Please fill in the list item ID to confirm deletion: {0}")]
    private sealed class DeleteSharePointListItem : IHasName
    {
        [JsonPropertyName("name"), Required, Description("The ID of the list item to delete.")]
        public string Name { get; set; } = null!;
    }
}

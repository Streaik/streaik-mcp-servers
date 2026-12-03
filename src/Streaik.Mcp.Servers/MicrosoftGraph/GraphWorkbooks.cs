using System.ComponentModel;
using System.Globalization;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using CsvReader = CsvHelper.CsvReader;
using CsvHelperException = CsvHelper.CsvHelperException;
using CsvHelper.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphWorkbooks
{
    [Description("Add a new worksheet to an Excel workbook on OneDrive/SharePoint. Optionally set a name and activate it.")]
    [McpServerTool(
        Title = "Add worksheet to Excel",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphWorkbooks_AddWorksheet(
        string excelFileUrl,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional worksheet name. If omitted, Excel assigns a name.")]
            string? worksheetName = null,
        CancellationToken cancellationToken = default) =>
            await requestContext.WithOboGraphClient(async client =>
            await requestContext.WithStructuredContent(async () =>
    {
        var (typed, notAccepted, result) = await requestContext.TryElicit(
            new GraphAddWorksheet
            {
                Name = worksheetName,
            },
            cancellationToken
        );

        // Resolve the DriveItem from the sharing/ODSP URL
        var driveItem = await GetWorkbookItemAsync(client, excelFileUrl, cancellationToken);

        var addBody =
            new Microsoft.Graph.Beta.Drives.Item.Items.Item.Workbook.Worksheets.Add.AddPostRequestBody();

        if (!string.IsNullOrWhiteSpace(typed?.Name))
            addBody.Name = typed?.Name;

        return await client
            .Drives[driveItem!.ParentReference!.DriveId]
            .Items[driveItem.Id]
            .Workbook
            .Worksheets
            .Add
            .PostAsync(addBody, cancellationToken: cancellationToken);
    }));

    [Description("Please fill in the details to add a worksheet to an Excel workbook.")]
    public class GraphAddWorksheet
    {
        [JsonPropertyName("name")]
        [Description("The name of the new worksheet.")]
        public string? Name { get; set; }
    }

    [Description("Add a new row to an Excel table on OneDrive/SharePoint. Use defaultValues dictionary to add default values to the Excel new row form.")]
    [McpServerTool(
            Title = "Add row to Excel table",
            OpenWorld = false)]
    public static async Task<CallToolResult?> GraphWorkbooks_AddRowToTable(
            string excelFileUrl,
            string tableName,
            RequestContext<CallToolRequestParams> requestContext,
            [Description("Default values for the row form. Format: key is row name, value is default value.")]
        Dictionary<string, string>? defaultValues = null,
            CancellationToken cancellationToken = default) =>
                await requestContext.WithOboGraphClient(async (graphClient) =>
                await requestContext.WithStructuredContent(async () =>
    {
        var driveItem = await GetWorkbookItemAsync(graphClient, excelFileUrl, cancellationToken);
        var columnsResponse = await graphClient.Drives[driveItem?.ParentReference?.DriveId]
            .Items[driveItem?.Id]
            .Workbook
            .Tables[tableName].Columns
            .GetAsync(cancellationToken: cancellationToken);

        var columns = columnsResponse?.Value?.Select(col => col.Name).OfType<string>().ToList() ?? [];
        if (columns.Count == 0) throw new ValidationException("The Excel table did not return any columns.");

        if (defaultValues == null)
        {
            throw new ValidationException($"defaultValues missing. Please provide some default values. Column names: {string.Join(",", columns)}");
        }

        var defaults = new Dictionary<string, string>(defaultValues, StringComparer.OrdinalIgnoreCase);
        var values = requestContext.ElicitForm("workbookRow", "Please fill in the values of the Excel table", new()
        {
            Properties = columns.ToDictionary(name => name, name => (ElicitRequestParams.PrimitiveSchemaDefinition)
                new ElicitRequestParams.StringSchema { Title = name, Default = defaults.GetValueOrDefault(name) }),
        }, cancellationToken, requestContext.ElicitationStateSuffix(targetId: JsonSerializer.Serialize(new
        {
            driveItem!.Id, driveItem.ParentReference!.DriveId, columns,
        })));
        var fallback = defaults.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.OrdinalIgnoreCase);
        if (values is not null && values.Values.Any(value => value.ValueKind != JsonValueKind.String))
            throw new ToolElicitationException("The Excel row form must contain text values.");
        var valuesNode = BuildValuesNode(columns, values is null ? fallback : ExtractValues(values));

        var newRow = await graphClient.Drives[driveItem?.ParentReference?.DriveId]
            .Items[driveItem?.Id]
            .Workbook.Tables[tableName].Rows
            .PostAsync(new Microsoft.Graph.Beta.Models.WorkbookTableRow
            {
                Values = valuesNode
            }, cancellationToken: cancellationToken);


        return newRow;
    }));

    private static readonly char[] charArray = [';', ',', '\t', '|'];

    [Description("Import a remote CSV (by URL) into a new Excel table on OneDrive/SharePoint. Downloads CSV, fills worksheet, and creates an Excel table.")]
    [McpServerTool(
        Title = "Create Excel table from remote CSV",
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphWorkbooks_CreateTableFromCsvLink(
        string excelFileUrl,
        string worksheetName,
        string csvUrl,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
            await GraphToolSupport.WithExceptionCheck(async () =>
            await requestContext.WithOboGraphClient(async client =>
    {
        var input = requestContext.Elicit(new CsvImportInput { CsvUrl = csvUrl, WorksheetName = worksheetName }, cancellationToken);
        var workbook = await ResolveWorkbookAsync(client, excelFileUrl, cancellationToken);
        var (_, csvRaw) = await serviceProvider.GetRequiredService<SkillFileDownloads>()
            .ReadAsync(input.CsvUrl, "import.csv", cancellationToken);
        var values = ReadCsv(csvRaw, cancellationToken);
        var address = $"A1:{GetExcelColumnName(values[0].Length)}{values.Count}";

        await SendWorkbookNoContentAsync(serviceProvider, requestContext, workbook, HttpMethod.Patch,
            RangePath(input.WorksheetName, address), new { values }, cancellationToken);
        var table = await SendWorkbookJsonAsync(serviceProvider, requestContext, workbook, HttpMethod.Post,
            $"worksheets/{EscapePath(input.WorksheetName)}/tables/add", new { address, hasHeaders = true }, cancellationToken);
        var tableName = table.TryGetProperty("name", out var name) ? name.GetString() ?? "UnknownTable" : "UnknownTable";
        var workbookGraphUrl = $"https://graph.microsoft.com/beta/drives/{EscapePath(workbook.DriveId)}/items/{EscapePath(workbook.ItemId)}/workbook/tables/{EscapePath(tableName)}";
        return new { TableName = tableName, Address = address }.ToJsonContentBlock(workbookGraphUrl).ToCallToolResult();
    }));

    private static List<string[]> ReadCsv(string text, CancellationToken ct)
    {
        using var reader = new StringReader(text);
        using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            DetectDelimiter = true, DetectDelimiterValues = [.. charArray.Select(c => c.ToString())],
            ExceptionMessagesContainRawData = false,
        });
        try
        {
            if (!csv.Read()) throw new ValidationException("The CSV file is empty.");
            csv.ReadHeader();
            var header = csv.HeaderRecord!;
            if (header.Length is 0 or > 16_384) throw new ValidationException("Invalid number of CSV columns.");
            var matrix = new List<string[]> { header };
            while (csv.Read())
            {
                ct.ThrowIfCancellationRequested();
                if ((long)(matrix.Count + 1) * header.Length > 250_000)
                    throw new ValidationException("The CSV import exceeds 250,000 cells.");
                matrix.Add(Enumerable.Range(0, header.Length).Select(index => csv.GetField(index)?.Trim() ?? "").ToArray());
            }
            return matrix;
        }
        catch (CsvHelperException) { throw new ValidationException("The CSV file could not be parsed."); }
    }

    [Description("Review the remote CSV import before modifying the workbook.")]
    private sealed class CsvImportInput
    {
        [Required, JsonPropertyName("csvUrl")] public string CsvUrl { get; set; } = default!;
        [Required, JsonPropertyName("worksheetName")] public string WorksheetName { get; set; } = default!;
    }

    private static string GetExcelColumnName(int columnNumber)
    {
        string columnName = "";
        while (columnNumber > 0)
        {
            int modulo = (columnNumber - 1) % 26;
            columnName = Convert.ToChar('A' + modulo) + columnName;
            columnNumber = (columnNumber - modulo) / 26;
        }
        return columnName;
    }

}

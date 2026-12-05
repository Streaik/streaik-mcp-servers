using System.ComponentModel;
using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.OpenXml.ClosedXml;

internal static class ClosedXmlTools
{
    [Description("Create a new Excel workbook (.xlsx) with a single empty sheet named 'Sheet1'.")]
    [McpServerTool(Name = "closedxml_new_workbook", ReadOnly = false, OpenWorld = false, Idempotent = false, Destructive = false)]
    public static Task<CallToolResult> ClosedXML_NewWorkbook(
        [Description("Filename without .xlsx extension")] string fileName,
        [Description("Name of the sheet")] string sheetName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Cell values")] Dictionary<string, string>? values = null,
        [Description("Cell formulas")] Dictionary<string, string>? formulas = null,
        CancellationToken cancellationToken = default) => Execute(requestContext, cancellationToken, async files =>
    {
        if ((long)(values?.Count ?? 0) + (formulas?.Count ?? 0) > 10_000)
            throw new ArgumentException("Supply at most 10,000 initial values and formulas.");
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(sheetName);
        foreach (var (address, value) in values ?? []) worksheet.Cell(address).Value = value;
        foreach (var (address, formula) in formulas ?? []) worksheet.Cell(address).FormulaA1 = formula;
        return Link(await files.Upload(fileName + ".xlsx", Save(workbook, cancellationToken), cancellationToken));
    });

    [Description("Add a new sheet to an existing Excel workbook.")]
    [McpServerTool(Name = "closedxml_add_sheet", ReadOnly = false)]
    public static Task<CallToolResult> ClosedXML_AddSheet(
        [Description("File url")] string fileUrl,
        [Description("Name of the new sheet")] string newSheetName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => Edit(requestContext, fileUrl, cancellationToken,
            workbook => workbook.Worksheets.Add(newSheetName));

    [Description("Update cell values or formulas, or patch formatting without changing content. An optional endpoint selects a rectangular range of at most 10,000 cells.")]
    [McpServerTool(Name = "closedxml_set_cell", ReadOnly = false)]
    public static Task<CallToolResult> ClosedXML_SetCellValue(
        [Description("File url")] string fileUrl,
        [Description("Sheet name")] string sheetName,
        [Description("Cell address (e.g. A1)")] string cellAddress,
        [Description("New cell value")] string value,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default,
        [Description("value (default), formula, or formatOnly. formatOnly ignores value and formula.")] string operation = "value",
        [Description("Optional last cell of a rectangular range, e.g. C5. Maximum 10,000 cells.")] string? endCellAddress = null,
        [Description("Partial formatting patch; omitted properties keep their current settings.")] ClosedXmlFormattingPatch? formatting = null,
        [Description("Formula in A1 notation, required for the formula operation.")] string? formula = null) =>
        Edit(requestContext, fileUrl, cancellationToken, workbook =>
            ClosedXmlCells.EditCells(workbook.Worksheet(sheetName), cellAddress, value, operation, endCellAddress, formatting, formula));

    [Description("Inspect cell values, formulas, formatting, dimensions, merges, and conditional rule summaries for a cell or rectangular range of at most 10,000 cells.")]
    [McpServerTool(Name = "closedxml_get_cell", ReadOnly = true)]
    public static Task<CallToolResult> ClosedXML_GetCellValue(
        [Description("File url")] string fileUrl,
        [Description("Sheet name")] string sheetName,
        [Description("Cell address (e.g. B2)")] string cellAddress,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default,
        [Description("Optional last cell of a rectangular range, e.g. C5. Maximum 10,000 cells.")] string? endCellAddress = null) =>
        Read(requestContext, fileUrl, cancellationToken, workbook =>
            ClosedXmlCells.InspectCells(workbook.Worksheet(sheetName), cellAddress, endCellAddress));

    [Description("List all sheet names in an Excel workbook.")]
    [McpServerTool(Name = "closedxml_list_sheets", ReadOnly = true)]
    public static Task<CallToolResult> ClosedXML_ListSheets(
        [Description("File url")] string fileUrl,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => Read(requestContext, fileUrl, cancellationToken,
            workbook => new { sheetNames = workbook.Worksheets.Select(sheet => sheet.Name).ToArray() });

    [Description("Export a worksheet from an Excel file to CSV format.")]
    [McpServerTool(Name = "closedxml_to_csv", ReadOnly = false)]
    public static Task<CallToolResult> ClosedXML_ToCsv(
        [Description("File url of the Excel workbook")] string fileUrl,
        [Description("Name of the sheet to export")] string sheetName,
        [Description("Optional new file name (without extension)")] string? csvFileName,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => Execute(requestContext, cancellationToken, async files =>
    {
        var (name, _, bytes) = await files.ReadDriveFileAsync(fileUrl, cancellationToken);
        using var stream = PreparedStream(bytes);
        using var workbook = new XLWorkbook(stream);
        var csv = new StringBuilder();
        foreach (var row in workbook.Worksheet(sheetName).RowsUsed())
        {
            var first = true;
            foreach (var cell in row.CellsUsed())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!first) csv.Append(',');
                first = false;
                var value = cell.GetFormattedString();
                if (value.AsSpan().ContainsAny(",\"\r\n")) csv.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
                else csv.Append(value);
                if (csv.Length > DelegatedFiles.OfficeFileLimit / 2) throw new ArgumentException("The CSV output exceeds the size limit.");
            }
            csv.AppendLine();
        }
        var fileName = csvFileName ?? $"{Path.GetFileNameWithoutExtension(name)}_{sheetName}";
        return Link(await files.Upload(fileName + ".csv", new BinaryData(Encoding.UTF8.GetBytes(csv.ToString())), cancellationToken));
    });

    [Description("Calculate the numeric sum of a given cell range in an Excel sheet.")]
    [McpServerTool(Name = "closedxml_sum_range", ReadOnly = true)]
    public static Task<CallToolResult> ClosedXML_SumRange(
        [Description("File url")] string fileUrl,
        [Description("Sheet name")] string sheetName,
        [Description("Cell range (e.g. A1:A10)")] string rangeAddress,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => Read(requestContext, fileUrl, cancellationToken, workbook =>
    {
        double sum = 0;
        foreach (var cell in workbook.Worksheet(sheetName).Range(rangeAddress).CellsUsed())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = cell.Value;
            if (value.Type == XLDataType.Number) sum += cell.GetDouble();
            else if (value.Type == XLDataType.Text && double.TryParse(cell.GetText(), out var number)) sum += number;
        }
        return new { result = sum };
    });

    private static Task<CallToolResult> Read<T>(RequestContext<CallToolRequestParams> request, string url, CancellationToken ct,
        Func<XLWorkbook, T> read) => Execute(request, ct, async files =>
    {
        var (_, _, bytes) = await files.ReadDriveFileAsync(url, ct);
        using var stream = PreparedStream(bytes);
        using var workbook = new XLWorkbook(stream);
        return LocalToolSupport.Structured(read(workbook));
    });

    private static Task<CallToolResult> Edit(RequestContext<CallToolRequestParams> request, string url, CancellationToken ct,
        Action<XLWorkbook> edit) => Execute(request, ct, async files =>
    {
        var (target, bytes) = await files.DownloadOfficeDocumentAsync(url, ct);
        using var stream = PreparedStream(bytes.ToMemory());
        using var workbook = new XLWorkbook(stream);
        edit(workbook);
        return Link(await files.UploadOfficeDocumentAsync(target, Save(workbook, ct), ct));
    });

    private static MemoryStream PreparedStream(ReadOnlyMemory<byte> bytes)
    {
        var stream = new MemoryStream(bytes.ToArray());
        try
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                if (archive.Entries.Count > 4_096 || archive.Entries.Sum(entry => (decimal)entry.Length) > 128 * 1024 * 1024)
                    throw new ArgumentException("The expanded workbook exceeds the supported size limits.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static BinaryData Save(XLWorkbook workbook, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return new BinaryData(stream.ToArray());
    }

    private static CallToolResult Link(ResourceLinkBlock link) => new() { Content = [link] };

    private static Task<CallToolResult> Execute(RequestContext<CallToolRequestParams> request, CancellationToken ct,
        Func<OpenXmlFiles, Task<CallToolResult>> execute) => OpenXmlToolSupport.WithExceptionCheck(() => request.WithOfficeFiles(ct, execute));
}

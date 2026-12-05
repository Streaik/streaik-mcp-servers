using System.ComponentModel;
using ClosedXML.Excel;

namespace Streaik.Mcp.Servers.OpenXml.ClosedXml;

internal static class ClosedXmlCells
{
    internal static void EditCells(IXLWorksheet sheet, string cellAddress, string value,
        string operation = "value", string? endCellAddress = null,
        ClosedXmlFormattingPatch? formatting = null, string? formula = null)
    {
        if (operation is not ("value" or "formula" or "formatOnly"))
            throw new ArgumentException("Operation must be value, formula, or formatOnly.", nameof(operation));
        if (operation == "formula" && string.IsNullOrWhiteSpace(formula))
            throw new ArgumentException("A nonempty formula is required for the formula operation.", nameof(formula));

        var range = GetBoundedRange(sheet, cellAddress, endCellAddress);
        foreach (var cell in range.Cells())
        {
            if (operation == "value")
            {
                var originalStyle = cell.Style;
                cell.Value = value;
                // ClosedXML can infer wrapping/quote-prefix formatting from text.
                cell.Style = originalStyle;
            }
            else if (operation == "formula")
                cell.FormulaA1 = formula!;

            // Patch each cell independently so heterogeneous range styles remain intact.
            formatting?.Apply(cell.Style);
        }
    }

    internal static object InspectCells(IXLWorksheet sheet, string cellAddress, string? endCellAddress = null)
    {
        var range = GetBoundedRange(sheet, cellAddress, endCellAddress);
        var first = range.FirstCell();
        return new
        {
            callValuye = first.Value.ToString(),
            value = first.Value.ToString(),
            formula = first.HasFormula ? first.FormulaA1 : null,
            range = range.RangeAddress.ToString(),
            cells = range.Cells().Select(cell => new
            {
                address = cell.Address.ToString(),
                value = cell.Value.ToString(),
                formula = cell.HasFormula ? cell.FormulaA1 : null,
                dataType = cell.DataType.ToString(),
                style = DescribeStyle(cell.Style)
            }).ToArray(),
            rows = range.Rows().Select(row => new
            {
                number = row.RowNumber(),
                height = sheet.Row(row.RowNumber()).Height,
                hidden = sheet.Row(row.RowNumber()).IsHidden
            }).ToArray(),
            columns = range.Columns().Select(column => new
            {
                number = column.ColumnNumber(),
                width = sheet.Column(column.ColumnNumber()).Width,
                hidden = sheet.Column(column.ColumnNumber()).IsHidden
            }).ToArray(),
            merges = sheet.MergedRanges.Where(merged => merged.Intersects(range))
                .Select(merged => merged.RangeAddress.ToString()).ToArray(),
            conditionalRules = sheet.ConditionalFormats
                .Where(rule => rule.Ranges.Any(appliesTo => appliesTo.Intersects(range)))
                .Select(rule => new
                {
                    type = rule.ConditionalFormatType.ToString(),
                    ranges = rule.Ranges.Select(appliesTo => appliesTo.RangeAddress.ToString()).ToArray(),
                    stopIfTrue = rule.StopIfTrue
                }).ToArray()
        };
    }

    private static IXLRange GetBoundedRange(IXLWorksheet sheet, string cellAddress, string? endCellAddress)
    {
        var range = sheet.Range(cellAddress, endCellAddress ?? cellAddress);
        if ((long)range.RowCount() * range.ColumnCount() > 10_000)
            throw new ArgumentException("The selected range must contain at most 10,000 cells.", nameof(endCellAddress));
        return range;
    }

    private static object DescribeStyle(IXLStyle style) => new
    {
        font = new
        {
            name = style.Font.FontName, size = style.Font.FontSize,
            bold = style.Font.Bold, italic = style.Font.Italic,
            underline = style.Font.Underline.ToString(), strikethrough = style.Font.Strikethrough,
            color = style.Font.FontColor.ToString()
        },
        fill = new
        {
            pattern = style.Fill.PatternType.ToString(),
            backgroundColor = style.Fill.BackgroundColor.ToString(),
            patternColor = style.Fill.PatternColor.ToString()
        },
        border = new
        {
            top = style.Border.TopBorder.ToString(), topColor = style.Border.TopBorderColor.ToString(),
            bottom = style.Border.BottomBorder.ToString(), bottomColor = style.Border.BottomBorderColor.ToString(),
            left = style.Border.LeftBorder.ToString(), leftColor = style.Border.LeftBorderColor.ToString(),
            right = style.Border.RightBorder.ToString(), rightColor = style.Border.RightBorderColor.ToString()
        },
        alignment = new
        {
            horizontal = style.Alignment.Horizontal.ToString(), vertical = style.Alignment.Vertical.ToString(),
            wrapText = style.Alignment.WrapText, textRotation = style.Alignment.TextRotation,
            indent = style.Alignment.Indent, shrinkToFit = style.Alignment.ShrinkToFit
        },
        numberFormat = new { id = style.NumberFormat.NumberFormatId, format = style.NumberFormat.Format }
    };
}

public sealed class ClosedXmlFormattingPatch
{
    public ClosedXmlFontPatch? Font { get; set; }
    public ClosedXmlFillPatch? Fill { get; set; }
    public ClosedXmlBorderPatch? Border { get; set; }
    public ClosedXmlAlignmentPatch? Alignment { get; set; }
    [Description("Custom Excel number format code. Takes precedence over NumberFormatId.")]
    public string? NumberFormat { get; set; }
    public int? NumberFormatId { get; set; }

    internal void Apply(IXLStyle style)
    {
        Font?.Apply(style.Font);
        Fill?.Apply(style.Fill);
        Border?.Apply(style.Border);
        Alignment?.Apply(style.Alignment);
        if (NumberFormatId is { } id) style.NumberFormat.NumberFormatId = id;
        if (NumberFormat is { } format) style.NumberFormat.Format = format;
    }
}

public sealed class ClosedXmlFontPatch
{
    public string? Name { get; set; }
    public double? Size { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public bool? Strikethrough { get; set; }
    public XLFontUnderlineValues? Underline { get; set; }
    [Description("HTML color, e.g. #FF0000.")]
    public string? Color { get; set; }

    internal void Apply(IXLFont font)
    {
        if (Name is { } name) font.FontName = name;
        if (Size is { } size) font.FontSize = size;
        if (Bold is { } bold) font.Bold = bold;
        if (Italic is { } italic) font.Italic = italic;
        if (Strikethrough is { } strike) font.Strikethrough = strike;
        if (Underline is { } underline) font.Underline = underline;
        if (Color is { } color) font.FontColor = XLColor.FromHtml(color);
    }
}

public sealed class ClosedXmlFillPatch
{
    public XLFillPatternValues? Pattern { get; set; }
    [Description("HTML background color, e.g. #FFFF00.")]
    public string? BackgroundColor { get; set; }
    [Description("HTML pattern color, e.g. #000000.")]
    public string? PatternColor { get; set; }

    internal void Apply(IXLFill fill)
    {
        if (BackgroundColor is { } background) fill.BackgroundColor = XLColor.FromHtml(background);
        if (PatternColor is { } color) fill.PatternColor = XLColor.FromHtml(color);
        if (Pattern is { } pattern) fill.PatternType = pattern;
    }
}

public sealed class ClosedXmlBorderPatch
{
    public XLBorderStyleValues? Top { get; set; }
    public XLBorderStyleValues? Bottom { get; set; }
    public XLBorderStyleValues? Left { get; set; }
    public XLBorderStyleValues? Right { get; set; }
    [Description("HTML color applied to all four border sides.")]
    public string? Color { get; set; }

    internal void Apply(IXLBorder border)
    {
        if (Top is { } top) border.TopBorder = top;
        if (Bottom is { } bottom) border.BottomBorder = bottom;
        if (Left is { } left) border.LeftBorder = left;
        if (Right is { } right) border.RightBorder = right;
        if (Color is { } color)
        {
            var nativeColor = XLColor.FromHtml(color);
            border.TopBorderColor = nativeColor;
            border.BottomBorderColor = nativeColor;
            border.LeftBorderColor = nativeColor;
            border.RightBorderColor = nativeColor;
        }
    }
}

public sealed class ClosedXmlAlignmentPatch
{
    public XLAlignmentHorizontalValues? Horizontal { get; set; }
    public XLAlignmentVerticalValues? Vertical { get; set; }
    public bool? WrapText { get; set; }
    public bool? ShrinkToFit { get; set; }
    public int? TextRotation { get; set; }
    public int? Indent { get; set; }

    internal void Apply(IXLAlignment alignment)
    {
        if (Horizontal is { } horizontal) alignment.Horizontal = horizontal;
        if (Vertical is { } vertical) alignment.Vertical = vertical;
        if (WrapText is { } wrap) alignment.WrapText = wrap;
        if (ShrinkToFit is { } shrink) alignment.ShrinkToFit = shrink;
        if (TextRotation is { } rotation) alignment.TextRotation = rotation;
        if (Indent is { } indent) alignment.Indent = indent;
    }
}

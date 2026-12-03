using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.OpenXml.Excel;
using Streaik.Mcp.Servers.OpenXml.PowerPoint;
using Streaik.Mcp.Servers.OpenXml.Word;

namespace Streaik.Mcp.Servers.OpenXml;

internal static class OpenXmlTools
{
    internal static McpServerPrimitiveCollection<McpServerTool>? Create(string id, IList<Icon>? icons)
    {
        var type = id switch
        {
            "openxml-excel" => typeof(ExcelPlugin),
            "openxml-word" => typeof(WordPlugin),
            "openxml-powerpoint" => typeof(PowerPointPlugin),
            _ => null,
        };
        if (type is null) return null;

        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        // AI Happy used SDK discovery over all declared public methods of these static plugins.
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            var tool = McpServerTool.Create(method);
            if (tool.ProtocolTool.Icons is not { Count: > 0 }) tool.ProtocolTool.Icons = icons;
            // These two tools handle elicitation after resolving their exact deletion targets.
            if (tool.ProtocolTool.Annotations?.ReadOnlyHint == false &&
                tool.ProtocolTool.Name is not ("openxml_excel_import_csv" or "openxml_powerpoint_remove_slide"))
                tool = new OpenXmlWriteReview(tool);
            collection.Add(tool);
        }
        return collection;
    }
}

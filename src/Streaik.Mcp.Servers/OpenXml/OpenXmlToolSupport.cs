using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.MicrosoftGraph;

namespace Streaik.Mcp.Servers.OpenXml;

internal static class OpenXmlToolSupport
{
    private static readonly JsonSerializerOptions EmbeddedJson = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static async Task<CallToolResult> WithExceptionCheck(Func<Task<CallToolResult>> execute)
    {
        try { return await execute(); }
        catch (InputRequiredException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (McpException) { throw; }
        catch (Exception ex) when (ex is GraphToolException or DelegatedFileException or ToolElicitationException or
            ValidationException or ArgumentException or InvalidOperationException or InvalidDataException or FormatException or NotSupportedException)
        { return Error(ex.Message); }
        catch (Exception) { return Error("The OpenXML operation could not complete. Check the file format and the signed-in user's access."); }
    }

    internal static CallToolResult Error(string text) => new() { IsError = true, Content = [new TextContentBlock { Text = text }] };

    internal static async Task<CallToolResult> WithOfficeFiles(this RequestContext<CallToolRequestParams> request,
        CancellationToken ct, Func<OpenXmlFiles, Task<CallToolResult>> execute)
    {
        var files = request.Services!.GetRequiredService<DelegatedFiles>();
        var token = await request.Services!.GetRequiredService<GraphToolSession>().GetTokenAsync(ct);
        return await execute(new(files, token));
    }

    internal static async Task<(string MimeType, BinaryData Contents)> ReadOfficeInputAsync(
        this RequestContext<CallToolRequestParams> request, string url, CancellationToken ct)
    {
        var file = await request.Services!.GetRequiredService<SkillFileDownloads>()
            .ReadFileAsync(url, "input", DelegatedFiles.OfficeFileLimit, ct);
        return (file.Mime, new BinaryData(file.Bytes));
    }

    internal static EmbeddedResourceBlock ToOfficeJsonBlock<T>(this T value, string uri) => new()
    {
        Resource = new TextResourceContents { Uri = uri, MimeType = "application/json", Text = JsonSerializer.Serialize(value, EmbeddedJson) },
    };
}

internal sealed class OpenXmlFiles(DelegatedFiles files, string token)
{
    internal Task<(string Name, string Mime, byte[] Bytes)> ReadDriveFileAsync(string url, CancellationToken ct) =>
        files.ReadOutlookFileAsync(url, DelegatedFiles.OfficeFileLimit, token, ct);

    internal async Task<(OfficeWriteTarget Item, BinaryData Contents)> DownloadOfficeDocumentAsync(string url, CancellationToken ct)
    {
        var target = await files.ResolveOfficeTargetAsync(url, token, ct);
        var contents = await files.ReadOfficeContentAsync(target, token, ct);
        return (target, new BinaryData(contents));
    }

    internal Task<ResourceLinkBlock> UploadOfficeDocumentAsync(OfficeWriteTarget target, BinaryData data, CancellationToken ct) =>
        files.UpdateOfficeFileAsync(target, data, token, ct);

    internal Task<ResourceLinkBlock> Upload(string name, BinaryData data, CancellationToken ct) => files.SaveOfficeFileAsync(name,
        Path.GetExtension(name) switch
        {
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".csv" => "text/csv",
            _ => "application/octet-stream",
        }, data, token, ct);
}

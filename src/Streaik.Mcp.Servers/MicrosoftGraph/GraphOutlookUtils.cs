using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphOutlookUtils
{
    private const string MessageMime = "message/rfc822";
    private const string BinaryMime = "application/octet-stream";
    private const int MaxFileBytes = 64 * 1024 * 1024;

    [Description("Save an Outlook e-mail as an .eml file and save its file attachments as separate files into a SharePoint or OneDrive folder. Supports the current user's mailbox, or a delegated/shared mailbox when userId is provided.")]
    [McpServerTool(Title = "Save Outlook e-mail and attachments to SharePoint/OneDrive folder",
        Name = "graph_outlook_save_message_to_sharepoint_folder", Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphOutlook_SaveMessageToSharePointFolder(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The Outlook message ID to save.")][Required] string messageId,
        [Description("Destination SharePoint or OneDrive folder URL where the .eml file and attachment files should be uploaded.")][Required] string destinationFolderUrl,
        [Description("Optional delegated/shared mailbox user ID or SMTP address. Leave empty to use the current user's mailbox.")] string? userId = null,
        [Description("Optional output base filename for the saved e-mail. '.eml' is appended when omitted. Attachment files keep their original names.")] string? filename = null,
        [Description("When true, only attachment files are saved and the .eml message file is skipped.")] bool saveAttachmentsOnly = false,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(async () =>
    {
        var input = requestContext.Elicit(new SaveMessageInput
        {
            MessageId = messageId, DestinationFolderUrl = destinationFolderUrl, UserId = userId,
            Filename = filename, SaveAttachmentsOnly = saveAttachmentsOnly,
        }, cancellationToken, preserveOmittedValues: true);

        var id = GraphToolSupport.ValidateId(input.MessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DestinationFolderUrl);
        var mailbox = string.IsNullOrWhiteSpace(input.UserId) ? null : GraphToolSupport.ValidateId(input.UserId.Trim());
        var mailboxPath = mailbox is null ? "me" : $"users/{Uri.EscapeDataString(mailbox)}";
        var path = $"/beta/{mailboxPath}/messages/{Uri.EscapeDataString(id)}";
        var services = requestContext.Services!;
        var session = services.GetRequiredService<GraphToolSession>();
        var http = await session.GetHttpAsync(cancellationToken);
        var token = await session.GetTokenAsync(cancellationToken);
        var files = services.GetRequiredService<DelegatedFiles>();
        var message = await ReadJsonAsync(http, path + "?$select=id,subject,from,receivedDateTime,sentDateTime,hasAttachments", cancellationToken);
        var subject = GetString(message, "subject");
        var links = new List<ContentBlock>();
        var savedAttachments = new List<SavedFile>();
        var skippedAttachments = new List<SkippedAttachment>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (string DriveId, string ItemId)? folder = null;

        SavedFile? savedMail = null;
        if (!input.SaveAttachmentsOnly)
        {
            var timestamp = ReadDate(message, "receivedDateTime") ?? ReadDate(message, "sentDateTime") ?? DateTimeOffset.UtcNow;
            var name = string.IsNullOrWhiteSpace(input.Filename)
                ? SanitizeName($"{timestamp:yyyyMMdd_HHmmss}_{(string.IsNullOrWhiteSpace(subject) ? "Outlook message" : subject)}")
                : SanitizeName(input.Filename);
            if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)) name += ".eml";
            usedNames.Add(name);
            var bytes = (await ReadBytesAsync(http, path + "/$value", MaxFileBytes, cancellationToken))!;
            savedMail = await UploadAsync(name, MessageMime, bytes, "mail");
        }

        var attachmentsPath = path + "/attachments";
        string? page = attachmentsPath + "?$top=999&$select=id,name,contentType,size,isInline";
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (page is not null)
        {
            if (!visited.Add(page) || visited.Count > 100)
                throw new GraphToolException("Microsoft Graph returned too many or repeated attachment pages.");
            var listing = await ReadJsonAsync(http, page, cancellationToken);
            if (!listing.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                throw new GraphToolException("Microsoft Graph returned an invalid Outlook attachment list.");
            foreach (var item in values.EnumerateArray())
            {
                var type = GetString(item, "@odata.type") ?? "";
                var attachmentId = GetString(item, "id");
                var name = GetString(item, "name") ?? "attachment.bin";
                if (!type.EndsWith("fileAttachment", StringComparison.OrdinalIgnoreCase))
                {
                    skippedAttachments.Add(new(attachmentId, name, type, "Only Microsoft Graph fileAttachment payloads are currently saved as separate files."));
                    continue;
                }

                var bytes = string.IsNullOrWhiteSpace(attachmentId) ? null : await ReadBytesAsync(http,
                    $"{attachmentsPath}/{Uri.EscapeDataString(GraphToolSupport.ValidateId(attachmentId))}/$value",
                    MaxFileBytes, cancellationToken, skipMissing: true);
                if (bytes is not { Length: > 0 })
                {
                    skippedAttachments.Add(new(attachmentId, name, type, "The file attachment did not include downloadable content."));
                    continue;
                }

                var inline = item.TryGetProperty("isInline", out var flag) && flag.ValueKind == JsonValueKind.True;
                savedAttachments.Add(await UploadAsync(UniqueName(SanitizeName(name, "attachment.bin"), usedNames),
                    GetString(item, "contentType") ?? BinaryMime, bytes, inline ? "inline-file-attachment" : "file-attachment", attachmentId, name));
            }

            page = GetString(listing, "@odata.nextLink") is { Length: > 0 } next
                ? GraphContinuation.Validate(next, new Uri(new Uri(MicrosoftGraphTools.Origin), attachmentsPath).AbsolutePath) : null;
        }

        return new CallToolResult
        {
            Content = links.Count > 0 ? links : [new TextContentBlock { Text = "No mail file or file attachments were uploaded." }],
            StructuredContent = JsonSerializer.SerializeToElement(new
            {
                mailbox = mailbox ?? "me", messageId = id, destinationFolderUrl = input.DestinationFolderUrl,
                input.SaveAttachmentsOnly, subject, savedMail, savedAttachments, skippedAttachments,
                uploadedFileCount = links.Count,
            }, JsonSerializerOptions.Web),
        };

        async Task<SavedFile> UploadAsync(string name, string mime, byte[] bytes, string kind, string? sourceId = null, string? sourceName = null)
        {
            folder ??= await files.ResolveOutlookDestinationAsync(input.DestinationFolderUrl, token, cancellationToken);
            var link = await files.SaveOutlookFileAsync(folder.Value, name, mime, bytes, token, cancellationToken);
            links.Add(link);
            return new(link.Name, link.Uri, link.MimeType ?? mime, link.Size, kind, sourceId, sourceName);
        }
    });

    private static async Task<JsonElement> ReadJsonAsync(HttpClient http, string uri, CancellationToken ct)
    {
        using var document = JsonDocument.Parse((await ReadBytesAsync(http, uri, 8 * 1024 * 1024, ct))!);
        return document.RootElement.Clone();
    }

    private static async Task<byte[]?> ReadBytesAsync(HttpClient http, string uri, int maxBytes, CancellationToken ct, bool skipMissing = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var url = uri.StartsWith('/') ? MicrosoftGraphTools.Origin + uri : uri;
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (skipMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) return null;
            response.EnsureSuccessStatusCode();
            return await ImageInputs.ReadBoundedAsync(response.Content, maxBytes, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GraphToolException("Microsoft Graph did not respond before the Outlook download timed out.");
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? ReadDate(JsonElement element, string name) =>
        DateTimeOffset.TryParse(GetString(element, name), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string SanitizeName(string name, string fallback = "outlook-message")
    {
        const string invalid = "/\\:\"<>|?*";
        var clean = string.Join(' ', new string(name.Select(c => char.IsControl(c) || invalid.Contains(c) ? '_' : c).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        if (clean.Length > 180) clean = clean[..180].TrimEnd(' ', '.');
        return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var candidate = name;
        for (var i = 2; !used.Add(candidate); i++) candidate = $"{stem}_{i}{extension}";
        return candidate;
    }

    private sealed record SavedFile(string Name, string Uri, string MimeType, long? Size, string Kind, string? SourceAttachmentId, string? SourceAttachmentName);
    private sealed record SkippedAttachment(string? Id, string Name, string ODataType, string Reason);

    [Description("Review the Outlook message and the SharePoint or OneDrive folder that will receive the files.")]
    public sealed class SaveMessageInput
    {
        [Required, JsonPropertyName("messageId")] public string MessageId { get; set; } = default!;
        [Required, JsonPropertyName("destinationFolderUrl")] public string DestinationFolderUrl { get; set; } = default!;
        [JsonPropertyName("userId")] public string? UserId { get; set; }
        [JsonPropertyName("filename")] public string? Filename { get; set; }
        [JsonPropertyName("saveAttachmentsOnly")] public bool SaveAttachmentsOnly { get; set; }
    }
}

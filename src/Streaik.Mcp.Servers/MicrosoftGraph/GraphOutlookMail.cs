using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphOutlookMail
{
    [Description("Add a single category to an existing email message in Outlook (without removing existing ones).")]
    [McpServerTool(
        Title = "Add Category to Email",
        Destructive = false,
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphMail_AddCategory(
        [Description("The unique message ID of the email.")] string messageId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The category name to add. Must match an existing Outlook category name.")] string? category = null,
        CancellationToken cancellationToken = default)
        => await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = requestContext.Elicit(
                new GraphMailSingleCategoryInput
                {
                    Category = category ?? string.Empty
                });

            if (string.IsNullOrWhiteSpace(typed?.Category))
                throw new ArgumentException("Category name cannot be empty.", nameof(category));

            // Step 1: Get current categories for the message
            var message = await client.Me.Messages[messageId]
                .GetAsync(requestConfiguration =>
                {
                    requestConfiguration.QueryParameters.Select = ["categories"];
                }, cancellationToken);

            var current = message?.Categories?.ToList() ?? [];

            // Step 2: Append new category if not already present
            if (!current.Contains(typed.Category, StringComparer.OrdinalIgnoreCase))
            {
                current.Add(typed.Category);

                await client.Me.Messages[messageId]
                    .PatchAsync(new Message
                    {
                        Categories = current
                    }, cancellationToken: cancellationToken);
            }

            return new
            {
                MessageId = messageId,
                Added = typed.Category,
                CurrentCategories = current,
                Status = current.Contains(typed.Category, StringComparer.OrdinalIgnoreCase)
                    ? "Category added successfully."
                    : "Category already existed."
            };
        })));

    [Description("Please provide the category name to add to the email.")]
    public class GraphMailSingleCategoryInput
    {
        [JsonPropertyName("category")]
        [Required]
        [Description("The single category name to add.")]
        public string Category { get; set; } = default!;
    }

    [Description("Move a single Outlook email message to another mail folder in the current user's mailbox. Offers a confirmation preview when the client supports form elicitation.")]
    [McpServerTool(
        Title = "Move Outlook e-mail to folder",
        Name = "graph_outlook_mail_move_to_folder",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOutlookMail_MoveToFolder(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The unique message ID of the email to move.")][Required] string messageId,
        [Description("The destination mail folder ID. Use Microsoft Graph mailFolder IDs, or a well-known folder name such as inbox, archive, deleteditems, junkemail, or sentitems.")][Required] string destinationFolderId,
        [Description("Optional expected destination folder display name. When supplied, it is validated against the resolved folder.")] string? destinationFolderDisplayName = null,
        CancellationToken cancellationToken = default)
        => await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var destination = await ResolveCurrentUserMailFolderAsync(client, destinationFolderId, destinationFolderDisplayName, cancellationToken);
            var message = await client.Me.Messages[messageId].GetAsync(requestConfiguration =>
            {
                requestConfiguration.QueryParameters.Select = MailMoveMessageSelect;
            }, cancellationToken) ?? throw new ValidationException($"Message '{messageId}' was not found.");

            var confirmation = new GraphMailMoveConfirmationInput
            {
                Mailbox = "me",
                MessageCount = 1,
                DestinationFolderId = destination.Id,
                DestinationFolderDisplayName = destination.DisplayName,
                Preview = FormatMovePreview([message])
            };

            requestContext.Elicit(confirmation, cancellationToken, destination.Id);

            await requestContext.Server.SendProgressNotificationAsync(
                requestContext,
                progressCounter: 0,
                message: $"Moving 1 message to '{destination.DisplayName}'...",
                total: 1,
                cancellationToken: cancellationToken);

            var moved = await ChangeFolderAsync(client, messageId, destination.Id!, move: true, cancellationToken);

            await requestContext.Server.SendProgressNotificationAsync(
                requestContext,
                progressCounter: 1,
                message: $"Moved message '{message.Subject}'.",
                total: 1,
                cancellationToken: cancellationToken);

            return new GraphMailMoveResult
            {
                Mailbox = "me",
                DestinationFolderId = destination.Id,
                DestinationFolderDisplayName = destination.DisplayName,
                Requested = 1,
                Attempted = 1,
                Moved = 1,
                Failed = 0,
                Messages =
                [
                    new GraphMailMoveItemResult
                    {
                        OriginalMessageId = messageId,
                        MovedMessageId = moved?.Id,
                        Subject = message.Subject,
                        From = message.From?.EmailAddress?.Address,
                        ReceivedDateTime = message.ReceivedDateTime,
                        Status = "Moved"
                    }
                ]
            };
        })));

    [Description("Filter e-mails in Outlook using Microsoft Graph OData filter. Exact matching on fields like receivedDateTime, sender, subject. Use for deterministic filtering (dates, sender, flags).")]
    [McpServerTool(
        Title = "Filter e-mails in Outlook (exact)",
        Name = "graph_outlook_mail_filter",
        OpenWorld = true,
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(MessageCollectionResponse),
        ReadOnly = true)]
    public static async Task<CallToolResult?> GraphOutlookMail_Filter(
         RequestContext<CallToolRequestParams> requestContext,
         [Description("OData filter, e.g. receivedDateTime ge 2026-03-31T00:00:00Z and from/emailAddress/address eq 'user@company.com'")]
    string filter,
         [Description("Maximum number of results to return. Defaults to 10.")]
    int? top = 10,
         CancellationToken cancellationToken = default) =>
         await GraphToolSupport.WithExceptionCheck(async () =>
         await requestContext.WithOboGraphClient(async client =>
         await requestContext.WithStructuredContent(async () =>
         await client.Me.Messages
             .GetAsync(opt =>
             {
                 opt.QueryParameters.Filter = filter;
                 opt.QueryParameters.Top = top ?? 10;
                 opt.QueryParameters.Orderby = ["receivedDateTime DESC"];
                 opt.QueryParameters.Select =
                 [
                     "id",
                    "subject",
                    "from",
                    "bodyPreview",
                    "receivedDateTime",
                    "isRead",
                    "webLink"
                 ];
             }, cancellationToken))));


    [Description("Search e-mails in Outlook using Microsoft Graph search. Fuzzy full-text search across subject, body, sender. Use for keyword queries, not exact date filtering.")]
    [McpServerTool(
        Title = "Search e-mails in Outlook (text search)",
        Name = "graph_outlook_mail_search",
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(MessageCollectionResponse),
        Destructive = false,
        ReadOnly = true)]
    public static async Task<CallToolResult?> GraphOutlookMail_Search(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Search query, e.g. 'subject:AI from:sender@company.com hasAttachment:true'")] string query,
        [Description("Maximum number of results to return. Defaults to 10.")] int? top = 10,
        CancellationToken cancellationToken = default) =>
         await GraphToolSupport.WithExceptionCheck(async () =>
         await requestContext.WithOboGraphClient(async client =>
         await requestContext.WithStructuredContent(async () =>
         await client.Me.Messages
                 .GetAsync(opt =>
                 {
                     opt.QueryParameters.Search = $"\"{query}\"";
                     opt.QueryParameters.Top = top ?? 10;
                     opt.QueryParameters.Select = ["id", "subject", "from", "bodyPreview", "receivedDateTime", "isRead", "webLink"];
                 }, cancellationToken))));

    [Description("Set or update the follow-up flag for a mail message in Outlook.")]
    [McpServerTool(Title = "Flag mail for follow-up in Outlook",
        Idempotent = true,
        Destructive = false,
        OpenWorld = true)]
    public static async Task<CallToolResult?> GraphOutlookMail_FlagMail(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the message to flag.")][Required] string messageId,
        [Description("Flag status. Use Flagged, Complete, or NotFlagged. Defaults to Flagged.")]
            FlagStatusEnum? flagStatus = FlagStatusEnum.Flagged,
        [Description("Start date/time for the flag in ISO format (optional).")] string? startDateTime = null,
        [Description("Due date/time for the flag in ISO format (optional).")] string? dueDateTime = null,
        CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var (typed, notAccepted, result) = await requestContext.TryElicit(
            new GraphFlagMail
            {
                FlagStatus = flagStatus ?? FlagStatusEnum.Flagged,
                StartDateTime = startDateTime != null ? DateTimeOffset.Parse(startDateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null,
                DueDateTime = dueDateTime != null ? DateTimeOffset.Parse(dueDateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null,
            },
            cancellationToken
        );

        var flag = new FollowupFlag
        {
            FlagStatus = typed?.FlagStatus switch
            {
                FlagStatusEnum.Flagged => FollowupFlagStatus.Flagged,
                FlagStatusEnum.Complete => FollowupFlagStatus.Complete,
                _ => FollowupFlagStatus.NotFlagged
            }
        };

        if (typed?.StartDateTime is { } start) flag.StartDateTime = start.ToDateTimeTimeZone();
        if (typed?.DueDateTime is { } due) flag.DueDateTime = due.ToDateTimeTimeZone();

        var updatedMessage = new Message
        {
            Flag = flag
        };

        await client.Me.Messages[messageId].PatchAsync(updatedMessage, cancellationToken: cancellationToken);

        return typed;
    })));

    public enum FlagStatusEnum
    {
        [Description("Not flagged")]
        NotFlagged,
        [Description("Flagged (for follow-up)")]
        Flagged,
        [Description("Complete")]
        Complete
    }

    [Description("Please fill in the mail flagging details")]
    public class GraphFlagMail
    {
        [JsonPropertyName("flagStatus")]
        [Required]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [Description("Flag status. Use Flagged, Complete, or NotFlagged. Defaults to Flagged.")]
        public FlagStatusEnum FlagStatus { get; set; } = FlagStatusEnum.Flagged;

        [JsonPropertyName("startDateTime")]
        [Description("Start date/time for the flag in ISO format (optional).")]
        public DateTimeOffset? StartDateTime { get; set; }

        [JsonPropertyName("dueDateTime")]
        [Description("Due date/time for the flag in ISO format (optional).")]
        public DateTimeOffset? DueDateTime { get; set; }

    }


    [Description("Reply to an e-mail message in Outlook.")]
    [McpServerTool(Title = "Reply to e-mail via Outlook")]
    public static async Task<CallToolResult?> GraphOutlookMail_Reply(
       RequestContext<CallToolRequestParams> requestContext,
       [Description("ID of the message to reply to.")][Required] string messageId,
       [Description("Reply type: Reply or ReplyAll. Defaults to Reply.")] ReplyTypeEnum? replyType = ReplyTypeEnum.Reply,
       [Description("Content of the reply message.")] string? content = null,
       CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
    {
        var (typed, notAccepted, result) = await requestContext.TryElicit(
            new GraphReplyMail
            {
                Comment = content ?? string.Empty,
                ReplyType = replyType ?? ReplyTypeEnum.Reply,
            },
            cancellationToken
        );

        if (typed?.ReplyType == ReplyTypeEnum.ReplyAll)
        {
            await client.Me.Messages[messageId].ReplyAll.PostAsync(
                new Microsoft.Graph.Beta.Me.Messages.Item.ReplyAll.ReplyAllPostRequestBody { Comment = typed.Comment },
                cancellationToken: cancellationToken);
        }
        else
        {
            await client.Me.Messages[messageId].Reply.PostAsync(
                new Microsoft.Graph.Beta.Me.Messages.Item.Reply.ReplyPostRequestBody { Comment = typed?.Comment },
                cancellationToken: cancellationToken);
        }

        return typed.ToJsonContentBlock($"https://graph.microsoft.com/beta/me/messages/{messageId}/reply")
             .ToCallToolResult();
    }));

    public enum ReplyTypeEnum
    {
        Reply,
        ReplyAll
    }

    [Description("Please fill in the reply details")]
    public class GraphReplyMail
    {
        [JsonPropertyName("replyType")]
        [Required]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [Description("Reply type: Reply or ReplyAll. Defaults to Reply.")]
        public ReplyTypeEnum ReplyType { get; set; } = ReplyTypeEnum.Reply;

        [JsonPropertyName("comment")]
        [Required]
        [MaxLength(int.MaxValue)]
        [Description("Reply content")]
        public string Comment { get; set; } = string.Empty;
    }

    [Description("Create an unsent reply or reply-all draft for an Outlook message in the signed-in user's mailbox.")]
    [McpServerTool(Title = "Create Outlook reply draft", Name = "graph_outlook_mail_create_reply_draft",
        UseStructuredContent = true, OutputSchemaType = typeof(Message), Destructive = false, OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOutlookMail_CreateReplyDraft(
        [Description("ID of the message to reply to.")][Required] string messageId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Reply to the sender or all recipients. Defaults to Reply.")] ReplyTypeEnum replyType = ReplyTypeEnum.Reply,
        [Description("Optional plain-text comment above the original message. Leave empty to edit the draft later.")] string? comment = null,
        CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            var (input, rejected, _) = await requestContext.TryElicit(
                new GraphReplyDraftInput { ReplyType = replyType, Comment = comment }, cancellationToken);

            if (!Enum.IsDefined(input.ReplyType))
                throw new ValidationException("Reply type must be Reply or ReplyAll.");

            return input.ReplyType == ReplyTypeEnum.ReplyAll
                ? await client.Me.Messages[messageId].CreateReplyAll.PostAsync(
                    new Microsoft.Graph.Beta.Me.Messages.Item.CreateReplyAll.CreateReplyAllPostRequestBody
                    { Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment }, cancellationToken: cancellationToken)
                : await client.Me.Messages[messageId].CreateReply.PostAsync(
                    new Microsoft.Graph.Beta.Me.Messages.Item.CreateReply.CreateReplyPostRequestBody
                    { Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment }, cancellationToken: cancellationToken);
        })));

    [Description("Create an unsent forward draft for an Outlook message in the signed-in user's mailbox.")]
    [McpServerTool(Title = "Create Outlook forward draft", Name = "graph_outlook_mail_create_forward_draft",
        UseStructuredContent = true, OutputSchemaType = typeof(Message), Destructive = false, OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOutlookMail_CreateForwardDraft(
        [Description("ID of the message to forward.")][Required] string messageId,
        [Description("Comma-separated To recipient e-mail addresses.")][Required] string toRecipients,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional plain-text comment above the forwarded message. Leave empty to edit the draft later.")] string? comment = null,
        CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            var input = requestContext.Elicit(
                new GraphForwardDraftInput { ToRecipients = toRecipients, Comment = comment });

            return await client.Me.Messages[messageId].CreateForward.PostAsync(
                new Microsoft.Graph.Beta.Me.Messages.Item.CreateForward.CreateForwardPostRequestBody
                {
                    Message = new Message { ToRecipients = ParseDraftRecipients(input.ToRecipients) },
                    Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment
                }, cancellationToken: cancellationToken);
        })));

    internal static List<Recipient> ParseDraftRecipients(string? addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses))
            throw new ValidationException("At least one To recipient is required for a forward draft.");

        var values = addresses.Split(',', StringSplitOptions.TrimEntries);
        if (values.Any(value => !new EmailAddressAttribute().IsValid(value)))
            throw new ValidationException("Each To recipient must be a valid e-mail address.");

        return [.. values.Select(value => value.ToRecipient())];
    }

    [Description("Review the reply draft details before creating it. The draft is not sent.")]
    public sealed class GraphReplyDraftInput
    {
        [JsonPropertyName("replyType")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [Description("Reply or ReplyAll.")]
        public ReplyTypeEnum ReplyType { get; set; } = ReplyTypeEnum.Reply;

        [JsonPropertyName("comment")]
        [MaxLength(int.MaxValue)]
        [Description("Optional plain-text comment for the reply draft.")]
        public string? Comment { get; set; }
    }

    [Description("Review the forward draft details before creating it. The draft is not sent.")]
    public sealed class GraphForwardDraftInput
    {
        [Required]
        [JsonPropertyName("toRecipients")]
        [Description("Comma-separated To recipient e-mail addresses.")]
        public string ToRecipients { get; set; } = string.Empty;

        [JsonPropertyName("comment")]
        [MaxLength(int.MaxValue)]
        [Description("Optional plain-text comment for the forward draft.")]
        public string? Comment { get; set; }
    }

    [Description("Send an e-mail message through Outlook from the current users' mailbox.")]
    [McpServerTool(Title = "Send e-mail via Outlook", Destructive = true)]
    public static async Task<CallToolResult?> GraphOutlookMail_SendMail(
     IServiceProvider serviceProvider,
     RequestContext<CallToolRequestParams> requestContext,
     [Description("E-mail addresses of the recipients. Use a comma separated list for multiple recipients.")] string? toRecipients = null,
     [Description("E-mail addresses for CC (carbon copy). Use a comma separated list for multiple recipients.")] string? ccRecipients = null,
     [Description("Subject of the e-mail message.")] string? subject = null,
     [Description("Body of the e-mail message.")] string? body = null,
     [Description("Type of the message body (html or text).")] BodyType? bodyType = null,
     [Description("Importance.")] Importance? importance = null,
     [Description("Optional URL to an HTML file containing the user's e-mail signature. Supports protected SharePoint/OneDrive links and will be appended to the body.")] string? emailSignatureUrl = null,
     CancellationToken cancellationToken = default) =>
        await GraphToolSupport.WithExceptionCheck(async () =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(
            new GraphSendMail
            {
                ToRecipients = toRecipients ?? string.Empty,
                CcRecipients = ccRecipients,
                Subject = subject,
                Body = body,
                Importance = importance,
                BodyType = bodyType ?? BodyType.Text,
                EmailSignatureUrl = emailSignatureUrl is null ?
                    null : new Uri(emailSignatureUrl)
            }

        );

        var resolvedBody = await BuildBodyWithOptionalSignatureAsync(
            serviceProvider,
            requestContext,
            typed?.Body,
            typed?.BodyType,
            typed?.EmailSignatureUrl,
            cancellationToken);

        Message newMessage = new()
        {
            Subject = typed?.Subject,
            Importance = typed?.Importance,
            Body = new ItemBody
            {
                ContentType = typed?.BodyType,
                Content = resolvedBody
            },
            ToRecipients = typed?.ToRecipients.Split(",").Select(a => a.ToRecipient()).ToList(),
            CcRecipients = typed?.CcRecipients?.Split(",", StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.ToRecipient())
                .ToList() ?? []
        };

        Microsoft.Graph.Beta.Me.SendMail.SendMailPostRequestBody sendMailPostRequestBody =
            new()
            {
                Message = newMessage,
                SaveToSentItems = true
            };

        await client.Me.SendMail.PostAsync(sendMailPostRequestBody, cancellationToken: cancellationToken);

        return sendMailPostRequestBody;
    })));

    [Description("Create a draft e-mail message in the current user's Outlook mailbox.")]
    [McpServerTool(Title = "Create draft e-mail in Outlook",
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Message),
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphOutlookMail_CreateDraft(
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("E-mail addresses of the recipients. Use a comma separated list for multiple recipients.")] string? toRecipients = null,
        [Description("E-mail addresses for CC (carbon copy). Use a comma separated list for multiple recipients.")] string? ccRecipients = null,
        [Description("Subject of the draft e-mail message.")] string? subject = null,
        [Description("Body of the draft e-mail message.")] string? body = null,
        [Description("Type of the message body (html or text).")] BodyType? bodyType = null,
        [Description("Optional URL to an HTML file containing the user's e-mail signature. Supports protected SharePoint/OneDrive links and will be appended to the draft body.")] string? emailSignatureUrl = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(
            new GraphCreateMailDraft
            {
                ToRecipients = toRecipients ?? string.Empty,
                CcRecipients = ccRecipients,
                Subject = subject,
                Body = body,
                BodyType = bodyType ?? BodyType.Text,
                EmailSignatureUrl = emailSignatureUrl is null ?
                    null : new Uri(emailSignatureUrl)
            });

        var resolvedBody = await BuildBodyWithOptionalSignatureAsync(
            serviceProvider,
            requestContext,
            typed?.Body,
            typed?.BodyType,
            typed?.EmailSignatureUrl,
            cancellationToken);

        var newMessage = new Message
        {
            Subject = typed?.Subject,
            Body = new ItemBody
            {
                ContentType = typed?.BodyType,
                Content = resolvedBody
            },
            ToRecipients = typed?.ToRecipients
                ?.Split(",", StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.ToRecipient())
                .ToList() ?? [],
            CcRecipients = typed?.CcRecipients
                ?.Split(",", StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.ToRecipient())
                .ToList() ?? []
        };

        return await client.Me.Messages.PostAsync(newMessage, cancellationToken: cancellationToken);
    }));

    internal static async Task<string?> BuildBodyWithOptionalSignatureAsync(
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> requestContext,
        string? body,
        BodyType? bodyType,
        Uri? emailSignatureUrl,
        CancellationToken cancellationToken = default)
    {
        if (emailSignatureUrl is null)
            return body;

        if ((bodyType ?? BodyType.Text) == BodyType.Text)
            throw new ValidationException("emailSignatureUrl can only be used when bodyType is html.");

        var signatureFile = await serviceProvider.GetRequiredService<GraphToolFiles>().ReadAsync(emailSignatureUrl.AbsoluteUri, GraphToolFiles.MaxSignatureBytes, cancellationToken);
        var signatureHtml = signatureFile.ReadHtml();

        if (string.IsNullOrWhiteSpace(signatureHtml))
            throw new ValidationException("emailSignatureUrl returned empty content.");

        return $"{body ?? string.Empty}{signatureHtml}";
    }

    internal static readonly string[] MailMoveMessageSelect =
    [
        "id",
        "subject",
        "from",
        "receivedDateTime",
        "isRead",
        "hasAttachments",
        "webLink",
        "bodyPreview"
    ];

    internal static async Task<Message?> ChangeFolderAsync(GraphServiceClient client, string messageId, string destinationId,
        bool move, CancellationToken ct, string? userId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationId);
        var action = move ? "move" : "copy";
        var id = Uri.EscapeDataString(GraphToolSupport.ValidateId(messageId));
        var mailbox = userId is null ? "me" : $"users/{Uri.EscapeDataString(GraphToolSupport.ValidateId(userId))}";
        // The beta SDK emits "DestinationId" for both actions; use the case in the REST contract.
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { destinationId }));
        var request = new RequestInformation
        {
            HttpMethod = Method.POST,
            URI = new Uri($"{MicrosoftGraphTools.Origin}/beta/{mailbox}/messages/{id}/{action}"),
        };
        request.SetStreamContent(body, "application/json");
        return await client.RequestAdapter.SendAsync(request, Message.CreateFromDiscriminatorValue, cancellationToken: ct);
    }

    internal static async Task<MailFolder> ResolveCurrentUserMailFolderAsync(
        GraphServiceClient client,
        string destinationFolderId,
        string? destinationFolderDisplayName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderId);

        var folder = await client.Me.MailFolders[NormalizeWellKnownFolderId(destinationFolderId)]
            .GetAsync(requestConfiguration =>
            {
                requestConfiguration.QueryParameters.Select = ["id", "displayName", "parentFolderId", "totalItemCount"];
            }, cancellationToken)
            ?? throw new ValidationException($"Destination mail folder '{destinationFolderId}' was not found.");

        ValidateDestinationFolderName(folder, destinationFolderDisplayName);
        return folder;
    }

    internal static string FormatMovePreview(IEnumerable<Message> messages)
        => string.Join(Environment.NewLine, messages.Select((message, index) =>
            $"{index + 1}. {message.Subject ?? "(no subject)"} | from: {message.From?.EmailAddress?.Address ?? "unknown"} | received: {message.ReceivedDateTime:O} | id: {message.Id}"));

    internal static void ValidateDestinationFolderName(MailFolder folder, string? destinationFolderDisplayName)
    {
        if (!string.IsNullOrWhiteSpace(destinationFolderDisplayName)
            && !string.Equals(folder.DisplayName, destinationFolderDisplayName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException($"Resolved destination folder name '{folder.DisplayName}' does not match expected name '{destinationFolderDisplayName}'.");
        }
    }

    internal static string NormalizeWellKnownFolderId(string folderId)
    {
        var trimmed = folderId.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "deleted items" => "deleteditems",
            "junk email" => "junkemail",
            "sent items" => "sentitems",
            "drafts" => "drafts",
            "inbox" => "inbox",
            "archive" => "archive",
            "deleteditems" => "deleteditems",
            "junkemail" => "junkemail",
            "sentitems" => "sentitems",
            _ => trimmed
        };
    }

    [Description("Confirm moving Outlook mail messages to a folder.")]
    public class GraphMailMoveConfirmationInput
    {
        [JsonPropertyName("mailbox")]
        [Description("Mailbox scope for the move operation.")]
        public string? Mailbox { get; set; }

        [JsonPropertyName("messageCount")]
        [Description("Number of messages that will be moved.")]
        public int MessageCount { get; set; }

        [JsonPropertyName("destinationFolderId")]
        [Description("Resolved destination folder ID.")]
        public string? DestinationFolderId { get; set; }

        [JsonPropertyName("destinationFolderDisplayName")]
        [Description("Resolved destination folder display name.")]
        public string? DestinationFolderDisplayName { get; set; }

        [JsonPropertyName("keywords")]
        public string? Keywords { get; set; }

        [JsonPropertyName("fromAddress")]
        public string? FromAddress { get; set; }

        [JsonPropertyName("subjectContains")]
        public string? SubjectContains { get; set; }

        [JsonPropertyName("receivedAfter")]
        public string? ReceivedAfter { get; set; }

        [JsonPropertyName("receivedBefore")]
        public string? ReceivedBefore { get; set; }

        [JsonPropertyName("unreadOnly")]
        public bool? UnreadOnly { get; set; }

        [JsonPropertyName("hasAttachments")]
        public bool? HasAttachments { get; set; }

        [JsonPropertyName("preview")]
        [Description("Preview of up to ten messages that will be moved.")]
        public string Preview { get; set; } = string.Empty;
    }

    public class GraphMailMoveResult
    {
        [JsonPropertyName("mailbox")]
        public string? Mailbox { get; set; }

        [JsonPropertyName("destinationFolderId")]
        public string? DestinationFolderId { get; set; }

        [JsonPropertyName("destinationFolderDisplayName")]
        public string? DestinationFolderDisplayName { get; set; }

        [JsonPropertyName("requested")]
        public int Requested { get; set; }

        [JsonPropertyName("attempted")]
        public int Attempted { get; set; }

        [JsonPropertyName("moved")]
        public int Moved { get; set; }

        [JsonPropertyName("failed")]
        public int Failed { get; set; }

        [JsonPropertyName("messages")]
        public IReadOnlyList<GraphMailMoveItemResult> Messages { get; set; } = [];
    }

    public class GraphMailMoveItemResult
    {
        [JsonPropertyName("originalMessageId")]
        public string? OriginalMessageId { get; set; }

        [JsonPropertyName("movedMessageId")]
        public string? MovedMessageId { get; set; }

        [JsonPropertyName("subject")]
        public string? Subject { get; set; }

        [JsonPropertyName("from")]
        public string? From { get; set; }

        [JsonPropertyName("receivedDateTime")]
        public DateTimeOffset? ReceivedDateTime { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    [Description("Please fill in the draft e-mail details")]
    public class GraphCreateMailDraft
    {
        [JsonPropertyName("toRecipients")]
        [Required]
        [Description("E-mail addresses of the recipients. Use a comma separated list for multiple recipients.")]
        public string ToRecipients { get; set; } = string.Empty;

        [JsonPropertyName("ccRecipients")]
        [Description("E-mail addresses for CC (carbon copy). Use a comma separated list for multiple recipients.")]
        public string? CcRecipients { get; set; }

        [JsonPropertyName("subject")]
        [Required]
        [Description("Subject of the draft e-mail message.")]
        public string? Subject { get; set; }

        [JsonPropertyName("body")]
        [Required]
        [MaxLength(int.MaxValue)]
        [Description("Body of the draft e-mail message.")]
        public string? Body { get; set; }

        [JsonPropertyName("bodyType")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [Description("Type of the message body (html or text).")]
        public BodyType? BodyType { get; set; }

        [JsonPropertyName("emailSignatureUrl")]
        [Description("Optional URL to an HTML file containing the user's e-mail signature. Supports protected SharePoint/OneDrive links and will be appended to the body.")]
        public Uri? EmailSignatureUrl { get; set; }
    }


    [Description("Please fill in the e-mail details")]
    public class GraphSendMail
    {
        [JsonPropertyName("toRecipients")]
        [Required]
        [Description("E-mail addresses of the recipients. Use a comma seperated list for multiple recipients.")]
        public string ToRecipients { get; set; } = string.Empty;

        [JsonPropertyName("ccRecipients")]
        [Description("E-mail addresses for CC (carbon copy). Use a comma separated list for multiple recipients.")]
        public string? CcRecipients { get; set; }

        [JsonPropertyName("subject")]
        [Required]
        [Description("Subject of the e-mail message.")]
        public string? Subject { get; set; }

        [JsonPropertyName("importance")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [Description("Importance.")]
        public Importance? Importance { get; set; }

        [JsonPropertyName("bodyType")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [Description("Type of the message body (html or text).")]
        public BodyType? BodyType { get; set; }

        [JsonPropertyName("body")]
        [Required]
        [MaxLength(int.MaxValue)]
        [Description("Body of the e-mail message.")]
        public string? Body { get; set; }

        [JsonPropertyName("emailSignatureUrl")]
        [Description("Optional URL to an HTML file containing the user's e-mail signature. Supports protected SharePoint/OneDrive links and will be appended to the body.")]
        public Uri? EmailSignatureUrl { get; set; }
    }
}

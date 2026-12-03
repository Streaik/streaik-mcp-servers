using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.Graph.Beta.Models;
using Microsoft.Kiota.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphOutlookDelegatedMail
{
    [Description("Add a single category to an existing delegated email message (without removing existing ones).")]
    [McpServerTool(
        Title = "Add category to delegated email",
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Message),
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphDelegatedMail_AddCategory(
        [Description("Delegated user ID or mailbox address.")] string userId,
        [Description("The unique message ID of the email.")] string messageId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The category name to add. Must match an existing Outlook category name.")] string category,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = requestContext.Elicit(
                new GraphOutlookMail.GraphMailSingleCategoryInput
                {
                    Category = category ?? string.Empty
                }, cancellationToken);

            if (string.IsNullOrWhiteSpace(typed?.Category))
                throw new ArgumentException("Category name cannot be empty.", nameof(category));

            var message = await client.Users[userId].Messages[messageId]
                .GetAsync(req => req.QueryParameters.Select = ["categories"], cancellationToken);

            var current = message?.Categories?.ToList() ?? [];

            if (!current.Contains(typed.Category, StringComparer.OrdinalIgnoreCase))
            {
                current.Add(typed.Category);

                return await client.Users[userId].Messages[messageId]
                    .PatchAsync(new Message { Categories = current }, cancellationToken: cancellationToken);
            }
            else
            {
                throw new ArgumentException("Category already added.", nameof(category));
            }
        }));


    [Description("Move a single email message in a delegated Outlook mailbox to another mail folder in that mailbox. Requires explicit confirmation.")]
    [McpServerTool(
        Title = "Move delegated Outlook e-mail to folder",
        Name = "graph_outlook_delegated_mail_move_to_folder",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphDelegatedMail_MoveToFolder(
        [Description("Delegated user ID or mailbox address.")][Required] string userId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The unique message ID of the delegated email to move.")][Required] string messageId,
        [Description("The destination mail folder ID in the delegated mailbox. Use Microsoft Graph mailFolder IDs, or a well-known folder name such as inbox, archive, deleteditems, junkemail, or sentitems.")][Required] string destinationFolderId,
        [Description("Optional expected destination folder display name. When supplied, it is validated against the resolved folder.")] string? destinationFolderDisplayName = null,
        CancellationToken cancellationToken = default)
        => await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var folderId = GraphToolSupport.ValidateId(GraphOutlookMail.NormalizeWellKnownFolderId(destinationFolderId));
            var destination = await client.Users[userId].MailFolders[folderId].GetAsync(config =>
                config.QueryParameters.Select = ["id", "displayName", "parentFolderId", "totalItemCount"], cancellationToken)
                ?? throw new ValidationException($"Destination mail folder '{destinationFolderId}' was not found.");
            GraphOutlookMail.ValidateDestinationFolderName(destination, destinationFolderDisplayName);
            if (string.IsNullOrWhiteSpace(destination.Id))
                throw new ValidationException("The destination mail folder did not have an ID.");

            var message = await client.Users[userId].Messages[messageId].GetAsync(requestConfiguration =>
            {
                requestConfiguration.QueryParameters.Select = GraphOutlookMail.MailMoveMessageSelect;
            }, cancellationToken) ?? throw new ValidationException($"Message '{messageId}' was not found in delegated mailbox '{userId}'.");

            if (string.IsNullOrWhiteSpace(message.Id))
                throw new ValidationException("The message did not have an ID.");

            // Review the resolved move, but never change either target from the form response.
            requestContext.Elicit(new GraphOutlookMail.GraphMailMoveConfirmationInput
            {
                Mailbox = userId,
                MessageCount = 1,
                DestinationFolderId = destination.Id,
                DestinationFolderDisplayName = destination.DisplayName,
                Preview = GraphOutlookMail.FormatMovePreview([message]),
            }, cancellationToken, targetId: $"{message.Id.Length}:{message.Id}{destination.Id}");

            var item = new GraphOutlookMail.GraphMailMoveItemResult
            {
                OriginalMessageId = message.Id,
                Subject = message.Subject,
                From = message.From?.EmailAddress?.Address,
                ReceivedDateTime = message.ReceivedDateTime,
            };
            try
            {
                var moved = await GraphOutlookMail.ChangeFolderAsync(client, message.Id, destination.Id, move: true, cancellationToken, userId);
                item.MovedMessageId = moved?.Id;
                item.Status = "Moved";
            }
            catch (ApiException error)
            {
                item.Status = "Failed";
                item.Error = GraphToolSupport.GraphFailure(error.ResponseStatusCode);
            }

            var count = item.Status == "Moved" ? 1 : 0;
            await requestContext.Server.SendProgressNotificationAsync(requestContext, 1,
                $"Moved {count}/1 delegated message(s) to '{destination.DisplayName}'.", 1, cancellationToken);
            return new GraphOutlookMail.GraphMailMoveResult
            {
                Mailbox = userId,
                DestinationFolderId = destination.Id,
                DestinationFolderDisplayName = destination.DisplayName,
                Requested = 1,
                Attempted = 1,
                Moved = count,
                Failed = 1 - count,
                Messages = [item],
            };
        }));

    [Description("Search for e-mails in a delegated Outlook mailbox using Microsoft Graph. Supports subject, body, sender, and date filters.")]
    [McpServerTool(Title = "Search delegated e-mails",
        Name = "graph_outlook_delegated_mail_search",
        UseStructuredContent = true,
        OutputSchemaType = typeof(MessageCollectionResponse),
        OpenWorld = true,
        Destructive = false,
        ReadOnly = true)]
    public static async Task<CallToolResult?> GraphDelegatedMail_Search(
       [Description("Delegated user ID or mailbox address.")] string userId,
       RequestContext<CallToolRequestParams> requestContext,
       [Description("Search query, e.g. 'subject:AI from:sender@company.com hasAttachment:true'")] string query,
       [Description("Maximum number of results to return. Defaults to 10.")] int? top = 10,
       CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        await client.Users[userId].Messages
                .GetAsync(opt =>
                {
                    opt.QueryParameters.Search = $"\"{query}\"";
                    opt.QueryParameters.Top = top ?? 10;
                    opt.QueryParameters.Select = [
                        "id", "subject", "from", "bodyPreview",
                        "receivedDateTime", "isRead", "webLink"
                    ];
                }, cancellationToken)));


    [Description("Set or update the follow-up flag for a delegated mail message.")]
    [McpServerTool(Title = "Flag Delegated Mail for Follow-up",
        Idempotent = true,
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Message),
        OpenWorld = true)]
    public static async Task<CallToolResult?> GraphDelegatedMail_FlagMail(
        [Description("Delegated user ID or mailbox address.")] string userId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the message to flag.")][Required] string messageId,
        [Description("Flag status. Use Flagged, Complete, or NotFlagged. Defaults to Flagged.")]
            GraphOutlookMail.FlagStatusEnum? flagStatus = GraphOutlookMail.FlagStatusEnum.Flagged,
        [Description("Start date/time for the flag in ISO format (optional).")] string? startDateTime = null,
        [Description("Due date/time for the flag in ISO format (optional).")] string? dueDateTime = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(
       new GraphOutlookMail.GraphFlagMail
       {
           FlagStatus = flagStatus ?? GraphOutlookMail.FlagStatusEnum.Flagged,
           StartDateTime = startDateTime != null ? DateTimeOffset.Parse(startDateTime, CultureInfo.InvariantCulture) : null,
           DueDateTime = dueDateTime != null ? DateTimeOffset.Parse(dueDateTime, CultureInfo.InvariantCulture) : null,
       }, cancellationToken);

        var flag = new FollowupFlag
        {
            FlagStatus = typed.FlagStatus switch
            {
                GraphOutlookMail.FlagStatusEnum.Flagged => FollowupFlagStatus.Flagged,
                GraphOutlookMail.FlagStatusEnum.Complete => FollowupFlagStatus.Complete,
                _ => FollowupFlagStatus.NotFlagged
            }
        };

        if (typed.StartDateTime is { } start) flag.StartDateTime = start.ToDateTimeTimeZone();
        if (typed.DueDateTime is { } due) flag.DueDateTime = due.ToDateTimeTimeZone();

        return await client.Users[userId].Messages[messageId].PatchAsync(
            new Message { Flag = flag },
            cancellationToken: cancellationToken);
    }));


    [Description("Reply to an e-mail message in a delegated Outlook mailbox.")]
    [McpServerTool(Title = "Reply to Delegated E-mail")]
    public static async Task<CallToolResult?> GraphDelegatedMail_Reply(
       [Description("Delegated user ID or mailbox address.")] string userId,
       RequestContext<CallToolRequestParams> requestContext,
       [Description("ID of the message to reply to.")][Required] string messageId,
       [Description("Reply type: Reply or ReplyAll. Defaults to Reply.")] GraphOutlookMail.ReplyTypeEnum? replyType = GraphOutlookMail.ReplyTypeEnum.Reply,
       [Description("Content of the reply message.")] string? content = null,
       CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
    {
        var typed = requestContext.Elicit(
     new GraphOutlookMail.GraphReplyMail
     {
         Comment = content ?? string.Empty,
         ReplyType = replyType ?? GraphOutlookMail.ReplyTypeEnum.Reply,
     }, cancellationToken);

        if (typed.ReplyType == GraphOutlookMail.ReplyTypeEnum.ReplyAll)
        {
            await client.Users[userId].Messages[messageId].ReplyAll.PostAsync(
                new Microsoft.Graph.Beta.Users.Item.Messages.Item.ReplyAll.ReplyAllPostRequestBody
                { Comment = typed.Comment },
                cancellationToken: cancellationToken);
        }
        else
        {
            await client.Users[userId].Messages[messageId].Reply.PostAsync(
                new Microsoft.Graph.Beta.Users.Item.Messages.Item.Reply.ReplyPostRequestBody
                { Comment = typed.Comment },
                cancellationToken: cancellationToken);
        }

        return typed.ToJsonContentBlock($"https://graph.microsoft.com/beta/users/{userId}/messages/{messageId}/reply")
             .ToCallToolResult();
    });

    [Description("Create an unsent reply or reply-all draft for a message in a delegated Outlook mailbox.")]
    [McpServerTool(Title = "Create delegated Outlook reply draft", Name = "graph_outlook_delegated_mail_create_reply_draft",
        UseStructuredContent = true, OutputSchemaType = typeof(Message), Destructive = false, OpenWorld = false)]
    public static async Task<CallToolResult?> GraphDelegatedMail_CreateReplyDraft(
        [Description("Delegated user ID or mailbox address.")][Required] string userId,
        [Description("ID of the message to reply to.")][Required] string messageId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Reply to the sender or all recipients. Defaults to Reply.")] GraphOutlookMail.ReplyTypeEnum replyType = GraphOutlookMail.ReplyTypeEnum.Reply,
        [Description("Optional plain-text comment above the original message. Leave empty to edit the draft later.")] string? comment = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userId);
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            var input = requestContext.Elicit(
                new GraphOutlookMail.GraphReplyDraftInput
                {
                    ReplyType = replyType,
                    Comment = comment
                }, cancellationToken);

            if (!Enum.IsDefined(input.ReplyType))
                throw new ValidationException("Reply type must be Reply or ReplyAll.");

            return input.ReplyType == GraphOutlookMail.ReplyTypeEnum.ReplyAll
                ? await client.Users[userId].Messages[messageId].CreateReplyAll.PostAsync(
                    new Microsoft.Graph.Beta.Users.Item.Messages.Item.CreateReplyAll.CreateReplyAllPostRequestBody
                    { Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment }, cancellationToken: cancellationToken)
                : await client.Users[userId].Messages[messageId].CreateReply.PostAsync(
                    new Microsoft.Graph.Beta.Users.Item.Messages.Item.CreateReply.CreateReplyPostRequestBody
                    { Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment }, cancellationToken: cancellationToken);
        }));

    [Description("Create an unsent forward draft for a message in a delegated Outlook mailbox.")]
    [McpServerTool(Title = "Create delegated Outlook forward draft", Name = "graph_outlook_delegated_mail_create_forward_draft",
        UseStructuredContent = true, OutputSchemaType = typeof(Message), Destructive = false, OpenWorld = false)]
    public static async Task<CallToolResult?> GraphDelegatedMail_CreateForwardDraft(
        [Description("Delegated user ID or mailbox address.")][Required] string userId,
        [Description("ID of the message to forward.")][Required] string messageId,
        [Description("Comma-separated To recipient e-mail addresses.")][Required] string toRecipients,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional plain-text comment above the forwarded message. Leave empty to edit the draft later.")] string? comment = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userId);
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            var input = requestContext.Elicit(
      new GraphOutlookMail.GraphForwardDraftInput
      {
          ToRecipients = toRecipients,
          Comment = comment
      }, cancellationToken);

            return await client.Users[userId].Messages[messageId].CreateForward.PostAsync(
                new Microsoft.Graph.Beta.Users.Item.Messages.Item.CreateForward.CreateForwardPostRequestBody
                {
                    Message = new Message { ToRecipients = GraphOutlookMail.ParseDraftRecipients(input.ToRecipients) },
                    Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment
                }, cancellationToken: cancellationToken);
        }));

    [Description("Send an e-mail message through a delegated Outlook mailbox.")]
    [McpServerTool(Title = "Send delegated e-mail", Destructive = true)]
    public static async Task<CallToolResult?> GraphDelegatedMail_SendMail(
     [Description("Delegated user ID or mailbox address.")] string userId,
     IServiceProvider serviceProvider,
     RequestContext<CallToolRequestParams> requestContext,
     [Description("E-mail addresses of the recipients. Use a comma separated list for multiple recipients.")] string? toRecipients = null,
     [Description("E-mail addresses for CC (carbon copy). Use a comma separated list for multiple recipients.")] string? ccRecipients = null,
     [Description("Subject of the e-mail message.")] string? subject = null,
     [Description("Body of the e-mail message.")] string? body = null,
     [Description("Type of the message body (html or text).")] BodyType? bodyType = null,
     [Description("Optional URL to an HTML file containing the user's e-mail signature. Supports protected SharePoint/OneDrive links and will be appended to the body.")] string? emailSignatureUrl = null,
     CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(
     new GraphOutlookMail.GraphSendMail
     {
         ToRecipients = toRecipients ?? string.Empty,
         CcRecipients = ccRecipients,
         Subject = subject,
         Body = body,
         BodyType = bodyType ?? BodyType.Text,
         EmailSignatureUrl = emailSignatureUrl is null ? null : new Uri(emailSignatureUrl)
     }, cancellationToken);

        var resolvedBody = await GraphOutlookMail.BuildBodyWithOptionalSignatureAsync(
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
            ToRecipients = typed?.ToRecipients.Split(",").Select(a => a.ToRecipient()).ToList(),
            CcRecipients = typed?.CcRecipients?.Split(",", StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.ToRecipient()).ToList() ?? []
        };

        var sendMailRequest = new Microsoft.Graph.Beta.Users.Item.SendMail.SendMailPostRequestBody
        {
            Message = newMessage,
            SaveToSentItems = true
        };

        await client.Users[userId].SendMail.PostAsync(sendMailRequest, cancellationToken: cancellationToken);
        return sendMailRequest;
    }));


    [Description("Create a draft e-mail message in a delegated Outlook mailbox.")]
    [McpServerTool(Title = "Create Delegated Draft E-mail",
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Message),
        OpenWorld = false)]
    public static async Task<CallToolResult?> GraphDelegatedMail_CreateDraft(
        [Description("Delegated user ID or mailbox address.")] string userId,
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
     new GraphOutlookMail.GraphCreateMailDraft
     {
         ToRecipients = toRecipients ?? string.Empty,
         CcRecipients = ccRecipients,
         Subject = subject,
         Body = body,
         BodyType = bodyType ?? BodyType.Text,
         EmailSignatureUrl = emailSignatureUrl is null ? null : new Uri(emailSignatureUrl)
     }, cancellationToken);

        var resolvedBody = await GraphOutlookMail.BuildBodyWithOptionalSignatureAsync(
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

        return await client.Users[userId].Messages.PostAsync(newMessage, cancellationToken: cancellationToken);
    }));
}

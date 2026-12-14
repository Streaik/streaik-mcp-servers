using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphOutlookAutomaticReplies
{
    [Description("Configure automatic replies for the signed-in user's Outlook mailbox.")]
    [McpServerTool(Title = "Set Outlook automatic replies", Name = "graph_outlook_automatic_replies_set",
        UseStructuredContent = true, OutputSchemaType = typeof(MailboxSettings),
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphOutlookAutomaticReplies_Set(
        [Description("Automatic reply mode: AlwaysEnabled or Scheduled.")] AutomaticRepliesStatus status,
        [Description("Internal automatic reply message, in HTML or plain text.")] string internalReplyMessage,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("External automatic reply message, in HTML or plain text.")] string? externalReplyMessage = null,
        [Description("Who receives external replies: None, ContactsOnly, or All.")] ExternalAudienceScope externalAudience = ExternalAudienceScope.None,
        [Description("Schedule start date/time. Required when status is Scheduled.")] DateTimeOffset? scheduledStartDateTime = null,
        [Description("Schedule end date/time. Required when status is Scheduled.")] DateTimeOffset? scheduledEndDateTime = null,
        [Description("Windows time-zone name used for the schedule, for example 'W. Europe Standard Time'.")] string timeZone = "UTC",
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        ValidateStatus(status);
        var input = requestContext.Elicit(new AutomaticRepliesInput
        {
            Status = status,
            InternalReplyMessage = internalReplyMessage,
            ExternalReplyMessage = externalReplyMessage,
            ExternalAudience = externalAudience,
            ScheduledStartDateTime = scheduledStartDateTime,
            ScheduledEndDateTime = scheduledEndDateTime,
            TimeZone = timeZone,
        }, cancellationToken);

        ValidateStatus(input.Status);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.InternalReplyMessage);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TimeZone);

        var settings = new AutomaticRepliesSetting
        {
            Status = input.Status,
            InternalReplyMessage = input.InternalReplyMessage.Trim(),
            ExternalReplyMessage = input.ExternalReplyMessage,
            ExternalAudience = input.ExternalAudience,
        };
        if (input.Status == AutomaticRepliesStatus.Scheduled)
        {
            if (input.ScheduledStartDateTime is not { } start || input.ScheduledEndDateTime is not { } end)
                throw new ValidationException("Scheduled automatic replies require start and end date/times.");
            if (end <= start) throw new ValidationException("The scheduled end must be after the scheduled start.");
            settings.ScheduledStartDateTime = ToGraphDateTime(start, input.TimeZone);
            settings.ScheduledEndDateTime = ToGraphDateTime(end, input.TimeZone);
        }
        return UpdateAsync(requestContext, settings, cancellationToken);
    });

    [Description("Disable automatic replies for the signed-in user's Outlook mailbox.")]
    [McpServerTool(Title = "Disable Outlook automatic replies", Name = "graph_outlook_automatic_replies_disable",
        UseStructuredContent = true, OutputSchemaType = typeof(MailboxSettings),
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphOutlookAutomaticReplies_Disable(
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        if (!requestContext.Elicit(new DisableAutomaticRepliesInput { Disable = true }, cancellationToken).Disable)
            throw new ToolElicitationException("Disabling automatic replies was not confirmed.");
        return UpdateAsync(requestContext, new() { Status = AutomaticRepliesStatus.Disabled }, cancellationToken);
    });

    private static Task<CallToolResult> UpdateAsync(RequestContext<CallToolRequestParams> context,
        AutomaticRepliesSetting setting, CancellationToken ct) => context.WithOboGraphClient(client =>
        context.WithStructuredContent(() => client.Me.MailboxSettings.PatchAsync(
            new MailboxSettings { AutomaticRepliesSetting = setting }, cancellationToken: ct)));

    private static void ValidateStatus(AutomaticRepliesStatus? status)
    {
        if (status == AutomaticRepliesStatus.Disabled)
            throw new ValidationException("Use graph_outlook_automatic_replies_disable to disable automatic replies.");
        if (status is not (AutomaticRepliesStatus.AlwaysEnabled or AutomaticRepliesStatus.Scheduled))
            throw new ValidationException("Automatic reply mode must be AlwaysEnabled or Scheduled.");
    }

    private static DateTimeTimeZone ToGraphDateTime(DateTimeOffset value, string timeZone) => new()
    {
        DateTime = value.DateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        TimeZone = timeZone.Trim(),
    };

    [Description("Review the Outlook automatic reply settings.")]
    public sealed class AutomaticRepliesInput
    {
        [Required, JsonPropertyName("status")] public AutomaticRepliesStatus? Status { get; set; }
        [Required, JsonPropertyName("internalReplyMessage"), MaxLength(int.MaxValue)] public string InternalReplyMessage { get; set; } = default!;
        [JsonPropertyName("externalReplyMessage"), MaxLength(int.MaxValue)] public string? ExternalReplyMessage { get; set; }
        [JsonPropertyName("externalAudience")] public ExternalAudienceScope? ExternalAudience { get; set; }
        [JsonPropertyName("scheduledStartDateTime")] public DateTimeOffset? ScheduledStartDateTime { get; set; }
        [JsonPropertyName("scheduledEndDateTime")] public DateTimeOffset? ScheduledEndDateTime { get; set; }
        [Required, JsonPropertyName("timeZone")] public string TimeZone { get; set; } = "UTC";
    }

    [Description("Confirm that Outlook automatic replies should be disabled.")]
    public sealed class DisableAutomaticRepliesInput
    {
        [Required, JsonPropertyName("disable")] public bool Disable { get; set; }
    }
}

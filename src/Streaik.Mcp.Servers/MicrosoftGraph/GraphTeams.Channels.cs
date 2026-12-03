using System.ComponentModel;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

public static partial class GraphTeams
{
    [Description("Update the display name or description of a Microsoft Teams channel.")]
    [McpServerTool(Title = "Update Microsoft Teams channel", Name = "graph_teams_update_channel",
        Destructive = true,
        Idempotent = true, OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_UpdateChannel(
        [Description("ID of the Team.")] string teamId,
        [Description("ID of the Channel.")] string channelId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("New channel display name. Leave empty to keep unchanged.")] string? displayName = null,
        [Description("New channel description. Leave empty to keep unchanged.")] string? description = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = requestContext.Elicit(
                new GraphUpdateTeamChannel { DisplayName = displayName, Description = description },
                cancellationToken);
            if (typed.DisplayName is null && typed.Description is null)
                throw new ValidationException("A display name or description must be provided.");

            return await client.Teams[teamId].Channels[channelId].PatchAsync(
                new Channel { DisplayName = typed.DisplayName, Description = typed.Description },
                cancellationToken: cancellationToken);
        }));

    [Description("Delete a channel from a Microsoft Team.")]
    [McpServerTool(Title = "Delete Microsoft Teams channel", Name = "graph_teams_delete_channel",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_DeleteChannel(
        [Description("ID of the Team.")] string teamId,
        [Description("ID of the Channel to delete.")] string channelId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.ConfirmAndDeleteAsync<GraphDeleteTeamChannel>(
            channelId,
            async _ => await client.Teams[teamId].Channels[channelId].DeleteAsync(cancellationToken: cancellationToken),
            "Microsoft Teams channel deleted.", cancellationToken));

    [Description("Create a new channel in a Microsoft Teams.")]
    [McpServerTool(Title = "Create channel in Microsoft Team",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_CreateChannel(
        string teamId,
         [Description("Displayname of the new channel")]
        string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Membership type of the new channel ('standard', 'private' or 'shared')")]
        string? membershipType = "standard",
        [Description("Description of the new channel")]
        string? description = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(
            new GraphNewTeamChannel
            {
                DisplayName = displayName,
                Description = description,
                MembershipType = membershipType == "shared"
                    ? ChannelMembershipType.Shared
                    : membershipType == "private" ?
                    ChannelMembershipType.Private : ChannelMembershipType.Standard
            },
            cancellationToken
        );

        var newItem = new Channel
        {
            DisplayName = typed.DisplayName,
            Description = typed.Description,
            MembershipType = typed.MembershipType
        };

        return await client.Teams[teamId].Channels.PostAsync(newItem, cancellationToken: cancellationToken);
    }));

    [Description("Create a new channel message in a Microsoft Teams channel.")]
    [McpServerTool(Title = "Create message in Teams channel",
        Destructive = true,    
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_CreateChannelMessage(
        [Description("ID of the Team.")] string teamId,
        [Description("ID of the Channel.")] string channelId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Subject of the message.")] string? subject = null,
        [Description("Content (body) of the message.")] string? content = null,
        CancellationToken cancellationToken = default) =>
            await requestContext.WithOboGraphClient(async client =>
            await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(
            new GraphNewChannelMessage
            {
                Subject = subject,
                Content = content,
                Importance = ChatMessageImportance.Normal
            },
            cancellationToken
        );

        var newItem = new ChatMessage
        {
            Subject = typed?.Subject,
            Importance = typed?.Importance,
            Body = new ChatMessageBody
            {
                Content = typed?.Content,
            },
        };

        return await client.Teams[teamId]
            .Channels[channelId]
            .Messages
            .PostAsync(newItem, cancellationToken: cancellationToken);
    }));

    [Description("Create a reply to a Teams channel message, mentioning specified users.")]
    [McpServerTool(Title = "Reply in Teams channel with mentions",
        Destructive = true,     
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_ReplyWithMentions(
        [Description("ID of the Team.")] string teamId,
        [Description("ID of the Channel.")] string channelId,
        [Description("ID of the message to reply to.")] string messageId,
        [Description("IDs of the users to mention.")] List<string> mentionUserIds,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional extra message after mentions.")] string? content = null,
        CancellationToken cancellationToken = default)
         => await requestContext.WithOboGraphClient(async client =>
            await requestContext.WithStructuredContent(async () =>
    {
        var typed = requestContext.Elicit(new GraphChannelReply
        {
            MentionUserIds = string.Join(", ", mentionUserIds), Content = content,
        }, cancellationToken);
        var mentionInfo = new List<(string Id, string DisplayName)>();
        foreach (var userId in typed.MentionUserIds.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var user = await client.Users[ValidateId(userId)].GetAsync(cancellationToken: cancellationToken);
            mentionInfo.Add((userId, user?.DisplayName ?? userId));
        }

        var mentions = new List<ChatMessageMention>();
        var mentionTags = new List<string>();

        int idx = 0;
        foreach (var (userId, displayName) in mentionInfo)
        {
            mentionTags.Add($"<at id=\"{idx}\">{System.Net.WebUtility.HtmlEncode(displayName)}</at>");
            mentions.Add(new ChatMessageMention
            {
                Id = idx,
                MentionText = displayName,
                Mentioned = new ChatMessageMentionedIdentitySet
                {
                    User = new Identity
                    {
                        Id = userId,
                        DisplayName = displayName
                    }
                }
            });
            idx++;
        }

        var bodyContent = string.Join(", ", mentionTags);
        if (!string.IsNullOrWhiteSpace(typed.Content))
            bodyContent += " " + typed.Content;

        ChatMessage newReply = new()
        {
            Body = new()
            {
                ContentType = BodyType.Html,
                Content = bodyContent
            },
            Mentions = mentions
        };

        return await client.Teams[teamId]
            .Channels[channelId]
            .Messages[messageId]
            .Replies
            .PostAsync(newReply, cancellationToken: cancellationToken);
    }));

    [Description("Review the Teams reply and the comma-separated Microsoft Entra user IDs to mention.")]
    public sealed class GraphChannelReply
    {
        [JsonPropertyName("mentionUserIds"), Required]
        public string MentionUserIds { get; set; } = "";
        [JsonPropertyName("content")]
        public string? Content { get; set; }
    }

    [Description("Please fill in the Microsoft Teams channel fields to update.")]
    public sealed class GraphUpdateTeamChannel
    {
        [JsonPropertyName("displayName")]
        [Description("New channel display name.")]
        public string? DisplayName { get; set; }

        [JsonPropertyName("description")]
        [Description("New channel description.")]
        public string? Description { get; set; }
    }

    [Description("Please confirm the Microsoft Teams channel id to delete: {0}")]
    public sealed class GraphDeleteTeamChannel : IHasName
    {
        [JsonPropertyName("name"), Required]
        [Description("Microsoft Teams channel id.")]
        public string Name { get; set; } = default!;
    }
}

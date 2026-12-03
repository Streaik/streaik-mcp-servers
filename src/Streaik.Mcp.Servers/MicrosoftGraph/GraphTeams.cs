using System.ComponentModel;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;
using System.ComponentModel.DataAnnotations;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

public static partial class GraphTeams
{
    [Description("Create a new Microsoft Teams.")]
    [McpServerTool(Title = "Create Microsoft Teams",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_CreateTeam(
        [Description("Displayname of the new channel")]
        string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        TeamVisibilityType? teamVisibilityType = TeamVisibilityType.Private,
        [Description("Description of the new channel")]
        string? description = null,
        CancellationToken cancellationToken = default) =>
            await requestContext.WithOboGraphClient(async client =>
            await requestContext.WithStructuredContent(async () =>
            {
                var typed = requestContext.Elicit(
                new GraphNewTeam
                {
                    DisplayName = displayName,
                    Description = description,
                    Visibility = teamVisibilityType ?? TeamVisibilityType.Private
                },
                cancellationToken
            );               

                var newTeam = new Team
                {
                    Visibility = typed?.Visibility,
                    DisplayName = typed?.DisplayName,
                    Description = typed?.Description,
                    AdditionalData = new Dictionary<string, object>
            {
                {
                    "template@odata.bind" , "https://graph.microsoft.com/beta/teamsTemplates('standard')"
                },
            },
                };

                var teamItem = await client.Teams.PostAsync(newTeam, cancellationToken: cancellationToken);

                return new
                {
                    teamItem?.Id
                };
            }));

    [Description("Edit an existing Microsoft Team.")]
    [McpServerTool(
        Title = "Edit Microsoft Team",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_EditTeam(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Team to edit.")]
            string teamId,
        [Description("New display name of the Team. Leave empty to keep the current display name.")]
            string? displayName = null,
        [Description("New description of the Team. Leave null to keep the current description.")]
            string? description = null,
        [Description("New visibility of the Team. Leave null to keep the current visibility.")]
            TeamVisibilityType? visibility = null,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = requestContext.Elicit(
                new GraphEditTeam
                {
                    TeamId = teamId,
                    DisplayName = displayName,
                    Description = description,
                    Visibility = visibility
                },
                cancellationToken
            );           

            if (typed is null)
                throw new InvalidOperationException("No Team update data was provided.");

            if (string.IsNullOrWhiteSpace(typed.TeamId))
                throw new ValidationException("Team ID is required.");

            if (typed.DisplayName is null
                && typed.Description is null
                && typed.Visibility is null)
            {
                throw new ValidationException(
                    "At least one property must be provided: displayName, description, or visibility.");
            }

            if (typed.DisplayName is not null
                && string.IsNullOrWhiteSpace(typed.DisplayName))
            {
                throw new ValidationException(
                    "Display name cannot be empty or whitespace.");
            }

            var teamUpdate = new Team
            {
                DisplayName = typed.DisplayName,
                Description = typed.Description,
                Visibility = typed.Visibility
            };

            await client.Teams[ValidateId(typed.TeamId)].PatchAsync(
                teamUpdate,
                cancellationToken: cancellationToken
            );

            return new
            {
                typed.TeamId
            };
        }));

    [Description("Add one Microsoft Entra user as a member of a Microsoft Team after eliciting the Team and user IDs.")]
    [McpServerTool(
        Title = "Add member to Microsoft Team",
        Name = "graph_teams_add_member",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_AddMember(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Microsoft Team.")] string teamId,
        [Description("Microsoft Entra user ID to add as a member.")] string userId,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = await ElicitTeamUserMembershipAsync(
                requestContext,
                teamId,
                userId,
                cancellationToken);

            await client.Teams[typed.TeamId].Members.PostAsync(
                CreateTeamUserMembership(typed.UserId, roles: []),
                cancellationToken: cancellationToken);

            return new
            {
                Message = $"User {typed.UserId} was added as a member of Team {typed.TeamId}.",
                typed.TeamId,
                typed.UserId,
                Role = "member"
            };
        }));

    [Description("Remove one Microsoft Entra user from a Microsoft Team after eliciting the Team and user IDs.")]
    [McpServerTool(
        Title = "Remove member from Microsoft Team",
        Name = "graph_teams_remove_member",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_RemoveMember(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Microsoft Team.")] string teamId,
        [Description("Microsoft Entra user ID to remove from the Team.")] string userId,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        {
            var member = await FindTeamMemberAsync(client, teamId, userId, cancellationToken);
            var expected = ValidateId(userId);
            var confirmation = requestContext.Elicit(new GraphRemoveTeamMember(), cancellationToken, expected,
                noFormFallback: new GraphRemoveTeamMember { Name = expected }, targetId: member.Id);
            if (!string.Equals(confirmation.Name, expected, StringComparison.Ordinal))
                throw new ToolElicitationException("Confirmation did not match the user ID. Nothing was deleted.");

            return await requestContext.WithStructuredContent(async () =>
            {
                await client.Teams[teamId].Members[ValidateId(member.Id!)].DeleteAsync(cancellationToken: cancellationToken);
                return new { Message = $"User {userId} was removed from Team {teamId}.", teamId, userId };
            });
        });

    [Description("Add one Microsoft Entra user as an owner of a Microsoft Team after eliciting the Team and user IDs.")]
    [McpServerTool(
        Title = "Add owner to Microsoft Team",
        Name = "graph_teams_add_owner",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_AddOwner(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Microsoft Team.")] string teamId,
        [Description("Microsoft Entra user ID to add as an owner.")] string userId,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = await ElicitTeamUserMembershipAsync(
                requestContext,
                teamId,
                userId,
                cancellationToken);

            await client.Teams[typed.TeamId].Members.PostAsync(
                CreateTeamUserMembership(typed.UserId, roles: ["owner"]),
                cancellationToken: cancellationToken);

            return new
            {
                Message = $"User {typed.UserId} was added as an owner of Team {typed.TeamId}.",
                typed.TeamId,
                typed.UserId,
                Role = "owner"
            };
        }));

    [Description("Remove the owner role from one Microsoft Entra user while keeping the user as a Team member.")]
    [McpServerTool(
        Title = "Remove owner from Microsoft Team",
        Name = "graph_teams_remove_owner",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_RemoveOwner(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Microsoft Team.")] string teamId,
        [Description("Microsoft Entra user ID to demote to member.")] string userId,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var typed = await ElicitTeamUserMembershipAsync(
                requestContext,
                teamId,
                userId,
                cancellationToken);
            var member = await FindTeamMemberAsync(client, typed.TeamId, typed.UserId, cancellationToken);

            if (!member.Roles?.Contains("owner", StringComparer.OrdinalIgnoreCase) ?? true)
                throw new ValidationException($"User {typed.UserId} is not an owner of Team {typed.TeamId}.");

            await client.Teams[typed.TeamId].Members[ValidateId(member.Id!)].PatchAsync(
                new AadUserConversationMember { Roles = [] },
                cancellationToken: cancellationToken);

            return new
            {
                Message = $"User {typed.UserId} was demoted from owner to member in Team {typed.TeamId}.",
                typed.TeamId,
                typed.UserId,
                Role = "member"
            };
        }));

    [Description("Permanently delete a Microsoft Team after the shared exact-ID deletion confirmation elicitation.")]
    [McpServerTool(
        Title = "Delete Microsoft Team",
        Name = "graph_teams_delete",
        Destructive = true,
        OpenWorld = false)]
    public static async Task<CallToolResult> GraphTeams_DeleteTeam(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Microsoft Team to permanently delete.")] string teamId,
        CancellationToken cancellationToken = default) =>
        await requestContext.WithOboGraphClient(async client =>
        await requestContext.ConfirmAndDeleteAsync<GraphDeleteTeam>(
            teamId,
            async ct => await client.Groups[teamId].DeleteAsync(cancellationToken: ct),
            $"Microsoft Team {teamId} was deleted.",
            cancellationToken));

    private static Task<GraphTeamUserMembership> ElicitTeamUserMembershipAsync(
        RequestContext<CallToolRequestParams> requestContext,
        string teamId,
        string userId,
        CancellationToken cancellationToken)
    {
        var typed = requestContext.Elicit(
            new GraphTeamUserMembership
            {
                TeamId = teamId,
                UserId = userId
            },
            cancellationToken);      

        if (typed is null
            || string.IsNullOrWhiteSpace(typed.TeamId)
            || string.IsNullOrWhiteSpace(typed.UserId))
        {
            throw new ValidationException("Both a Team ID and a Microsoft Entra user ID are required.");
        }

        ValidateId(typed.TeamId);
        ValidateId(typed.UserId);
        return Task.FromResult(typed);
    }

    private static AadUserConversationMember CreateTeamUserMembership(
        string userId,
        List<string> roles) =>
        new()
        {
            Roles = roles,
            AdditionalData = new Dictionary<string, object>
            {
                ["user@odata.bind"] = $"https://graph.microsoft.com/beta/users('{Uri.EscapeDataString(userId.Replace("'", "''"))}')"
            }
        };

    private static async Task<AadUserConversationMember> FindTeamMemberAsync(
        Microsoft.Graph.Beta.GraphServiceClient client,
        string teamId,
        string userId,
        CancellationToken cancellationToken)
    {
        var members = client.Teams[ValidateId(teamId)].Members;
        var page = await members.GetAsync(cancellationToken: cancellationToken);
        var path = new Uri(members.ToGetRequestInformation().URI.AbsoluteUri).AbsolutePath;
        for (var count = 0; count < 32; count++)
        {
            var member = page?.Value?.OfType<AadUserConversationMember>().FirstOrDefault(item =>
                string.Equals(item.UserId, userId, StringComparison.OrdinalIgnoreCase));
            if (member?.Id is not null) return member;
            if (page?.OdataNextLink is not { } next) break;
            page = await members.WithUrl(GraphContinuation.Validate(next, path)).GetAsync(cancellationToken: cancellationToken);
        }
        throw new ValidationException($"User {userId} was not found in the Team membership.");
    }

    [Description("Create a new calendar event in the Teams Group calendar.")]
    [McpServerTool(Title = "Create Teams Group calendar event",
        Destructive = true)]
    public static async Task<CallToolResult> GraphTeams_CreateCalendarEvent(
      RequestContext<CallToolRequestParams> requestContext,
      [Description("ID of the Team.")] string teamId,
      [Description("Title or subject of the event.")] string? subject = null,
      [Description("Description or body of the event.")] string? body = null,
      [Description("Type of the body content (html or text).")] BodyType? bodyType = null,
      [Description("Start date and time (yyyy-MM-ddTHH:mm:ss format).")] string? startDateTime = null,
      [Description("End date and time (yyyy-MM-ddTHH:mm:ss format).")] string? endDateTime = null,
      [Description("Time zone for the event.")] string? timeZone = null,
      [Description("Location or meeting room.")] string? location = null,
      [Description("E-mail addresses of attendees (comma separated).")] string? attendees = null,
      CancellationToken cancellationToken = default) =>
      await requestContext.WithOboGraphClient(async client =>
      await requestContext.WithStructuredContent(async () =>
  {
      var typed = requestContext.Elicit(
          new GraphCreateCalendarEvent
          {
              Subject = subject ?? string.Empty,
              Body = body,
              BodyType = bodyType,
              StartDateTime = startDateTime ?? string.Empty,
              EndDateTime = endDateTime ?? string.Empty,
              TimeZone = timeZone,
              Location = location,
              Attendees = attendees
          },
          cancellationToken
      );

      var newEvent = new Event
      {
          Subject = typed.Subject,
          Body = new ItemBody
          {
              ContentType = typed.BodyType ?? BodyType.Text,
              Content = typed.Body
          },
          Start = new DateTimeTimeZone
          {
              DateTime = typed.StartDateTime,
              TimeZone = typed.TimeZone ?? "UTC"
          },
          End = new DateTimeTimeZone
          {
              DateTime = typed.EndDateTime,
              TimeZone = typed.TimeZone ?? "UTC"
          },
          Location = new Location
          {
              DisplayName = typed.Location
          },
          Attendees = string.IsNullOrWhiteSpace(typed.Attendees) ? null :
              [.. typed.Attendees.Split(',')
                    .Select(a => new Attendee
                    {
                        EmailAddress = a.ToEmailAddress(),
                        Type = AttendeeType.Required
                    })]
      };

      return await client.Groups[teamId].Events.PostAsync(newEvent, cancellationToken: cancellationToken);
  }));



}

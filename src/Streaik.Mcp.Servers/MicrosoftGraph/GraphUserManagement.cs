using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphUserManagement
{
    [Description("Add a user to a group")]
    [McpServerTool(Title = "Add user to group", OpenWorld = false)]
    public static Task<CallToolResult> GraphUsers_AddUserToGroup(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The user id.")] string userId,
        [Description("The group id.")] string groupId,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new GraphAddUserToGroup { UserId = userId, GroupId = groupId }, cancellationToken);
            var memberId = GraphToolSupport.ValidateId(input.UserId);
            var targetGroup = GraphToolSupport.ValidateId(input.GroupId);
            await client.Groups[targetGroup].Members.Ref.PostAsync(new ReferenceCreate
            {
                OdataId = $"{MicrosoftGraphTools.Origin}/beta/users/{Uri.EscapeDataString(memberId)}",
            }, cancellationToken: cancellationToken);
            return new { Message = $"User {memberId} added to group {targetGroup}.", UserId = memberId, GroupId = targetGroup };
        }));

    [Description("Create a new user")]
    [McpServerTool(Title = "Create new user", OpenWorld = false)]
    public static Task<CallToolResult> GraphUsers_CreateUser(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The users's given name.")] string? givenName = null,
        [Description("The users's surname.")] string? surname = null,
        [Description("The users's display name.")] string? displayName = null,
        [Description("The users's principal name.")] string? userPrincipalName = null,
        [Description("The users's mail nickname.")] string? mailNickname = null,
        [Description("The users's job title.")] string? jobTitle = null,
        [Description("The users's useage location. A two-letter country code (ISO standard 3166). Examples include: US, JP, and GB.")] string? usageLocation = null,
        [Description("The users's mobile phone.")] string? mobilePhone = null,
        [Description("The users's business phone.")] string? businessPhone = null,
        [Description("Account enabled.")] bool? accountEnabled = null,
        [Description("The users's department.")] string? department = null,
        [Description("The users's compay name.")] string? companyName = null,
        [Description("The users's office location.")] string? officeLocation = null,
        [Description("The users's street address.")] string? streetAddress = null,
        [Description("The users's state.")] string? state = null,
        [Description("The users's country.")] string? country = null,
        [Description("The users's postal code.")] string? postalCode = null,
        [Description("The users's city.")] string? city = null,
        [Description("Force password change.")] bool? forceChangePasswordNextSignIn = null,
        [Description("The users's password.")] string? password = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            if (string.IsNullOrEmpty(password)) throw new ValidationException("Provide the password as a tool argument to create a user.");
            // MCP form elicitation must not request or display credentials, including as defaults.
            var input = requestContext.Elicit(new GraphNewUser
            {
                GivenName = givenName ?? "", Surname = surname ?? "", DisplayName = displayName ?? "",
                UserPrincipalName = userPrincipalName ?? "", MailNickname = mailNickname ?? "",
                JobTitle = jobTitle ?? "", UsageLocation = usageLocation ?? "", AccountEnabled = accountEnabled ?? true,
                ForceChangePasswordNextSignIn = forceChangePasswordNextSignIn ?? true,
                MobilePhone = mobilePhone, BusinessPhone = businessPhone, Department = department, CompanyName = companyName,
                OfficeLocation = officeLocation, StreetAddress = streetAddress, State = state, Country = country, PostalCode = postalCode, City = city,
            }, cancellationToken, secretArgument: "password");

            var user = input.ToGraphUser(current: null, out _);
            user.UserPrincipalName = input.UserPrincipalName;
            user.MailNickname = input.MailNickname;
            user.AccountEnabled = input.AccountEnabled ?? true;
            user.PasswordProfile = new PasswordProfile
            {
                ForceChangePasswordNextSignIn = input.ForceChangePasswordNextSignIn,
                Password = password,
            };
            var created = await client.Users.PostAsync(user, cancellationToken: cancellationToken);
            if (created?.PasswordProfile is { } profile) profile.Password = null;
            return created;
        }));

    [Description("Update a Microsoft 365 user")]
    [McpServerTool(Title = "Update a user", OpenWorld = false)]
    public static Task<CallToolResult> GraphUsers_UpdateUser(
        [Description("User id to update.")] string userId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The users's given name.")] string? givenName = null,
        [Description("The users's surname.")] string? surname = null,
        [Description("The users's display name.")] string? displayName = null,
        [Description("The users's job title.")] string? jobTitle = null,
        [Description("The users's usage location.")] string? useageLocation = null,
        [Description("The users's compay name.")] string? companyName = null,
        [Description("The users's department.")] string? department = null,
        [Description("The users's mobile phone.")] string? mobilePhone = null,
        [Description("The users's business phone.")] string? businessPhone = null,
        [Description("The users's office location.")] string? officeLocation = null,
        [Description("The users's street address.")] string? streetAddress = null,
        [Description("The users's state.")] string? state = null,
        [Description("The users's country.")] string? country = null,
        [Description("The users's postal code.")] string? postalCode = null,
        [Description("The users's city.")] string? city = null,
        [Description("Account enabled.")] bool? accountEnabled = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var current = await client.Users[GraphToolSupport.ValidateId(userId)].GetAsync(request => request.QueryParameters.Select =
            [
                "id", "givenName", "surname", "displayName", "jobTitle", "usageLocation", "companyName", "department",
                "mobilePhone", "businessPhones", "officeLocation", "streetAddress", "state", "country", "postalCode", "city", "accountEnabled",
            ], cancellationToken) ?? throw new GraphToolException("Microsoft Graph did not return a user.");
            var id = RequireResolvedId(current);

            var input = requestContext.Elicit(new GraphUpdateUser
            {
                GivenName = givenName ?? current.GivenName, Surname = surname ?? current.Surname,
                DisplayName = displayName ?? current.DisplayName, JobTitle = jobTitle ?? current.JobTitle,
                UsageLocation = useageLocation ?? current.UsageLocation, CompanyName = companyName ?? current.CompanyName,
                Department = department ?? current.Department, MobilePhone = mobilePhone ?? current.MobilePhone,
                BusinessPhone = businessPhone ?? current.BusinessPhones?.FirstOrDefault(),
                OfficeLocation = officeLocation ?? current.OfficeLocation, StreetAddress = streetAddress ?? current.StreetAddress,
                State = state ?? current.State, Country = country ?? current.Country, PostalCode = postalCode ?? current.PostalCode,
                City = city ?? current.City, AccountEnabled = accountEnabled ?? current.AccountEnabled,
            }, cancellationToken, targetId: id);

            var patch = input.ToGraphUser(current, out var changed);
            return changed ? await client.Users[id].PatchAsync(patch, cancellationToken: cancellationToken) : current;
        }));

    [Description("Delete an user.")]
    [McpServerTool(Title = "Delete user", OpenWorld = false, Destructive = true, ReadOnly = false)]
    public static Task<CallToolResult> GraphUsers_DeleteUser(
        [Description("User id.")] string? userId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(async client =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userId);
            var user = await client.Users[userId].GetAsync(request => request.QueryParameters.Select = ["id", "displayName"], cancellationToken);
            var id = RequireResolvedId(user);
            var display = string.IsNullOrWhiteSpace(user!.DisplayName) ? id : user.DisplayName;

            return await requestContext.ConfirmAndDeleteAsync<GraphDeleteUser>(display,
                ct => client.Users[id].DeleteAsync(cancellationToken: ct), $"User '{display}' ({id}) deleted.", cancellationToken, targetId: id);
        });

    private static string RequireResolvedId(User? user) => string.IsNullOrWhiteSpace(user?.Id)
        ? throw new GraphToolException("Microsoft Graph did not return a user ID.") : GraphToolSupport.ValidateId(user.Id);

    [Description("Please provide the user and group to link.")]
    private sealed class GraphAddUserToGroup
    {
        [Required, JsonPropertyName("userId"), Description("The unique ID of the user to add.")]
        public string UserId { get; set; } = null!;

        [Required, JsonPropertyName("groupId"), Description("The unique ID of the group to which the user will be added.")]
        public string GroupId { get; set; } = null!;
    }

    [Description("Please fill in the user details.")]
    private sealed class GraphNewUser : GraphUpdateUser
    {
        [Required, JsonPropertyName("userPrincipalName"), Description("The users's principal name.")]
        public string UserPrincipalName { get; set; } = null!;

        [Required, JsonPropertyName("mailNickname"), Description("The users's mail nickname.")]
        public string MailNickname { get; set; } = null!;

        [Required, JsonPropertyName("forceChangePasswordNextSignIn"), Description("Force password change.")]
        public bool ForceChangePasswordNextSignIn { get; set; }
    }

    [Description("Please fill in the user details.")]
    private class GraphUpdateUser
    {
        [JsonPropertyName("givenName"), Description("The users's given name.")]
        public string? GivenName { get; set; }
        [JsonPropertyName("surname"), Description("The users's surname.")]
        public string? Surname { get; set; }
        [JsonPropertyName("displayName"), Description("The users's display name.")]
        public string? DisplayName { get; set; }
        [JsonPropertyName("jobTitle"), Description("The users's job title.")]
        public string? JobTitle { get; set; }
        [JsonPropertyName("usageLocation"), Description("A two-letter country code (ISO 3166), e.g. US, JP, or GB.")]
        public string? UsageLocation { get; set; }
        [JsonPropertyName("accountEnabled"), Description("Account enabled.")]
        public bool? AccountEnabled { get; set; }
        [JsonPropertyName("department"), Description("The users's department.")]
        public string? Department { get; set; }
        [JsonPropertyName("companyName"), Description("The users's company name.")]
        public string? CompanyName { get; set; }
        [JsonPropertyName("mobilePhone"), Description("The users's mobile phone number.")]
        public string? MobilePhone { get; set; }
        [JsonPropertyName("businessPhone"), Description("The users's business phone number.")]
        public string? BusinessPhone { get; set; }
        [JsonPropertyName("officeLocation"), Description("The users's office location.")]
        public string? OfficeLocation { get; set; }
        [JsonPropertyName("streetAddress"), Description("The users's street address.")]
        public string? StreetAddress { get; set; }
        [JsonPropertyName("state"), Description("The users's state.")]
        public string? State { get; set; }
        [JsonPropertyName("country"), Description("The users's country.")]
        public string? Country { get; set; }
        [JsonPropertyName("postalCode"), Description("The users's postal code.")]
        public string? PostalCode { get; set; }
        [JsonPropertyName("city"), Description("The users's city.")]
        public string? City { get; set; }

        // The Graph SDK serializes explicitly assigned nulls. Leave unchanged properties untouched.
        internal User ToGraphUser(User? current, out bool changed)
        {
            var user = new User();
            var hasChanges = false;
            void Set(string? value, string? old, Action<string> assign, bool allowEmpty = false)
            {
                if (value is null || (!allowEmpty && value.Length == 0) || value == old) return;
                assign(value);
                hasChanges = true;
            }

            Set(DisplayName, current?.DisplayName, value => user.DisplayName = value, allowEmpty: true);
            Set(GivenName, current?.GivenName, value => user.GivenName = value, allowEmpty: true);
            Set(Surname, current?.Surname, value => user.Surname = value, allowEmpty: current is null);
            Set(UsageLocation, current?.UsageLocation, value => user.UsageLocation = value, allowEmpty: current is null);
            Set(JobTitle, current?.JobTitle, value => user.JobTitle = value);
            Set(Department, current?.Department, value => user.Department = value);
            Set(CompanyName, current?.CompanyName, value => user.CompanyName = value);
            Set(MobilePhone, current?.MobilePhone, value => user.MobilePhone = value);
            Set(BusinessPhone, current?.BusinessPhones?.FirstOrDefault(), value => user.BusinessPhones = [value]);
            Set(OfficeLocation, current?.OfficeLocation, value => user.OfficeLocation = value);
            Set(StreetAddress, current?.StreetAddress, value => user.StreetAddress = value);
            Set(State, current?.State, value => user.State = value);
            Set(Country, current?.Country, value => user.Country = value);
            Set(PostalCode, current?.PostalCode, value => user.PostalCode = value);
            Set(City, current?.City, value => user.City = value);
            if (AccountEnabled is { } enabled && enabled != current?.AccountEnabled)
            {
                user.AccountEnabled = enabled;
                hasChanges = true;
            }
            changed = hasChanges;
            return user;
        }
    }

    [Description("Please fill in the user name: {0}")]
    private sealed class GraphDeleteUser : IHasName
    {
        [Required, JsonPropertyName("name"), Description("Name of the user.")]
        public string Name { get; set; } = null!;
    }
}

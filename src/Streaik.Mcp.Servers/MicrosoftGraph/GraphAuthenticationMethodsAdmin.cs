using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphAuthenticationMethods;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphAuthenticationMethodsAdmin
{
    [Description("Add an email authentication method for a user.")]
    [McpServerTool(Title = "Add user email auth method", Name = "graph_auth_admin_add_email_method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_AddEmailMethod(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Email address to register.")] string emailAddress,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new AddEmailInput { UserId = userId, EmailAddress = emailAddress }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.EmailAddress);
        return (HttpMethod.Post, Root(input.UserId) + "emailMethods", new { emailAddress = input.EmailAddress });
    }, cancellationToken);

    [Description("Add a phone authentication method for a user.")]
    [McpServerTool(Title = "Add user phone auth method", Name = "graph_auth_admin_add_phone_method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_AddPhoneMethod(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Phone number in E.164 format.")] string phoneNumber,
        [Description("Phone type: mobile, alternateMobile, office.")] string phoneType,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new AddPhoneInput { UserId = userId, PhoneNumber = phoneNumber, PhoneType = phoneType }, cancellationToken);
        return (HttpMethod.Post, Root(input.UserId) + "phoneMethods", PhoneBody(input));
    }, cancellationToken);

    [Description("Update a user's phone authentication method.")]
    [McpServerTool(Title = "Update user phone auth method", Name = "graph_auth_admin_update_phone_method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_UpdatePhoneMethod(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Phone method id.")] string phoneMethodId,
        [Description("Phone number in E.164 format.")] string phoneNumber,
        [Description("Phone type: mobile, alternateMobile, office.")] string phoneType,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new UpdatePhoneInput
        {
            UserId = userId, PhoneMethodId = phoneMethodId, PhoneNumber = phoneNumber, PhoneType = phoneType,
        }, cancellationToken);
        return (HttpMethod.Patch, Root(input.UserId) + "phoneMethods/" + Segment(input.PhoneMethodId), PhoneBody(input));
    }, cancellationToken);

    [Description("Create a temporary access pass method for a user.")]
    [McpServerTool(Title = "Add user TAP auth method", Name = "graph_auth_admin_add_tap_method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_AddTemporaryAccessPassMethod(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Lifetime in minutes (10-43200).")] int lifetimeInMinutes,
        [Description("Whether the pass is usable once.")] bool isUsableOnce,
        [Description("Optional UTC start date/time.")] DateTimeOffset? startDateTime,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new AddTapInput
        {
            UserId = userId, LifetimeInMinutes = lifetimeInMinutes, IsUsableOnce = isUsableOnce, StartDateTime = startDateTime,
        }, cancellationToken, preserveOmittedValues: true);
        if (input.LifetimeInMinutes is < 10 or > 43200) throw new ValidationException("Lifetime must be between 10 and 43200 minutes.");
        return (HttpMethod.Post, Root(input.UserId) + "temporaryAccessPassMethods", new
        {
            lifetimeInMinutes = input.LifetimeInMinutes, isUsableOnce = input.IsUsableOnce, startDateTime = input.StartDateTime,
        });
    }, cancellationToken);

    [Description("Enable or disable SMS sign-in on a user's phone method.")]
    [McpServerTool(Title = "Set user phone SMS sign-in", Name = "graph_auth_admin_set_phone_sms_signin", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_SetPhoneSmsSignin(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Phone method id.")] string phoneMethodId,
        [Description("True enables SMS sign-in; false disables it.")] bool enableSmsSignIn,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new SetPhoneSmsInput
        {
            UserId = userId, PhoneMethodId = phoneMethodId, EnableSmsSignIn = enableSmsSignIn,
        }, cancellationToken);
        var action = input.EnableSmsSignIn ? "enableSmsSignIn" : "disableSmsSignIn";
        return (HttpMethod.Post, $"{Root(input.UserId)}phoneMethods/{Segment(input.PhoneMethodId)}/{action}", null);
    }, cancellationToken);

    [Description("Reset a user's password method by setting a new password.")]
    [McpServerTool(Title = "Reset user password auth method", Name = "graph_auth_admin_reset_password_method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_ResetPasswordMethod(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Password method id.")] string passwordMethodId,
        [Description("New password value.")] string newPassword,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        // Do not echo the new password in the elicitation form or request state.
        ArgumentException.ThrowIfNullOrEmpty(newPassword);
        var input = requestContext.Elicit(new ResetPasswordInput { UserId = userId, PasswordMethodId = passwordMethodId }, cancellationToken,
            secretArgument: nameof(newPassword));
        return (HttpMethod.Post, $"{Root(input.UserId)}passwordMethods/{Segment(input.PasswordMethodId)}/resetPassword", new { newPassword });
    }, cancellationToken);

    [Description("Delete a user's authentication method by method type segment and method id.")]
    [McpServerTool(Title = "Delete user auth method", Name = "graph_auth_admin_delete_method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthAdmin_DeleteMethod(
        [Description("Microsoft Entra user id or UPN.")] string userId,
        [Description("Method segment: emailMethods, phoneMethods, fido2Methods, softwareOathMethods, temporaryAccessPassMethods, windowsHelloForBusinessMethods, platformCredentialMethods.")] string methodType,
        [Description("Authentication method id.")] string methodId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var segment = DeleteMethodSegment(methodType);
        var path = $"{Root(userId)}{segment}/{Segment(methodId)}";
        requestContext.ConfirmDelete(methodId, cancellationToken, requestContext.ElicitationStateSuffix(targetId: path),
            targetDescription: $"the {segment} method for {userId}");
        return (HttpMethod.Delete, path, null);
    }, cancellationToken);

    private static string Root(string userId) => $"users/{Segment(userId)}/authentication/";

    private static object PhoneBody(AddPhoneInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.PhoneNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.PhoneType);
        return new { phoneNumber = input.PhoneNumber, phoneType = input.PhoneType };
    }

    private abstract class UserInput
    {
        [Required, Description("Microsoft Entra user id or UPN.")] public string UserId { get; set; } = default!;
    }

    [Description("Review the email authentication method to add for this user.")]
    private sealed class AddEmailInput : UserInput
    {
        [Required, Description("Email address to register.")] public string EmailAddress { get; set; } = default!;
    }

    [Description("Review the phone authentication method to add for this user.")]
    private class AddPhoneInput : UserInput
    {
        [Required, Description("Phone number in E.164 format.")] public string PhoneNumber { get; set; } = default!;
        [Required, Description("Phone type: mobile, alternateMobile, office.")] public string PhoneType { get; set; } = default!;
    }

    [Description("Review the phone authentication method to update for this user.")]
    private sealed class UpdatePhoneInput : AddPhoneInput
    {
        [Required, Description("Phone method id.")] public string PhoneMethodId { get; set; } = default!;
    }

    [Description("Review the temporary access pass to create for this user.")]
    private sealed class AddTapInput : UserInput
    {
        [Required, Description("Lifetime in minutes (10-43200).")] public int LifetimeInMinutes { get; set; }
        [Required, Description("Whether the pass is usable once.")] public bool IsUsableOnce { get; set; }
        [Description("Optional UTC start date/time.")] public DateTimeOffset? StartDateTime { get; set; }
    }

    [Description("Review the change to SMS sign-in for this user.")]
    private sealed class SetPhoneSmsInput : UserInput
    {
        [Required, Description("Phone method id.")] public string PhoneMethodId { get; set; } = default!;
        [Required, Description("True enables SMS sign-in; false disables it.")] public bool EnableSmsSignIn { get; set; }
    }

    [Description("Review the password authentication method to reset for this user.")]
    private sealed class ResetPasswordInput : UserInput
    {
        [Required, Description("Password method id.")] public string PasswordMethodId { get; set; } = default!;
    }
}

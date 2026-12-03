using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphAuthenticationMethodsMe
{
    private const string Root = "me/authentication/";

    [Description("Add an email authentication method for the current user.")]
    [McpServerTool(Name = "graph_auth_me_add_email_method", Title = "Add my email auth method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_AddEmailMethod(
        [Description("Email address to register.")] string emailAddress,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new AddEmailInput { EmailAddress = emailAddress }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.EmailAddress);
        return (HttpMethod.Post, Root + "emailMethods", new { emailAddress = input.EmailAddress });
    }, cancellationToken);

    [Description("Add a phone authentication method for the current user.")]
    [McpServerTool(Name = "graph_auth_me_add_phone_method", Title = "Add my phone auth method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_AddPhoneMethod(
        [Description("Phone number in E.164 format.")] string phoneNumber,
        [Description("Phone type: mobile, alternateMobile, office.")] string phoneType,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new AddPhoneInput { PhoneNumber = phoneNumber, PhoneType = phoneType }, cancellationToken);
        return (HttpMethod.Post, Root + "phoneMethods", PhoneBody(input));
    }, cancellationToken);

    [Description("Update a phone authentication method for the current user.")]
    [McpServerTool(Name = "graph_auth_me_update_phone_method", Title = "Update my phone auth method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_UpdatePhoneMethod(
        [Description("Phone method id.")] string phoneMethodId,
        [Description("Phone number in E.164 format.")] string phoneNumber,
        [Description("Phone type: mobile, alternateMobile, office.")] string phoneType,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new UpdatePhoneInput
        {
            PhoneMethodId = phoneMethodId, PhoneNumber = phoneNumber, PhoneType = phoneType,
        }, cancellationToken);
        return (HttpMethod.Patch, Root + "phoneMethods/" + Segment(input.PhoneMethodId), PhoneBody(input));
    }, cancellationToken);

    [Description("Create a temporary access pass method for the current user.")]
    [McpServerTool(Name = "graph_auth_me_add_tap_method", Title = "Add my TAP auth method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_AddTemporaryAccessPassMethod(
        [Description("Lifetime in minutes (10-43200).")] int lifetimeInMinutes,
        [Description("Whether the pass is usable once.")] bool isUsableOnce,
        [Description("Optional UTC start date/time.")] DateTimeOffset? startDateTime,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new AddTapInput
        {
            LifetimeInMinutes = lifetimeInMinutes, IsUsableOnce = isUsableOnce, StartDateTime = startDateTime,
        }, cancellationToken, preserveOmittedValues: true);
        if (input.LifetimeInMinutes is < 10 or > 43200) throw new ValidationException("Lifetime must be between 10 and 43200 minutes.");
        return (HttpMethod.Post, Root + "temporaryAccessPassMethods", new
        {
            lifetimeInMinutes = input.LifetimeInMinutes, isUsableOnce = input.IsUsableOnce, startDateTime = input.StartDateTime,
        });
    }, cancellationToken);

    [Description("Enable or disable SMS sign-in on a current-user phone method.")]
    [McpServerTool(Name = "graph_auth_me_set_phone_sms_signin", Title = "Set my phone SMS sign-in", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_SetPhoneSmsSignin(
        [Description("Phone method id.")] string phoneMethodId,
        [Description("True enables SMS sign-in; false disables it.")] bool enableSmsSignIn,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var input = requestContext.Elicit(new SetPhoneSmsInput { PhoneMethodId = phoneMethodId, EnableSmsSignIn = enableSmsSignIn }, cancellationToken);
        var action = input.EnableSmsSignIn ? "enableSmsSignIn" : "disableSmsSignIn";
        return (HttpMethod.Post, $"{Root}phoneMethods/{Segment(input.PhoneMethodId)}/{action}", null);
    }, cancellationToken);

    [Description("Reset the current user's password method by setting a new password.")]
    [McpServerTool(Name = "graph_auth_me_reset_password_method", Title = "Reset my password auth method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_ResetPasswordMethod(
        [Description("Password method id.")] string passwordMethodId,
        [Description("New password value.")] string newPassword,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        // The existing tool argument is forwarded to Graph, never echoed in the form or request state.
        ArgumentException.ThrowIfNullOrEmpty(newPassword);
        var input = requestContext.Elicit(new ResetPasswordInput { PasswordMethodId = passwordMethodId }, cancellationToken,
            secretArgument: nameof(newPassword));
        return (HttpMethod.Post, $"{Root}passwordMethods/{Segment(input.PasswordMethodId)}/resetPassword", new { newPassword });
    }, cancellationToken);

    [Description("Delete one authentication method from the current user by method type segment and method id.")]
    [McpServerTool(Name = "graph_auth_me_delete_method", Title = "Delete my auth method", OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphAuthMe_DeleteMethod(
        [Description("Method segment: emailMethods, phoneMethods, fido2Methods, softwareOathMethods, temporaryAccessPassMethods, windowsHelloForBusinessMethods, platformCredentialMethods.")] string methodType,
        [Description("Authentication method id.")] string methodId,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Run(requestContext, () =>
    {
        var segment = methodType.Trim('/').ToLowerInvariant() switch
        {
            "emailmethods" => "emailMethods",
            "phonemethods" => "phoneMethods",
            "fido2methods" => "fido2Methods",
            "softwareoathmethods" => "softwareOathMethods",
            "temporaryaccesspassmethods" => "temporaryAccessPassMethods",
            "windowshelloforbusinessmethods" => "windowsHelloForBusinessMethods",
            "platformcredentialmethods" => "platformCredentialMethods",
            "microsoftauthenticatormethods" => "microsoftAuthenticatorMethods",
            _ => throw new ValidationException("This authentication method type is not supported for deletion."),
        };
        var path = $"{Root}{segment}/{Segment(methodId)}";
        requestContext.ConfirmDelete(methodId, cancellationToken, requestContext.ElicitationStateSuffix(targetId: path));
        return (HttpMethod.Delete, path, null);
    }, cancellationToken);

    private static string Segment(string id)
    {
        GraphToolSupport.ValidateId(id);
        if (id.IndexOfAny(['/', '\\', '%', '?', '#']) >= 0) throw new ValidationException("Invalid authentication method ID.");
        return Uri.EscapeDataString(id);
    }

    private static object PhoneBody(AddPhoneInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.PhoneNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.PhoneType);
        return new { phoneNumber = input.PhoneNumber, phoneType = input.PhoneType };
    }

    private static Task<CallToolResult> Run(RequestContext<CallToolRequestParams> context,
        Func<(HttpMethod Method, string Path, object? Body)> prepare, CancellationToken ct) => GraphToolSupport.WithExceptionCheck(async () =>
    {
        var (method, path, body) = prepare();
        var client = await context.Services!.GetRequiredService<GraphToolSession>().GetHttpAsync(ct);
        using var request = new HttpRequestMessage(method, MicrosoftGraphTools.Origin + "/beta/" + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new GraphToolException(GraphToolSupport.GraphFailure((int)response.StatusCode));
        var text = await response.Content.ReadAsStringAsync(ct);
        var result = string.IsNullOrWhiteSpace(text)
            ? JsonSerializer.SerializeToElement(new { method = method.Method, path, status = (int)response.StatusCode, message = "Operation completed successfully." })
            : JsonSerializer.Deserialize<JsonElement>(text);
        return new() { StructuredContent = result };
    });

    [Description("Input for adding an email authentication method for the current user.")]
    private sealed class AddEmailInput
    {
        [Required, Description("Email address to register as an authentication method.")]
        public string EmailAddress { get; set; } = default!;
    }

    [Description("Input for adding a phone authentication method for the current user.")]
    private class AddPhoneInput
    {
        [Required, Description("Phone number in E.164 format.")]
        public string PhoneNumber { get; set; } = default!;
        [Required, Description("Phone type: mobile, alternateMobile, office.")]
        public string PhoneType { get; set; } = default!;
    }

    [Description("Input for updating an existing phone authentication method.")]
    private sealed class UpdatePhoneInput : AddPhoneInput
    {
        [Required, Description("Identifier of the existing phone authentication method.")]
        public string PhoneMethodId { get; set; } = default!;
    }

    [Description("Input for creating a temporary access pass authentication method.")]
    private sealed class AddTapInput
    {
        [Required, Description("Lifetime in minutes (10-43200).")]
        public int LifetimeInMinutes { get; set; }
        [Required, Description("Whether the pass is usable only once.")]
        public bool IsUsableOnce { get; set; }
        [Description("Optional UTC start time.")]
        public DateTimeOffset? StartDateTime { get; set; }
    }

    [Description("Input for enabling or disabling SMS sign-in on a phone authentication method.")]
    private sealed class SetPhoneSmsInput
    {
        [Required, Description("Identifier of the phone authentication method.")]
        public string PhoneMethodId { get; set; } = default!;
        [Required, Description("True enables SMS sign-in; false disables it.")]
        public bool EnableSmsSignIn { get; set; }
    }

    [Description("Review the password method to reset for the current user.")]
    private sealed class ResetPasswordInput
    {
        [Required, Description("Identifier of the password authentication method.")]
        public string PasswordMethodId { get; set; } = default!;
    }
}

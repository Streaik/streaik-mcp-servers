using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphUserPhotos
{
    [Description("Get the current user's profile photo or another user's photo by optional userId as image.")]
    [McpServerTool(Title = "Get Microsoft user photo", Name = "graph_userphoto_get_photo", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> GraphUserPhoto_GetPhoto(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional Microsoft Entra user id or userPrincipalName to fetch another user's photo. Leave empty for current user.")]
        string? userId = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(async () =>
    {
        var session = requestContext.Services!.GetRequiredService<GraphToolSession>();
        var photo = await ReadPhotoAsync(session, userId, cancellationToken);
        return photo is null ? MissingPhoto(userId) : ImageContentBlock.FromBytes(photo.Bytes, photo.Mime).ToCallToolResult();
    });

    [Description("Get a Microsoft user photo, add its base64 payload into an HTML file placeholder (e.g. {userPhotoBase64}), and update that same HTML file in OneDrive/SharePoint.")]
    [McpServerTool(Title = "Add Microsoft user photo into HTML template", Name = "graph_userphoto_add_photo_to_html",
        OpenWorld = false, ReadOnly = false, Destructive = true)]
    public static Task<CallToolResult> GraphUserPhoto_AddPhotoToHtml(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("SharePoint/OneDrive URL of the HTML file that contains a placeholder like {userPhotoBase64}.")]
        string htmlFileUrl,
        [Description("Placeholder variable name to replace. You can pass either 'userPhotoBase64' or '{userPhotoBase64}'.")]
        string variableName,
        [Description("Optional Microsoft Entra user id or userPrincipalName to fetch another user's photo. Leave empty for current user.")]
        string? userId = null,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(async () =>
    {
        var input = requestContext.Elicit(new AddUserPhotoToHtmlInput
        {
            HtmlFileUrl = htmlFileUrl, VariableName = variableName, UserId = userId,
        }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.HtmlFileUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.VariableName);
        var placeholder = input.VariableName.Trim();
        if (placeholder.Length <= 2 || !placeholder.StartsWith('{') || !placeholder.EndsWith('}'))
            placeholder = $"{{{placeholder}}}";

        var session = requestContext.Services!.GetRequiredService<GraphToolSession>();
        var photo = await ReadPhotoAsync(session, input.UserId, cancellationToken);
        if (photo is null) return MissingPhoto(input.UserId);

        var token = await session.GetTokenAsync(cancellationToken);
        var files = requestContext.Services!.GetRequiredService<DelegatedFiles>();
        var target = await files.ResolveOfficeTargetAsync(input.HtmlFileUrl, token, cancellationToken);
        if (!target.Mime.Equals("text/html", StringComparison.OrdinalIgnoreCase) &&
            target.Name?.EndsWith(".html", StringComparison.OrdinalIgnoreCase) != true &&
            target.Name?.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) != true)
            throw new ValidationException("htmlFileUrl must point to an HTML file.");

        var html = new BinaryData(await files.ReadOfficeContentAsync(target, token, cancellationToken)).ToString();
        var updated = html.Replace(placeholder, $"data:{photo.Mime};base64,{Convert.ToBase64String(photo.Bytes)}", StringComparison.Ordinal);
        var link = await files.UpdateOfficeFileAsync(target, BinaryData.FromString(updated), token, cancellationToken);
        return link.ToCallToolResult();
    });

    private static async Task<UserPhoto?> ReadPhotoAsync(GraphToolSession session, string? userId, CancellationToken ct)
    {
        var subject = string.IsNullOrWhiteSpace(userId) ? "me" : $"users/{Uri.EscapeDataString(GraphToolSupport.ValidateId(userId))}";
        var client = await session.GetHttpAsync(ct);
        using var response = await client.GetAsync($"{MicrosoftGraphTools.Origin}/beta/{subject}/photo/$value", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var mime = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || mime.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
            throw new GraphToolException("Microsoft Graph did not return a supported profile photo.");
        return new(await response.Content.ReadAsByteArrayAsync(ct), mime);
    }

    private static CallToolResult MissingPhoto(string? userId) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"No profile photo found for {(string.IsNullOrWhiteSpace(userId) ? "current user" : $"user '{userId}'")}." }],
    };

    private sealed record UserPhoto(byte[] Bytes, string Mime);

    [Description("Please review the profile photo and the OneDrive or SharePoint HTML file to update.")]
    public sealed class AddUserPhotoToHtmlInput
    {
        [Required, JsonPropertyName("htmlFileUrl")] public string HtmlFileUrl { get; set; } = default!;
        [Required, JsonPropertyName("variableName")] public string VariableName { get; set; } = default!;
        [JsonPropertyName("userId")] public string? UserId { get; set; }
    }
}

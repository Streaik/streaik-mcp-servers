using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphProfileCardProperties
{
    private const string Path = "/beta/admin/people/profileCardProperties";

    [Description("Add an existing Microsoft Entra user property to the organization's Microsoft 365 profile card.")]
    [McpServerTool(Title = "Create Microsoft 365 profile card property", Name = "graph_profile_card_properties_create",
        Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphProfileCardProperties_Create(
        [Description("Microsoft Entra property name, for example costCenter or extension_{appId}_employeeNumber.")] string directoryPropertyName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional localized annotation label.")] string? displayName = null,
        [Description("BCP-47 language tag for displayName, for example en-US.")] string languageTag = "en-US",
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var input = requestContext.Elicit(new ProfileCardPropertyInput
        {
            DirectoryPropertyName = directoryPropertyName, DisplayName = displayName, LanguageTag = languageTag,
        }, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DirectoryPropertyName);
        return WriteAsync(requestContext, HttpMethod.Post, Path, new
        {
            directoryPropertyName = input.DirectoryPropertyName.Trim(),
            annotations = string.IsNullOrWhiteSpace(input.DisplayName) ? null : Annotations(input.DisplayName, input.LanguageTag),
        }, "Microsoft 365 profile card property created.", cancellationToken);
    });

    [Description("Update the localized annotation label of a Microsoft 365 profile card property.")]
    [McpServerTool(Title = "Update Microsoft 365 profile card property", Name = "graph_profile_card_properties_update",
        Destructive = false, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphProfileCardProperties_Update(
        [Description("Profile card property ID returned by Microsoft Graph.")] string propertyId,
        [Description("Localized annotation label.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("BCP-47 language tag for displayName, for example en-US.")] string languageTag = "en-US",
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var path = ItemPath(propertyId);
        var input = requestContext.Elicit(new ProfileCardAnnotationInput { DisplayName = displayName, LanguageTag = languageTag }, cancellationToken);
        return WriteAsync(requestContext, HttpMethod.Patch, path, new { annotations = Annotations(input.DisplayName, input.LanguageTag) },
            "Microsoft 365 profile card property updated.", cancellationToken);
    });

    [Description("Remove a configured property from the organization's Microsoft 365 profile card.")]
    [McpServerTool(Title = "Delete Microsoft 365 profile card property", Name = "graph_profile_card_properties_delete",
        Destructive = true, Idempotent = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphProfileCardProperties_Delete(
        [Description("Profile card property ID returned by Microsoft Graph.")] string propertyId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) => GraphToolSupport.WithExceptionCheck(() =>
    {
        var path = ItemPath(propertyId);
        return requestContext.ConfirmAndDeleteAsync<DeleteProfileCardPropertyInput>(propertyId, async ct =>
        {
            using var response = await SendAsync(requestContext, HttpMethod.Delete, path, null, ct);
            response.EnsureSuccessStatusCode();
        }, "Microsoft 365 profile card property deleted.", cancellationToken, exactMatch: true);
    });

    private static string ItemPath(string propertyId) => $"{Path}/{Uri.EscapeDataString(GraphToolSupport.ValidateId(propertyId))}";

    private static object Annotations(string displayName, string languageTag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageTag);
        var label = displayName.Trim();
        return new[] { new { displayName = label, localizations = new[] { new { languageTag = languageTag.Trim(), displayName = label } } } };
    }

    private static async Task<CallToolResult> WriteAsync(RequestContext<CallToolRequestParams> context,
        HttpMethod method, string path, object body, string success, CancellationToken ct)
    {
        using var response = await SendAsync(context, method, path, body, ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            return GraphToolSupport.Text(success);
        return new() { StructuredContent = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct) };
    }

    private static async Task<HttpResponseMessage> SendAsync(RequestContext<CallToolRequestParams> context,
        HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var client = await context.Services!.GetRequiredService<GraphToolSession>().GetHttpAsync(ct);
        using var request = new HttpRequestMessage(method, MicrosoftGraphTools.Origin + path);
        if (body is not null) request.Content = JsonContent.Create(body, options: GraphToolSupport.OutputJson);
        return await client.SendAsync(request, ct);
    }

    [Description("Please review the Microsoft 365 profile card property.")]
    public sealed class ProfileCardPropertyInput
    {
        [Required, JsonPropertyName("directoryPropertyName")] public string DirectoryPropertyName { get; set; } = default!;
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [Required, JsonPropertyName("languageTag")] public string LanguageTag { get; set; } = "en-US";
    }

    [Description("Please review the Microsoft 365 profile card annotation.")]
    public sealed class ProfileCardAnnotationInput
    {
        [Required, JsonPropertyName("displayName")] public string DisplayName { get; set; } = default!;
        [Required, JsonPropertyName("languageTag")] public string LanguageTag { get; set; } = "en-US";
    }

    [Description("Please confirm the profile card property ID to delete: {0}")]
    public sealed class DeleteProfileCardPropertyInput : IHasName
    {
        [Required, JsonPropertyName("name")] public string Name { get; set; } = default!;
    }
}

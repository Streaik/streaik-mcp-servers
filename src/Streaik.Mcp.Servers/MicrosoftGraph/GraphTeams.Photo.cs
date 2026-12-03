using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

public static partial class GraphTeams
{
    [Description("Set the photo of an existing Microsoft Team from an accessible SharePoint or OneDrive image URL. " +
        "The source image is downloaded through Microsoft Graph, converted to JPEG, and applied as the Team photo.")]
    [McpServerTool(Title = "Set Microsoft Team photo from URL", Name = "graph_teams_set_photo_from_url", Destructive = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphTeams_SetPhotoFromUrl(RequestContext<CallToolRequestParams> requestContext,
        [Description("ID of the Microsoft Team whose photo must be replaced.")] string? teamId = null,
        [Description("Absolute SharePoint or OneDrive URL of the source jpg image, e.g. https://contoso.sharepoint.com/sites/branding/Shared%20Documents/logo.jpg.")] string? logoUrl = null,
        CancellationToken cancellationToken = default) => WithExceptionCheck(() => requestContext.WithStructuredContent(async () =>
    {
        var input = requestContext.Elicit(new GraphSetTeamPhotoFromUrl { TeamId = teamId, LogoUrl = logoUrl }, cancellationToken);
        if (!Guid.TryParse(input.TeamId, out var id)) throw new ValidationException("teamId must be a valid Microsoft Team ID.");
        if (string.IsNullOrWhiteSpace(input.LogoUrl)) throw new ValidationException("logoUrl is required.");
        var services = requestContext.Services!;
        var session = services.GetRequiredService<GraphToolSession>();
        var token = await session.GetTokenAsync(cancellationToken);
        const int limit = 4 * 1024 * 1024;
        var source = await services.GetRequiredService<DelegatedFiles>().ReadOutlookFileAsync(input.LogoUrl, limit, token, cancellationToken);
        var encodedSharingUrl = "u!" + Convert.ToBase64String(Encoding.UTF8.GetBytes(input.LogoUrl)).TrimEnd('=').Replace('/', '_').Replace('+', '-');
        cancellationToken.ThrowIfCancellationRequested();
        using var bytes = SKData.CreateCopy(source.Bytes);
        using var codec = SKCodec.Create(bytes) ?? throw new ValidationException("The source file is not a supported image.");
        if (codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > 16_000_000)
            throw new ValidationException("The Teams photo exceeds the supported image dimensions.");
        using var bitmap = SKBitmap.Decode(codec) ?? throw new ValidationException("The source file is not a supported image.");
        using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90) ?? throw new ValidationException("The source image could not be converted to JPEG.");
        if (jpeg.Size > limit) throw new ValidationException("The JPEG exceeds the Microsoft Graph Team photo limit of 4 MB.");
        using var upload = jpeg.AsStream();
        using var content = new StreamContent(upload) { Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") } };
        var client = await session.GetHttpAsync(cancellationToken);
        using var response = await client.PutAsync($"{MicrosoftGraphTools.Origin}/beta/teams/{id:D}/photo/$value", content, cancellationToken);
        response.EnsureSuccessStatusCode();
        return new { input.TeamId, SourceLogoUrl = input.LogoUrl, EncodedSharingUrl = encodedSharingUrl, SourceFormat = codec.EncodedFormat.ToString(),
            UploadedFormat = "image/jpeg", BytesUploaded = upload.Length, Status = "Microsoft Team photo updated successfully." };
    }));

    [Description("Confirm replacing a Microsoft Team photo with an image from a SharePoint or OneDrive URL.")]
    private sealed class GraphSetTeamPhotoFromUrl
    {
        [JsonPropertyName("teamId"), Required]
        public string? TeamId { get; set; }
        [JsonPropertyName("logoUrl"), Required]
        public string? LogoUrl { get; set; }
    }
}

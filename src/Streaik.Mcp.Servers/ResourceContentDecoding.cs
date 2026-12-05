using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers.Content;
using DocumentDecoder = Streaik.Decoders.DocumentDecoder;
using DocumentText = Streaik.Decoders.DocumentText;

namespace Streaik.Mcp.Servers;

internal sealed class ResourceContentDecoding(IEnumerable<IContentDecoder> decoders, ILogger<ResourceContentDecoding> logger)
{
    internal const int MaxBlobBytes = DocumentDecoder.MaxInputBytes;
    private const int MaxEncodedBytes = ((MaxBlobBytes + 2) / 3) * 4;
    private readonly DocumentDecoder _decoder = decoders.Any()
        ? new(decoders.Select(decoder => new HostDecoderAdapter(decoder)))
        : DocumentDecoder.Default;

    internal static void AddServices(IServiceCollection services)
    {
        services.TryAddScoped<ResourceContentDecoding>();
        services.TryAddSingleton<IPdfResourceTextExtractor>(static _ => new PdfResourceTextExtractor());
    }

    internal static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> Filter(
        McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> next) => async (request, ct) =>
    {
        var page = ResourceReadPage.FromMetadata(request.Params?.Meta);
        var result = await next(request, ct);
        var decoding = request.Services!.GetRequiredService<ResourceContentDecoding>();
        return await CsvResourcePaging.TryApplyAsync(result, page, ct) ?? await decoding.DecodeAsync(result, ct);
    };

    internal async ValueTask<ReadResourceResult> DecodeAsync(ReadResourceResult result, CancellationToken ct)
    {
        ResourceContents[]? contents = null;
        for (var i = 0; i < result.Contents.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Contents[i] is BlobResourceContents blob && await TryDecodeAsync(blob, ct) is { } decoded)
            {
                contents ??= result.Contents.ToArray();
                contents[i] = new TextResourceContents { Uri = blob.Uri, MimeType = decoded.MimeType, Text = decoded.Text, Meta = blob.Meta };
            }
        }
        ct.ThrowIfCancellationRequested();

        // Handlers can reuse read results; don't mutate them or their entries.
        return contents is null ? result : new ReadResourceResult
        {
            Contents = contents,
            Meta = result.Meta?.DeepClone().AsObject(),
            CacheScope = result.CacheScope,
            TimeToLive = result.TimeToLive,
        };
    }

    private async ValueTask<Streaik.Decoders.DecodedContent?> TryDecodeAsync(BlobResourceContents blob, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(blob.MimeType, out var mediaType) || mediaType.MediaType is not { } type ||
            !_decoder.Supports(mediaType) || IsMcpAppHtml(type, mediaType)) return null;

        // The SDK's Blob holds Base64 bytes, not the underlying document.
        if (blob.Blob.Length is 0 or > MaxEncodedBytes) return null;

        try
        {
            return await _decoder.DecodeAsync(blob.DecodedData, mediaType, ct);
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            // Parser failures are a fallback, not a resource error. Don't log parser messages or document contents.
            logger.LogDebug("Could not decode a resource of media type {MediaType} ({ErrorType}).", type, e.GetType().Name);
            return null;
        }
    }

    private static bool IsMcpAppHtml(string type, MediaTypeHeaderValue mediaType) =>
        type.Equals("text/html", StringComparison.OrdinalIgnoreCase) && mediaType.Parameters.Any(parameter =>
            parameter.Name.Equals("profile", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parameter.Value?.Trim('"'), "mcp-app", StringComparison.OrdinalIgnoreCase));

    // Keep existing MCP host registrations working without a dependency from the decoder package to MCP.
    private sealed class HostDecoderAdapter(IContentDecoder decoder) : Streaik.Decoders.IContentDecoder
    {
        public IReadOnlyList<string> MediaTypes => decoder.MediaTypes;

        public async ValueTask<Streaik.Decoders.DecodedContent?> DecodeAsync(ReadOnlyMemory<byte> data, MediaTypeHeaderValue contentType,
            CancellationToken cancellationToken) =>
            await decoder.DecodeAsync(data, contentType, cancellationToken) is { } result ? new(result.Text, result.MimeType) : null;
    }

    private sealed class PdfResourceTextExtractor : IPdfResourceTextExtractor
    {
        private const int MaxPagedCharacters = 2 * 1024 * 1024;

        public string? Extract(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
            DocumentText.ExtractPdf(data, MaxPagedCharacters, cancellationToken);
    }
}

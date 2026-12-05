using System.Net.Http.Headers;

namespace Streaik.Mcp.Servers.Content;

/// <summary>Lets an MCP host override decoding for the specified media types.</summary>
public interface IContentDecoder
{
    /// <summary>Media types without parameters, matched case-insensitively.</summary>
    IReadOnlyList<string> MediaTypes { get; }

    /// <summary>Returns text and its media type, or null to keep the original bytes.</summary>
    ValueTask<DecodedContent?> DecodeAsync(ReadOnlyMemory<byte> data, MediaTypeHeaderValue contentType, CancellationToken cancellationToken);
}

public sealed record DecodedContent(string Text, string MimeType = "text/plain");

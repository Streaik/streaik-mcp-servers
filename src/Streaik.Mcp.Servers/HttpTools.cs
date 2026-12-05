using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Servers;

internal static class HttpTools
{
    private const int MaxPostBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly HashSet<string> PostHeaders = new(StringComparer.OrdinalIgnoreCase) { "Accept", "Authorization", "X-Api-Key" };

    [Description("Fetches a public accessible url.")]
    [McpServerTool(Title = "Fetch public URL", Idempotent = true, OpenWorld = true, ReadOnly = true)]
    public static async Task<CallToolResult> Http_FetchUrl(
        [Description("The url to fetch.")] string url,
        IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
    {
        var page = await FetchAsync(url, serviceProvider, cancellationToken);
        var result = await serviceProvider.GetRequiredService<ResourceContentDecoding>().DecodeAsync(
            new() { Contents = [page.AsBlob()] }, cancellationToken);
        return new() { Content = [.. result.Contents.Select(resource => new EmbeddedResourceBlock
        {
            Resource = resource is BlobResourceContents ? page.AsRawResource() : resource,
        })] };
    }

    [Description("Fetches raw HTML from a public accessible url.")]
    [McpServerTool(Title = "Fetch raw HTML from public URL", Idempotent = true, OpenWorld = true, ReadOnly = true)]
    public static async Task<IEnumerable<ContentBlock>> Http_FetchHtml(
        [Description("The url to fetch.")] string url,
        IServiceProvider serviceProvider,
        [Description("Css selector.")] string? cssSelector = null,
        [Description("Extract only a specific HTML attribute from matched nodes (e.g., href, src, value).")] string? attribute = null,
        [Description("Return only the inner text without HTML tags.")] bool textOnly = false,
        [Description("Limit the number of matches returned.")] int? maxMatches = null,
        CancellationToken cancellationToken = default)
    {
        if (cssSelector?.Length > 1024) throw new McpException("The CSS selector is too long.");
        var page = await FetchAsync(url, serviceProvider, cancellationToken);
        if (string.IsNullOrWhiteSpace(cssSelector)) return [new EmbeddedResourceBlock { Resource = page.AsRawResource() }];
        if (!page.IsHtml) return [];

        var doc = ParseHtml(page.AsText());
        IEnumerable<HtmlNode> matches;
        try { matches = doc.DocumentNode.QuerySelectorAll(cssSelector.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        { throw new McpException("Invalid or unsupported CSS selector."); }
        var output = new StringBuilder();
        var count = 0;
        var matched = false;
        foreach (var match in matches)
        {
            matched = true;
            if (maxMatches is { } limit && count >= Math.Max(0, limit)) break;
            count++;
            cancellationToken.ThrowIfCancellationRequested();
            var value = !string.IsNullOrWhiteSpace(attribute) ? match.GetAttributeValue(attribute, "") :
                textOnly ? match.InnerText : match.OuterHtml;
            if (value.Length == 0) continue;
            if (output.Length + value.Length + 1 > PublicWebResources.MaxBytes)
                throw new McpException("The CSS extraction exceeds the output limit. Use a narrower selector or limit the matches.");
            if (output.Length != 0) output.Append('\n');
            output.Append(value);
        }
        return matched ? [new TextContentBlock { Text = output.ToString() }] : [];
    }

    [Description("Sends an HTTP POST request to a public URL with optional headers and body.")]
    [McpServerTool(Title = "POST to public URL", Idempotent = false, OpenWorld = true, ReadOnly = false)]
    public static async Task<IEnumerable<ContentBlock>> Http_PostUrl(
        [Description("The URL to send the POST request to.")] string url,
        IServiceProvider serviceProvider,
        [Description("Body to send in the POST request (JSON or raw string).")] string? body = null,
        [Description("Optional headers as JSON (e.g., {\"Authorization\":\"Bearer xyz\"}).")] string? headers = null,
        [Description("MIME type of the body content (default: application/json).")] string? contentType = "application/json",
        [Description("If true, extracts readable text or JSON instead of raw HTML.")] bool parseResponse = true,
        CancellationToken cancellationToken = default)
    {
        var uri = PublicWebResources.RequirePublicUrl(url);
        var allowed = serviceProvider.GetRequiredService<IConfiguration>().GetSection("Mcp:Http:PostAllowedUrls").GetChildren();
        if (!allowed.Any(entry => PublicWebResources.TryHttps(entry.Value, out var candidate) && candidate.AbsoluteUri == uri.AbsoluteUri))
            throw new McpException("HTTP POST is disabled for this destination. Only operator-approved URLs are allowed.");

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        if (!string.IsNullOrEmpty(body))
        {
            if (Encoding.UTF8.GetByteCount(body) > MaxPostBytes) throw new McpException("The POST body exceeds the 1 MiB limit.");
            if (!MediaTypeHeaderValue.TryParse(contentType ?? "application/json", out var mediaType))
                throw new McpException("Invalid POST media type.");
            request.Content = new StringContent(body, Encoding.UTF8);
            mediaType.CharSet = "utf-8";
            request.Content.Headers.ContentType = mediaType;
        }
        AddPostHeaders(request, headers);

        using var limit = Deadline(cancellationToken);
        using var client = Client(serviceProvider);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        if (PublicWebResources.IsRedirect(response.StatusCode)) throw new McpException("Redirects are not allowed for HTTP POST.");
        var page = await ReadPageAsync(url, response.Content, limit.Token);
        var text = page.AsText();
        if (parseResponse && page.IsHtml) text = ParseHtml(text).DocumentNode.InnerText.Trim();
        else if (parseResponse && (page.MediaType == "application/json" || page.MediaType.EndsWith("+json", StringComparison.Ordinal)))
        {
            try { using var doc = JsonDocument.Parse(text); text = JsonSerializer.Serialize(doc.RootElement, Indented); }
            catch (JsonException) { /* Retain a non-JSON upstream response. */ }
        }
        return [new TextContentBlock { Text = text }];
    }

    internal static async ValueTask<ReadResourceResult> ReadCalcasaAsync(RequestContext<ReadResourceRequestParams> request, CancellationToken ct)
    {
        var url = request.Params?.Uri ?? "";
        if (!PublicWebResources.TryHttps(url, out var uri) || uri.IdnHost != "calcasa.nl" ||
            !(uri.AbsolutePath.StartsWith("/onderzoek/", StringComparison.Ordinal) || uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal)))
            throw new McpProtocolException("Supply a Calcasa research page or report URL.", McpErrorCode.ResourceNotFound);
        var page = await FetchAsync(url, request.Services!, ct);
        if (uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            // Old report URLs may redirect to the generic research index instead of serving the report.
            if (!page.Bytes.Span.StartsWith("%PDF-"u8))
                throw new McpProtocolException("This Calcasa URL no longer returns a PDF. Check the Calcasa research index for current reports.",
                    McpErrorCode.ResourceNotFound);
            return new() { Contents = [BlobResourceContents.FromBytes(page.Bytes, url, "application/pdf")] };
        }
        return new() { Contents = [page.AsBlob()] };
    }

    private static async Task<Page> FetchAsync(string url, IServiceProvider services, CancellationToken ct)
    {
        var uri = PublicWebResources.RequirePublicUrl(url);
        using var limit = Deadline(ct);
        using var client = Client(services);
        using var response = await PublicWebResources.GetPublicAsync(client, uri, limit.Token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new McpProtocolException("The upstream resource was not found.", McpErrorCode.ResourceNotFound);
        if (!response.IsSuccessStatusCode) throw new McpException($"The public resource returned HTTP {(int)response.StatusCode}.");
        return await ReadPageAsync(url, response.Content, limit.Token);
    }

    private static async Task<Page> ReadPageAsync(string url, HttpContent content, CancellationToken ct) =>
        new(url, content.Headers.ContentType, await PublicWebResources.ReadBytesAsync(content, PublicWebResources.MaxBytes, ct));

    private static HttpClient Client(IServiceProvider services) =>
        services.GetRequiredService<IHttpClientFactory>().CreateClient(PublicWebResources.ClientName);

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        return limit;
    }

    private static HtmlDocument ParseHtml(string text)
    {
        var doc = new HtmlDocument { OptionFixNestedTags = true, OptionAutoCloseOnEnd = true, OptionMaxNestedChildNodes = 256 };
        doc.LoadHtml(text);
        return doc;
    }

    private static void AddPostHeaders(HttpRequestMessage request, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        if (json.Length > 8192) throw new McpException("The POST headers exceed the size limit.");
        Dictionary<string, string>? headers;
        try { headers = JsonSerializer.Deserialize<Dictionary<string, string>>(json); }
        catch (JsonException) { throw new McpException("POST headers must be a JSON object with string values."); }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers ?? [])
        {
            if (!PostHeaders.Contains(name) || !seen.Add(name) || value is null || value.Any(char.IsControl))
                throw new McpException("Only Accept, Authorization, and X-Api-Key may be supplied as POST headers.");
            try { request.Headers.Add(name, value); }
            catch (FormatException) { throw new McpException("Invalid POST header value."); }
        }
    }

    private sealed record Page(string Url, MediaTypeHeaderValue? Type, ReadOnlyMemory<byte> Bytes)
    {
        internal string MediaType => Type?.MediaType?.ToLowerInvariant() ?? "application/octet-stream";
        internal bool IsHtml => MediaType == "text/html";
        internal BlobResourceContents AsBlob() => BlobResourceContents.FromBytes(Bytes, Url, Type?.ToString() ?? MediaType);
        internal ResourceContents AsRawResource() => MediaType.StartsWith("text/", StringComparison.Ordinal) ||
            MediaType is "application/json" or "application/xml" || MediaType.EndsWith("+json", StringComparison.Ordinal) ||
            MediaType.EndsWith("+xml", StringComparison.Ordinal)
            ? new TextResourceContents { Uri = Url, MimeType = MediaType, Text = AsText() } : AsBlob();

        internal string AsText()
        {
            var encoding = Encoding.UTF8;
            if (Type?.CharSet?.Trim('"') is { Length: > 0 } charset)
            {
                try { encoding = Encoding.GetEncoding(charset); }
                catch (ArgumentException) { }
            }
            using var stream = new MemoryStream(Bytes.ToArray(), writable: false);
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }
}

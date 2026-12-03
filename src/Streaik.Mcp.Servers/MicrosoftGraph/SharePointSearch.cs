using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Beta.Models;
using Microsoft.Graph.Beta.Search.Query;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class SharePointSearch
{
    [Description("Search Microsoft 365 content and return raw Microsoft search results")]
    [McpServerTool(Name = "sharepoint_search", Title = "Search Microsoft 365 content raw", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Search([Description("Search query")] string query, RequestContext<CallToolRequestParams> requestContext,
        [Description("Page size")] int pageSize = 10, CancellationToken cancellationToken = default) => requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(query);
            if (pageSize is < 1 or > 500) throw new ArgumentException("Page size must be between 1 and 500.");
            EntityType?[][] groups = [[EntityType.Message, EntityType.ChatMessage], [EntityType.DriveItem, EntityType.ListItem], [EntityType.Site], [EntityType.Person]];
            using var throttle = new SemaphoreSlim(2);
            var batches = await Task.WhenAll(groups.Select(async group =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    var response = await client.Search.Query.PostAsQueryPostResponseAsync(new QueryPostRequestBody
                    {
                        Requests = [new() { EntityTypes = [.. group], Query = new() { QueryString = query }, From = 0, Size = pageSize }],
                    }, cancellationToken: cancellationToken);
                    return response?.Value?.SelectMany(result => result.HitsContainers ?? []).SelectMany(container => container.Hits ?? []).ToArray() ?? [];
                }
                finally { throttle.Release(); }
            }));
            var results = batches.SelectMany(batch => batch).OrderBy(hit => hit.Rank).Select(MapHit).OfType<SearchResult>().Take(pageSize).ToArray();
            return new { Results = results };
        }));

    [Description("Read a Microsoft 365 search result")]
    [McpServerTool(Name = "sharepoint_read_search_result", Title = "Read a Microsoft 365 search result", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Read([Description("Url to the search result item")] string url, RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional opaque pagination cursor returned by a previous read.")] string? cursor = null,
        [Description("Optional maximum number of lines to return for text-based resources. Defaults to 100.")] int? limit = null,
        CancellationToken cancellationToken = default) => Execute(async () =>
        {
            var contents = await ReadAsync(requestContext.Services!, url, cancellationToken);
            var start = cursor?.StartsWith("line:", StringComparison.OrdinalIgnoreCase) == true &&
                int.TryParse(cursor.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : 0;
            var remaining = Math.Clamp(limit ?? 100, 1, 1000);
            if (contents.All(item => item is TextResourceContents))
            {
                var page = new List<TextResourceContents>();
                var total = 0;
                var consumed = 0;
                foreach (var item in contents.Cast<TextResourceContents>())
                {
                    var lines = item.Text.ReplaceLineEndings("\n").Split('\n');
                    var local = Math.Clamp(start - total, 0, lines.Length);
                    total += lines.Length;
                    var count = Math.Min(remaining, lines.Length - local);
                    if (count == 0) continue;
                    page.Add(new() { Uri = item.Uri, MimeType = item.MimeType, Text = string.Join('\n', lines, local, count) });
                    remaining -= count;
                    consumed += count;
                }
                if (start + consumed < total)
                    foreach (var item in page) item.Meta = new() { ["nextCursor"] = $"line:{start + consumed}" };
                contents = page;
            }
            return new() { Content = contents.Select(item => (ContentBlock)new EmbeddedResourceBlock { Resource = item }).ToArray() };
        });

    [Description("Executes a prompt on Microsoft 365 search results")]
    [McpServerTool(Name = "sharepoint_prompt_search_results", Title = "Executes a prompt on Microsoft 365 search results", Destructive = false, Idempotent = true, OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Prompt([Description("Prompt to execute on the search results")] string prompt,
        [Description("List of urls to the search result items")] string urlList,
        RequestContext<CallToolRequestParams> requestContext, CancellationToken cancellationToken = default) => Execute(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
            if (prompt.Length > 16_384) throw new ArgumentException("The prompt is too long.");
            var urls = urlList.Split(['\n', ',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (urls.Length is < 1 or > 16) throw new ArgumentException("Supply between 1 and 16 Microsoft 365 URLs.");
            var services = requestContext.Services!;
            var model = services.GetRequiredService<SharePointPromptModel>();
            model.EnsureConfigured();
            var facts = new StringBuilder();
            foreach (var url in urls)
            {
                var contents = await ReadAsync(services, url, cancellationToken);
                foreach (var content in contents)
                {
                    if (content is not TextResourceContents { Text: { } text }) throw new ArgumentException("A search result could not be converted to text.");
                    if (facts.Length + text.Length > 256_000) throw new ArgumentException("The retrieved text exceeds the prompt size limit.");
                    if (facts.Length > 0) facts.Append("\n\n");
                    facts.Append(text);
                }
            }
            return GraphToolSupport.Text(await model.RunAsync(prompt, facts.ToString(), cancellationToken));
        });

    private static async Task<IReadOnlyList<ResourceContents>> ReadAsync(IServiceProvider services, string url, CancellationToken ct)
    {
        var result = await services.GetRequiredService<GraphWorkspaceContent>().ReadAsync(url, sharePoint: true, ct);
        return (await services.GetRequiredService<ResourceContentDecoding>().DecodeAsync(result, ct)).Contents.ToArray();
    }

    private static Task<CallToolResult> Execute(Func<Task<CallToolResult>> execute) => GraphToolSupport.WithExceptionCheck(async () =>
    {
        try { return await execute(); }
        catch (McpProtocolException ex) { throw new GraphToolException(ex.Message); }
    });

    private static SearchResult? MapHit(SearchHit hit)
    {
        var (title, source) = hit.Resource switch
        {
            DriveItem item => (item.Name, item.WebUrl),
            Contact contact => (contact.DisplayName, contact.EmailAddresses?.FirstOrDefault()?.Address),
            Message message => (message.Subject, message.WebLink),
            Event calendarEvent => (calendarEvent.Subject, calendarEvent.WebLink),
            ListItem item => (ListTitle(item), item.WebUrl),
            _ => (null, null),
        };
        return string.IsNullOrEmpty(source) ? null : new("search_result", title ?? "", source,
            [new("text", hit.Summary ?? "")], new(true));
    }

    private static string? ListTitle(ListItem item)
    {
        if (item.Fields?.AdditionalData.TryGetValue("Title", out var title) == true && title is not null) return title.ToString();
        if ((item.AdditionalData.TryGetValue("title", out title) || item.AdditionalData.TryGetValue("Title", out title)) && title is not null) return title.ToString();
        return item.Id;
    }

    private sealed record SearchResult(string Type, string Title, string Source, SearchText[] Content, Citations Citations);
    private sealed record SearchText(string Type, string Text);
    private sealed record Citations(bool Enabled);
}

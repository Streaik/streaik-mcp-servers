using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphCopilot
{
    private const string Root = MicrosoftGraphTools.Origin + "/beta/copilot/";

    [Description("Chat with Microsoft 365 Copilot through the streamed Microsoft Graph Chat API, with optional timezone and web grounding.")]
    [McpServerTool(Title = "Microsoft 365 Copilot Chat", Name = "graph_copilot_chat", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Graph_CopilotChat(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The prompt to send to Microsoft 365 Copilot")] string prompt,
        [Description("IANA timezone identifier (e.g. Europe/Amsterdam)")] string timeZone = "Europe/Amsterdam",
        [Description("Include Web search grounding. When disabled, only Microsoft (OneDrive and SharePoint) company grounding will be used.")] bool? isWebEnabled = true,
        CancellationToken cancellationToken = default) => Run(requestContext, async () =>
    {
        var input = requestContext.Elicit(new ChatInput { Prompt = prompt, TimeZone = timeZone, IsWebEnabled = isWebEnabled },
            cancellationToken, preserveOmittedValues: true);
        var client = await GetClientAsync(requestContext, cancellationToken);
        var conversation = await PostJsonAsync(client, "conversations", new { }, cancellationToken);
        if (conversation.ValueKind != JsonValueKind.Object || !conversation.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw new GraphToolException("Microsoft Copilot did not return a conversation ID.");

        var conversationId = Uri.EscapeDataString(GraphToolSupport.ValidateId(id.GetString()!));
        using var request = new HttpRequestMessage(HttpMethod.Post, Root + $"conversations/{conversationId}/chatOverStream")
        {
            Content = JsonContent.Create(new
            {
                message = new { text = input.Prompt },
                locationHint = new { timeZone = input.TimeZone },
                contextualResources = new { webContext = new { isWebEnabled = input.IsWebEnabled } },
            }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccess(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await ReadConversationAsync(stream, requestContext, input.Prompt, cancellationToken);
    });

    [Description("Retrieve Microsoft 365 Copilot semantic search results using the Microsoft Graph Retrieval API.")]
    [McpServerTool(Title = "Microsoft 365 Copilot Retrieval", Name = "graph_copilot_retrieval", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Graph_CopilotRetrieval(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The semantic search query")] string query,
        [Description("Indicates whether extracts should be retrieved from SharePoint, OneDrive, or Copilot connectors. Acceptable values are sharePoint, oneDriveBusiness, and externalItem.")] string dataSource = "sharePoint",
        [Description("The number of results that are returned in the response. Must be between 1 and 25.")] int? maximumNumberOfResults = null,
        [Description("Optional KQL filterExpression (e.g. path:\"https://contoso.sharepoint.com/sites/HR/\")")] string? filterExpression = null,
        CancellationToken cancellationToken = default) => Run(requestContext, async () =>
    {
        var input = requestContext.Elicit(new RetrievalInput
        {
            Query = query, DataSource = dataSource, MaximumNumberOfResults = maximumNumberOfResults, FilterExpression = filterExpression,
        }, cancellationToken, preserveOmittedValues: true);
        return await RetrieveAsync(requestContext, input.Query, input.DataSource, input.MaximumNumberOfResults, input.FilterExpression, cancellationToken);
    });

    [Description("Perform Microsoft 365 Copilot hybrid search (semantic + lexical) via Microsoft Graph.")]
    [McpServerTool(Title = "Microsoft 365 Copilot Search", Name = "graph_copilot_search", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Graph_CopilotSearch(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Natural language query")] string query,
        [Description("Number of results (1-100)")] int? pageSize = null,
        [Description("Optional KQL filter expression (path-based etc.)")] string? filterExpression = null,
        [Description("Include OneDrive results")] bool includeOneDrive = true,
        [Description("Include SharePoint results")] bool includeSharePoint = true,
        CancellationToken cancellationToken = default) => Run(requestContext, async () =>
    {
        var input = requestContext.Elicit(new SearchInput
        {
            Query = query, PageSize = pageSize, FilterExpression = filterExpression,
            IncludeOneDrive = includeOneDrive, IncludeSharePoint = includeSharePoint,
        }, cancellationToken, preserveOmittedValues: true);
        var sources = new Dictionary<string, object>();
        if (input.IncludeOneDrive) sources["oneDrive"] = BuildSource(input.FilterExpression);
        if (input.IncludeSharePoint) sources["sharePoint"] = BuildSource(input.FilterExpression);
        var client = await GetClientAsync(requestContext, cancellationToken);
        return await PostJsonAsync(client, "search", new
        {
            query = input.Query, pageSize = Math.Clamp(input.PageSize ?? 25, 1, 100), dataSources = sources,
        }, cancellationToken);
    });

    internal static Task<CallToolResult> Run(RequestContext<CallToolRequestParams> context, Func<Task<JsonElement>> execute) =>
        GraphToolSupport.WithExceptionCheck(() => context.WithStructuredContent(execute));

    internal static async Task<JsonElement> RetrieveAsync(RequestContext<CallToolRequestParams> context, string query, string dataSource,
        int? maximumNumberOfResults, string? filterExpression, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["queryString"] = query,
            ["dataSource"] = dataSource,
            ["maximumNumberOfResults"] = Math.Clamp(maximumNumberOfResults ?? 10, 1, 25),
            ["resourceMetadata"] = new[] { "title", "author" },
        };
        if (!string.IsNullOrWhiteSpace(filterExpression)) body["filterExpression"] = filterExpression;
        var client = await GetClientAsync(context, ct);
        return await PostJsonAsync(client, "retrieval", body, ct);
    }

    private static Dictionary<string, object> BuildSource(string? filterExpression)
    {
        var source = new Dictionary<string, object> { ["resourceMetadataNames"] = new[] { "title", "author" } };
        if (!string.IsNullOrWhiteSpace(filterExpression)) source["filterExpression"] = filterExpression;
        return source;
    }

    private static Task<HttpClient> GetClientAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct) =>
        context.Services!.GetRequiredService<GraphToolSession>().GetHttpAsync(ct);

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string path, object body, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(Root + path, body, ct);
        EnsureSuccess(response);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new GraphToolException(GraphToolSupport.GraphFailure((int)response.StatusCode));
    }

    private static async Task<JsonElement> ReadConversationAsync(Stream stream, RequestContext<CallToolRequestParams> context,
        string prompt, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var data = new StringBuilder();
        JsonElement? lastConversation = null;
        string? lastText = null;
        var progress = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) await FlushEventAsync();
            else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (data.Length != 0) data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart());
            }
        }
        await FlushEventAsync();
        return lastConversation ?? throw new GraphToolException("Microsoft Copilot did not return a valid conversation response.");

        async Task FlushEventAsync()
        {
            var payload = data.ToString().Trim();
            data.Clear();
            if (payload.Length == 0 || payload.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) return;
            JsonElement chunk;
            try { chunk = JsonElement.Parse(payload); }
            catch (JsonException) { return; }
            if (chunk.ValueKind != JsonValueKind.Object) return;
            lastConversation = chunk;

            if (context.Params?.ProgressToken is not { } token || ExtractAssistantText(chunk, prompt) is not { } text || text == lastText)
                return;
            lastText = text;
            await context.Server.SendNotificationAsync("notifications/progress", new ProgressNotificationParams
            {
                ProgressToken = token, Progress = new() { Progress = ++progress, Message = text },
            }, cancellationToken: ct);
        }
    }

    private static string? ExtractAssistantText(JsonElement conversation, string prompt)
    {
        if (!conversation.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) return null;
        foreach (var message in messages.EnumerateArray().Reverse())
            if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("text", out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
                !string.IsNullOrWhiteSpace(text) && text != prompt)
                return text;
        return null;
    }

    [Description("Review the prompt and grounding settings to send to Microsoft 365 Copilot.")]
    private sealed class ChatInput
    {
        [Required] public string Prompt { get; set; } = default!;
        [Description("IANA timezone identifier.")] public string TimeZone { get; set; } = default!;
        [Description("Include web search grounding.")] public bool? IsWebEnabled { get; set; }
    }

    [Description("Review the Microsoft 365 Copilot retrieval request.")]
    private sealed class RetrievalInput : SharePointRetrievalInput
    {
        [Description("Use sharePoint, oneDriveBusiness, or externalItem.")] public string DataSource { get; set; } = default!;
    }

    [Description("Review the Microsoft 365 Copilot search request.")]
    private sealed class SearchInput
    {
        [Required] public string Query { get; set; } = default!;
        [Description("Number of results (1-100).")] public int? PageSize { get; set; }
        [Description("Optional KQL filter expression.")] public string? FilterExpression { get; set; }
        public bool IncludeOneDrive { get; set; }
        public bool IncludeSharePoint { get; set; }
    }

    [Description("Review the Microsoft 365 Copilot SharePoint retrieval request.")]
    internal class SharePointRetrievalInput
    {
        [Required] public string Query { get; set; } = default!;
        [Description("Number of results (1-25).")] public int? MaximumNumberOfResults { get; set; }
        [Description("Optional KQL filter expression.")] public string? FilterExpression { get; set; }
    }
}

internal static class GraphCopilotSharePointRetrieval
{
    [Description("Retrieve Microsoft 365 Copilot semantic search results using the Microsoft Graph SharePoint Retrieval API.")]
    [McpServerTool(Title = "Microsoft 365 Copilot SharePoint Retrieval", Name = "graph_copilot_sharepoint_retrieval", OpenWorld = false, ReadOnly = true)]
    public static Task<CallToolResult> Graph_CopilotSharePointRetrieval(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The semantic search query")] string query,
        [Description("The number of results that are returned in the response. Must be between 1 and 25.")] int? maximumNumberOfResults = null,
        [Description("Optional KQL filterExpression (e.g. path:\"https://contoso.sharepoint.com/sites/HR/\")")] string? filterExpression = null,
        CancellationToken cancellationToken = default) => GraphCopilot.Run(requestContext, async () =>
    {
        var input = requestContext.Elicit(new GraphCopilot.SharePointRetrievalInput
        {
            Query = query, MaximumNumberOfResults = maximumNumberOfResults, FilterExpression = filterExpression,
        }, cancellationToken, preserveOmittedValues: true);
        return await GraphCopilot.RetrieveAsync(requestContext, input.Query, "sharePoint", input.MaximumNumberOfResults,
            input.FilterExpression, cancellationToken);
    });
}

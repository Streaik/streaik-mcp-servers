using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal sealed class SharePointPromptModel(IHttpClientFactory clients, IConfiguration config)
{
    internal const string ClientName = "StreaikMcpSharePointPrompt";
    private const string Config = "Mcp:SharePointPrompt:";

    internal static void AddServices(IServiceCollection services)
    {
        services.AddScoped<SharePointPromptModel>();
        services.AddHttpClient(ClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(2);
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    }

    internal void EnsureConfigured() => _ = Key();

    internal async Task<string> RunAsync(string question, string facts, CancellationToken ct)
    {
        var prompt = McpCatalog.Servers["sharepoint"].Capabilities.GetProperty("prompts").EnumerateArray()
            .First(item => item.GetProperty("template").GetProperty("name").GetString() == "extract-with-facts").GetProperty("prompt").GetString()!;
        var input = Regex.Replace(prompt, "\\{(facts|question)\\}", match => match.Groups[1].Value == "facts" ? facts : question);
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses")
        {
            Content = JsonContent.Create(new { model = config[Config + "Model"] ?? "gpt-6-luna", input, store = false, reasoning = new { effort = "medium" } }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key());
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        { throw new GraphToolException("The SharePoint prompt model could not be reached."); }
        using (response)
        {
            if (!response.IsSuccessStatusCode) throw new GraphToolException($"The SharePoint prompt model rejected the request (HTTP {(int)response.StatusCode}).");
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var output = GraphWorkspaceContent.Property(json.RootElement, "output");
            var text = string.Join("\n", Elements(output).SelectMany(item => Elements(GraphWorkspaceContent.Property(item, "content")))
                .Where(block => GraphWorkspaceContent.Value(block, "type") == "output_text").Select(block => GraphWorkspaceContent.Value(block, "text")));
            return string.IsNullOrWhiteSpace(text) ? throw new GraphToolException("The SharePoint prompt model returned no answer.") : text;
        }
    }

    private static IEnumerable<JsonElement> Elements(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];
    private string Key() => config[Config + "ApiKey"] is { } key && !string.IsNullOrWhiteSpace(key) ? key
        : throw new GraphToolException("The host has not configured a model for SharePoint prompt execution.");
}

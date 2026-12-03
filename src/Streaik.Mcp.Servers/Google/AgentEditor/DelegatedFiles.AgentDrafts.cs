using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Streaik.Mcp.Servers;

internal sealed partial class DelegatedFiles
{
    internal async Task<string> GetAgentDraftDriveAsync(CancellationToken ct) =>
        Id(await JsonAsync(HttpMethod.Get, new Uri(Graph, "v1.0/me/drive?$select=id"), ct));

    internal async Task<IReadOnlyList<(string Name, string? WebUrl)>> ListAgentDraftFoldersAsync(string drive, string path, CancellationToken ct)
    {
        if (await FindAgentDraftItemAsync(drive, path, ct) is not { } folder) return [];
        var initial = new Uri(Graph, $"v1.0/drives/{drive}/items/{Id(folder)}/children?$select=id,name,webUrl,folder");
        var results = new List<(string Name, string? WebUrl)>();
        var next = initial;
        for (var page = 0; page < 100; page++)
        {
            if (!SameGraphPath(next, initial)) throw new DelegatedFileException("Invalid draft folder continuation.");
            var json = await JsonAsync(HttpMethod.Get, next, ct);
            foreach (var item in json.GetProperty("value").EnumerateArray())
                if (IsObject(item, "folder") && Value(item, "name") is { } name) results.Add((name, Value(item, "webUrl")));
            if (Value(json, "@odata.nextLink") is not { } link) return results;
            if (!Uri.TryCreate(link, UriKind.Absolute, out next!)) throw new DelegatedFileException("Invalid draft folder continuation.");
        }
        throw new DelegatedFileException("The draft folder listing exceeds the page limit.");
    }

    internal async Task<JsonElement?> FindAgentDraftItemAsync(string drive, string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, DraftItemUri(drive, path), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        DemandSuccess(response);
        using var json = JsonDocument.Parse(await ImageInputs.ReadBoundedAsync(response.Content, 512 * 1024, ct));
        return json.RootElement.Clone();
    }

    internal async Task<byte[]?> ReadAgentDraftAsync(string drive, string path, CancellationToken ct)
    {
        if (await FindAgentDraftItemAsync(drive, path, ct) is not { } item) return null;
        if (!IsObject(item, "file")) throw new DelegatedFileException("Expected an agent.json file.");
        return await DownloadAsync(drive, Id(item), AgentFileInputs.MaxBytes, ct);
    }

    internal async Task WriteAgentDraftAsync(string drive, string path, byte[] data, CancellationToken ct, bool create = false)
    {
        if (data.Length > AgentFileInputs.MaxBytes) throw new DelegatedFileException("The agent draft exceeds the size limit.");
        if (create)
        {
            var parts = path.Trim('/').Split('/');
            var rootId = await CreateDraftFolderAsync(drive, "root/children", parts[0], $"/{parts[0]}", true, ct);
            await CreateDraftFolderAsync(drive, $"items/{rootId}/children", parts[1], $"/{parts[0]}/{parts[1]}", false, ct);
        }
        using var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await SendAsync(HttpMethod.Put, new Uri(DraftItemUri(drive, path).AbsoluteUri + ":/content"), ct, content);
        DemandSuccess(response);
    }

    internal async Task DeleteAgentDraftAsync(string drive, string path, CancellationToken ct)
    {
        if (await FindAgentDraftItemAsync(drive, path, ct) is not { } folder) return;
        if (!IsObject(folder, "folder")) throw new DelegatedFileException("Expected a Google Agent draft folder.");
        using var response = await SendAsync(HttpMethod.Delete, new Uri(Graph, $"v1.0/drives/{drive}/items/{Id(folder)}"), ct);
        if (response.StatusCode != HttpStatusCode.NotFound) DemandSuccess(response);
    }

    private async Task<string> CreateDraftFolderAsync(string drive, string children, string name, string path, bool reuse, CancellationToken ct)
    {
        if (reuse && await FindAgentDraftItemAsync(drive, path, ct) is { } existing && IsObject(existing, "folder")) return Id(existing);
        using var content = JsonContent.Create(new Dictionary<string, object>
        {
            ["name"] = name, ["folder"] = new { }, ["@microsoft.graph.conflictBehavior"] = "fail",
        });
        using var response = await SendAsync(HttpMethod.Post, new Uri(Graph, $"v1.0/drives/{drive}/{children}"), ct, content);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            if (reuse && await FindAgentDraftItemAsync(drive, path, ct) is { } found && IsObject(found, "folder")) return Id(found);
            throw new DelegatedFileException("A file or folder already exists at the draft location.");
        }
        DemandSuccess(response);
        using var json = JsonDocument.Parse(await ImageInputs.ReadBoundedAsync(response.Content, 512 * 1024, ct));
        return Id(json.RootElement);
    }

    private static Uri DraftItemUri(string drive, string path) => new(Graph,
        $"v1.0/drives/{drive}/root:/{string.Join('/', path.Trim('/').Split('/').Select(Uri.EscapeDataString))}");
}

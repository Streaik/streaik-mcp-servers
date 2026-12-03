using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.Servers.Anthropic;

internal static class AnthropicInputs
{
    internal const string ClientName = "mcp-anthropic-input";
    private const int MaxSchemaBytes = 256 * 1024;
    private const int MaxSkillBytes = 8 * 1024 * 1024;
    private const int MaxSkillFiles = 64;

    internal static Task<byte[]> ReadSchemaAsync(IServiceProvider services, string link, CancellationToken ct)
    {
        var uri = ParseLink(link);
        return IsMicrosoftLink(uri)
            ? services.GetRequiredService<DelegatedFiles>().ReadMicrosoftFileAsync(uri, MaxSchemaBytes, ct)
            : ReadPublicAsync(services, uri, MaxSchemaBytes, ct);
    }

    internal static async Task<IReadOnlyList<SkillFile>> ReadSkillAsync(IServiceProvider services, string link, CancellationToken ct)
    {
        var uri = ParseLink(link);
        if (IsMicrosoftLink(uri)) return await services.GetRequiredService<DelegatedFiles>().ReadSkillFolderAsync(link, ct);

        var bytes = await ReadPublicAsync(services, uri, MaxSkillBytes, ct);
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxSkillFiles * 4) throw new ArgumentException("The skill ZIP has too many entries.");

        var files = new List<SkillFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0L;
        foreach (var entry in archive.Entries)
        {
            if (entry.Name.Length == 0) continue; // Directory entry. Never extract anything to disk.
            var name = entry.FullName;
            var segments = name.Split('/');
            if (segments.Length > 16 || name.Length > 512 || name.Any(char.IsControl) || name.Contains('\\') || name.Contains(':') ||
                segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Trim() != segment) || !names.Add(name))
                throw new ArgumentException("The skill ZIP contains an invalid or duplicate file path.");
            if (files.Count == MaxSkillFiles || entry.Length < 0 || entry.Length > MaxSkillBytes - total)
                throw new ArgumentException("The skill ZIP exceeds the file count or 8 MiB unpacked size limit.");

            using var content = new StreamContent(entry.Open());
            var payload = await ImageInputs.ReadBoundedAsync(content, MaxSkillBytes - (int)total, ct);
            total += payload.Length;
            files.Add(new(name, "application/octet-stream", payload));
        }

        var root = files.Any(file => file.Path.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase));
        var firstFolder = files.FirstOrDefault()?.Path.Split('/')[0];
        if (!root && (firstFolder is null || !files.All(file => file.Path.StartsWith(firstFolder + "/", StringComparison.Ordinal)) ||
            !files.Any(file => file.Path.Equals(firstFolder + "/SKILL.md", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("The skill ZIP must contain a top-level SKILL.md, optionally inside a single root folder.");
        return root ? files.Select(file => file with { Path = "skill/" + file.Path }).ToArray() : files;
    }

    private static async Task<byte[]> ReadPublicAsync(IServiceProvider services, Uri uri, int limit, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var hosts = config.GetSection("Mcp:AnthropicInputHosts").Get<string[]>() ?? [];
        if (!hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Use an HTTPS URL on a configured Anthropic input host, or a Microsoft link in delegated mode.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode) throw new ArgumentException("Could not read the Anthropic input file from its host.");
        return await ImageInputs.ReadBoundedAsync(response.Content, limit, timeout.Token);
    }

    private static Uri ParseLink(string value) => value.Length <= 4096 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.IsDefaultPort && uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        ? uri : throw new ArgumentException("An HTTPS source URL is required.");

    private static bool IsMicrosoftLink(Uri uri) => DelegatedFiles.IsMicrosoftHost(uri) || uri.IdnHost is "onedrive.live.com" or "graph.microsoft.com";

    internal static void ValidateSchemaReferences(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var (name, value) in obj)
            {
                if ((name.Equals("$ref", StringComparison.OrdinalIgnoreCase) || name is "$dynamicRef" or "$recursiveRef") &&
                    (value is not JsonValue reference || !reference.TryGetValue<string>(out var target) || !target.StartsWith('#')))
                    throw new ArgumentException("The custom tool schema may only contain local JSON Schema references.");
                ValidateSchemaReferences(value);
            }
        }
        else if (node is JsonArray array)
            foreach (var item in array) ValidateSchemaReferences(item);
    }
}

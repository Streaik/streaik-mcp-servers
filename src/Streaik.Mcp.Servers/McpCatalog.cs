using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Servers;

/// <summary>Bundled catalog shared by the HeaderAuth and Entra runtimes.</summary>
public static class McpCatalog
{
    private const string Origin = "https://default-mcp-host.invalid";
    private const string ResourcePrefix = "Streaik.Mcp.Catalog.";
    public static IReadOnlyDictionary<string, Entry> Servers { get; } = Load();
    public static IReadOnlyList<string> RouteIds { get; } = Array.AsReadOnly(Servers.Values
        .SelectMany(entry => entry.RoutePaths).Select(path => path[1..]).ToArray());

    public sealed record Entry(string Id, JsonElement Server, JsonElement Capabilities, IReadOnlyDictionary<string, string>? Obo)
    {
        public string? Instructions { get; init; }
        public bool Simplicate => Id == "simplicate" || global::Streaik.Mcp.Servers.Simplicate.SimplicateModules.Contains(Id);
        public bool SimplicateEntraOnly => Id == "simplicate-contact-sync";
        private string ServerName => Server.GetProperty("name").GetString()!.Split('/')[^1];
        // AIHappey lowercases the original name without splitting compound words.
        public string CanonicalPath => "/" + ServerName.ToLowerInvariant();
        public IEnumerable<string> RoutePaths
        {
            get
            {
                var canonical = CanonicalPath;
                yield return canonical;
                var alias = "/" + Id;
                if (alias != canonical) yield return alias;
            }
        }

        public bool AllowAnonymous => Obo is null &&
            (!Server.GetProperty("remotes")[0].TryGetProperty("headers", out var headers) || headers.GetArrayLength() == 0);

        public Implementation CreateServerInfo()
        {
            var info = Server.Deserialize<Implementation>(McpJsonUtilities.DefaultOptions)!;
            info.Name = ServerName;
            return info;
        }
    }

    private static IReadOnlyDictionary<string, Entry> Load()
    {
        var assembly = typeof(McpCatalog).Assembly;
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var file = JsonDocument.Parse(stream);
            var entry = file.RootElement;
            var server = entry.GetProperty("server");
            var id = name[ResourcePrefix.Length..^5];
            var url = server.GetProperty("remotes")[0].GetProperty("url").GetString()!;
            var obo = entry.TryGetProperty("obo", out var value)
                ? new ReadOnlyDictionary<string, string>(value.Deserialize<Dictionary<string, string>>()!) : null;
            var definition = new Entry(id, server.Clone(), entry.GetProperty("capabilities").Clone(), obo)
            {
                Instructions = entry.TryGetProperty("instructions", out var instructions) ? instructions.GetString() : null,
            };
            if (url != Origin + definition.CanonicalPath)
                throw new InvalidOperationException($"The bundled MCP transport URL must match its canonical path: '{id}'.");
            foreach (var path in definition.RoutePaths)
                if (!Regex.IsMatch(path, @"\A/[a-z0-9]+(?:[-_.][a-z0-9]+)*\z", RegexOptions.CultureInvariant) || !routes.Add(path))
                    throw new InvalidOperationException($"Invalid or duplicate fixed MCP path '{path}' for '{id}'.");
            entries.Add(id, definition);
        }
        if (entries.Count == 0) throw new InvalidOperationException("The bundled MCP catalog is missing.");
        return new ReadOnlyDictionary<string, Entry>(entries);
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Streaik.Mcp.Hosting;

namespace Streaik.Mcp.Custom;

internal static class CustomDiscovery
{
    internal static async IAsyncEnumerable<(string Path, JsonElement Server)> ReadAsync(HttpContext context)
    {
        var store = context.RequestServices.GetRequiredService<ICustomMcpStore>();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(CustomDiscovery));
        var ct = context.RequestAborted;
        await foreach (var id in store.ListAsync(ct))
        {
            if (!CustomDefinition.IsId(id)) continue;
            var info = await ReadCurrentAsync(store, logger, id, ct);
            if (info is not null)
                yield return (CustomHosting.ReleasePath(id, info.Version), ServerDocument(id, info));
        }
    }

    private static async Task<Implementation?> ReadCurrentAsync(ICustomMcpStore store, ILogger logger, string id, CancellationToken ct)
    {
        try
        {
            // Listing is public; the manifest's owner/group/tenant ACL still controls connections.
            if (await store.GetAsync(id, ct) is not { Manifest: { Hidden: false, Current: { } version, Releases: { } releases } } ||
                !CustomDefinition.IsVersion(version) || !releases.TryGetValue(version, out var hash) || !CustomDefinition.IsHash(hash))
                return null;

            var definition = await store.ReadAsync(id, hash, ct);
            definition?.Validate(id, version);
            return definition?.ServerInfo;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
        {
            logger.LogWarning("Ignoring invalid custom MCP publication {ServerId} in discovery ({ExceptionType}).", id, error.GetType().Name);
            return null;
        }
    }

    private static JsonElement ServerDocument(string id, Implementation info)
    {
        var server = new Dictionary<string, object>
        {
            ["$schema"] = McpDiscovery.ServerSchema,
            ["name"] = "custom." + id,
            ["description"] = RegistryText(info.Description) ?? "Custom MCP server.",
            ["version"] = info.Version,
            ["remotes"] = new[] { new { type = "streamable-http" } },
        };
        if (RegistryText(info.Title) is { } title) server["title"] = title;
        if (PublicUrl(info.WebsiteUrl) is { } website) server["websiteUrl"] = website;
        if (info.Icons is { } icons)
        {
            var registryIcons = new List<Dictionary<string, object>>();
            foreach (var icon in icons)
            {
                if (PublicUrl(icon?.Source) is not { Length: <= 255 } src) continue;
                var entry = new Dictionary<string, object> { ["src"] = src };
                if (icon!.MimeType is "image/png" or "image/jpeg" or "image/jpg" or "image/svg+xml" or "image/webp")
                    entry["mimeType"] = icon.MimeType;
                if (icon.Sizes?.Where(size => size is not null && Regex.IsMatch(size, @"\A(?:[0-9]+x[0-9]+|any)\z")).ToArray() is { Length: > 0 } sizes)
                    entry["sizes"] = sizes;
                if (icon.Theme is "light" or "dark") entry["theme"] = icon.Theme;
                registryIcons.Add(entry);
            }
            if (registryIcons.Count > 0) server["icons"] = registryIcons;
        }
        return JsonSerializer.SerializeToElement(server);
    }

    private static string? RegistryText(string? value)
    {
        if (value?.Trim() is not { Length: > 0 } text) return null;
        const int maxLength = 100;
        if (text.Length <= maxLength) return text;
        int length = 0, characters = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (characters++ == maxLength) return text[..length];
            length += rune.Utf16SequenceLength;
        }
        return text;
    }

    // Do not export embedded icons or URLs containing user info or query parameters (for example signed blob URLs).
    private static string? PublicUrl(string? value) =>
        CustomResourceUris.TryHttps(value, out var uri) && uri.Query.Length == 0 ? uri.AbsoluteUri : null;
}

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Custom;

public sealed record CustomPrompt(string Prompt, Prompt Template);

public sealed record CustomDefinition(Implementation ServerInfo, string? Instructions,
    CustomPrompt[] Prompts, Resource[] Resources, ResourceTemplate[] ResourceTemplates)
{
    public const string InitialVersion = "1.0.0";
    public const int MaxBytes = 512 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static bool IsId(string? id) => id is { Length: > 0 and <= 80 } && Regex.IsMatch(id, @"\A[a-z0-9]+(?:[-_.][a-z0-9]+)*\z");
    public static bool IsVersion(string? version) => version is { Length: <= 32 } && Regex.IsMatch(version, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z");
    public static bool IsHash(string? hash) => hash is { Length: 64 } && Regex.IsMatch(hash, @"\A[0-9a-f]+\z");

    public void Validate(string id, string version)
    {
        if (!IsId(id) || !IsVersion(version) || ServerInfo?.Name != id || ServerInfo.Version != version)
            throw new ArgumentException("The server name and version must match the draft. Use a lowercase URL-safe name and a numeric version (e.g. 1.0.0).");
        if (Prompts is null || Resources is null || ResourceTemplates is null || Prompts.Length + Resources.Length + ResourceTemplates.Length > 500 ||
            !Unique(Prompts.Select(item => item?.Template?.Name)) || !Unique(Resources.Select(item => item?.Uri)) ||
            !Unique(ResourceTemplates.Select(item => item?.UriTemplate)))
            throw new ArgumentException("Supply prompt, resource, and resource template arrays with unique names or URIs (up to 500 total items).");
        if (Prompts.Any(prompt => prompt.Prompt is null || !Unique((prompt.Template.Arguments ?? []).Select(argument => argument?.Name))) ||
            Resources.Any(resource => string.IsNullOrWhiteSpace(resource.Name) || !CustomResourceUris.IsSupported(resource.Uri, false)) ||
            ResourceTemplates.Any(template => string.IsNullOrWhiteSpace(template.Name) || !CustomResourceUris.IsSupported(template.UriTemplate, true)))
            throw new ArgumentException("Invalid prompt arguments or resource URI. Resource URLs must be HTTPS with a fixed authority; templates may use path or query variables.");
    }

    private static bool Unique(IEnumerable<string?> keys) => keys.All(key => !string.IsNullOrWhiteSpace(key)) && keys.Distinct(StringComparer.Ordinal).Count() == keys.Count();
}

// A single manifest is the compare-and-swap boundary for access, the draft, and the published version map.
// Definition blobs are content-addressed; a losing write can only leave an unreferenced blob, never publish it.
public sealed record CustomManifest(Guid TenantId, Guid[] Owners, Guid[] Groups, bool TenantVisible, bool Hidden,
    CustomRevision? Draft, string? Current, Dictionary<string, string> Releases)
{
    internal CustomRevision? GetCurrentRelease() => Current is { } version && CustomDefinition.IsVersion(version) &&
        Releases is not null && Releases.TryGetValue(version, out var hash) && CustomDefinition.IsHash(hash) ? new(version, hash) : null;

    internal bool IsOwner(Guid tenant, Guid user) => tenant != Guid.Empty && user != Guid.Empty && TenantId == tenant && Owners.Contains(user);
    internal bool CanRead(Guid tenant, Guid user, IReadOnlySet<Guid> groups) => tenant != Guid.Empty && user != Guid.Empty && TenantId == tenant &&
        (TenantVisible || Owners.Contains(user) || Groups.Any(groups.Contains));
}

public sealed record CustomRevision(string Version, string Hash);

public interface ICustomMcpStore
{
    Task<(CustomManifest Manifest, string ETag)?> GetAsync(string id, CancellationToken ct);
    IAsyncEnumerable<string> ListAsync(CancellationToken ct);
    Task<CustomDefinition?> ReadAsync(string id, string hash, CancellationToken ct);
    Task<string> PutDefinitionAsync(string id, string version, CustomDefinition definition, CancellationToken ct);
    Task SaveAsync(string id, CustomManifest manifest, string? expectedETag, CancellationToken ct);
}

public sealed class CustomMcpConflict() : Exception("The MCP was changed or created by another request. Read it again before retrying.");

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Streaik.Mcp.Custom.AzureBlob;

public sealed class CustomBlobStore(BlobContainerClient container) : ICustomMcpStore
{
    public const string DefaultContainer = "custom-mcps";
    public CustomBlobStore(string connectionString, string containerName = DefaultContainer)
        : this(new BlobContainerClient(connectionString, containerName)) { }
    private const string Prefix = "custom/";
    private const string ManifestFile = "/manifest.json";

    public async Task<(CustomManifest Manifest, string ETag)?> GetAsync(string id, CancellationToken ct)
    {
        var result = await DownloadAsync<CustomManifest>(Manifest(id), ct);
        return result;
    }

    public async IAsyncEnumerable<string> ListAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // List directories, not content-addressed definition blobs.
        await using var pages = container.GetBlobsByHierarchyAsync(BlobTraits.None, BlobStates.None, delimiter: "/", prefix: Prefix, cancellationToken: ct)
            .AsPages().GetAsyncEnumerator(ct);
        while (true)
        {
            try { if (!await pages.MoveNextAsync()) yield break; }
            catch (RequestFailedException error) when (error.ErrorCode == BlobErrorCode.ContainerNotFound) { yield break; }
            foreach (var entry in pages.Current.Values)
                if (entry.IsPrefix && entry.Prefix[Prefix.Length..^1] is var id && CustomDefinition.IsId(id)) yield return id;
        }
    }

    public async Task<CustomDefinition?> ReadAsync(string id, string hash, CancellationToken ct) =>
        (await DownloadAsync<CustomDefinition>(Definition(id, hash), ct, hash))?.Value;

    public async Task<string> PutDefinitionAsync(string id, string version, CustomDefinition definition, CancellationToken ct)
    {
        definition.Validate(id, version);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(definition, CustomDefinition.Json);
        if (bytes.Length > CustomDefinition.MaxBytes) throw new ArgumentException("The MCP definition is larger than 512 KiB.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        if ((await container.GetPropertiesAsync(cancellationToken: ct)).Value.PublicAccess != PublicAccessType.None)
            throw new InvalidOperationException("Custom MCP storage requires a private Blob container.");
        try { await UploadAsync(Definition(id, hash), bytes, null, ct); }
        catch (RequestFailedException error) when (ConditionFailed(error)) { /* Identical bytes are already present. */ }
        return hash;
    }

    public async Task SaveAsync(string id, CustomManifest manifest, string? expectedETag, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, CustomDefinition.Json);
        if (bytes.Length > CustomDefinition.MaxBytes) throw new ArgumentException("The MCP manifest is larger than 512 KiB.");
        try { await UploadAsync(Manifest(id), bytes, expectedETag, ct); }
        catch (RequestFailedException error) when (ConditionFailed(error))
        { throw new CustomMcpConflict(); }
    }

    public async Task DeleteAsync(string id, string expectedETag, CancellationToken ct)
    {
        // Removing the manifest disconnects the MCP atomically. Do not delete definition blobs:
        // they may still be read by an in-flight request or reused by a concurrent create.
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        try
        {
            await container.GetBlobClient(Manifest(id)).DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots,
                new BlobRequestConditions { IfMatch = new ETag(expectedETag) }, ct);
        }
        catch (RequestFailedException error) when (ConditionFailed(error) || error.Status == 404)
        { throw new CustomMcpConflict(); }
    }

    private async Task<(T Value, string ETag)?> DownloadAsync<T>(string name, CancellationToken ct, string? hash = null) where T : class
    {
        try
        {
            var result = (await container.GetBlobClient(name).DownloadStreamingAsync(cancellationToken: ct)).Value;
            await using var content = result.Content;
            if (result.Details.ContentLength > CustomDefinition.MaxBytes) throw new InvalidDataException("Custom MCP blob exceeds the size limit.");
            if (hash is not null)
            {
                var bytes = new byte[checked((int)result.Details.ContentLength)];
                await content.ReadExactlyAsync(bytes, ct);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash) throw new InvalidDataException("The custom MCP definition does not match its content hash.");
                return (JsonSerializer.Deserialize<T>(bytes, CustomDefinition.Json) ?? throw new InvalidDataException("Empty custom MCP blob."), result.Details.ETag.ToString());
            }
            return (await JsonSerializer.DeserializeAsync<T>(content, CustomDefinition.Json, ct) ??
                throw new InvalidDataException("Empty custom MCP blob."), result.Details.ETag.ToString());
        }
        catch (RequestFailedException error) when (error.ErrorCode == BlobErrorCode.BlobNotFound || error.ErrorCode == BlobErrorCode.ContainerNotFound) { return null; }
    }

    private Task UploadAsync(string name, byte[] data, string? expectedETag, CancellationToken ct) =>
        container.GetBlobClient(name).UploadAsync(new BinaryData(data), new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
            Conditions = expectedETag is null ? new BlobRequestConditions { IfNoneMatch = ETag.All } : new BlobRequestConditions { IfMatch = new ETag(expectedETag) },
        }, ct);

    private static bool ConditionFailed(RequestFailedException error) => error.Status == 412 || error.ErrorCode == BlobErrorCode.BlobAlreadyExists;
    private static string Manifest(string id) => CustomDefinition.IsId(id) ? Prefix + id + ManifestFile : throw new ArgumentException("Invalid MCP name.");
    private static string Definition(string id, string hash) => CustomDefinition.IsId(id) && CustomDefinition.IsHash(hash)
        ? $"{Prefix}{id}/definitions/{hash}.json" : throw new ArgumentException("Invalid MCP definition reference.");
}


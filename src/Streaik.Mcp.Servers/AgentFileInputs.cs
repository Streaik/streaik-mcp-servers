using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Mcp.Servers;

internal static class AgentFileInputs
{
    internal const string ClientName = "mcp-agent-input-file";
    internal const int MaxBytes = 1024 * 1024;

    internal static async Task<JsonObject> ReadObjectAsync(IServiceProvider services, string url, CancellationToken ct,
        bool microsoftOnly = false)
    {
        if (url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ValidationException("Supply an absolute HTTPS input file URL.");

        byte[] bytes;
        if (DelegatedFiles.IsMicrosoftHost(uri))
            bytes = await services.GetRequiredService<DelegatedFiles>().ReadMicrosoftFileAsync(uri, MaxBytes, ct);
        else
        {
            var hosts = services.GetRequiredService<IConfiguration>().GetSection("Mcp:AgentInputHosts").Get<string[]>() ?? [];
            if (microsoftOnly || !hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase))
                throw new ValidationException(microsoftOnly ? "Supply a SharePoint or OneDrive file link."
                    : "Supply an HTTPS file URL on a configured agent input host, or a Microsoft file link in delegated mode.");

            using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            bytes = await ImageInputs.ReadBoundedAsync(response.Content, MaxBytes, ct);
        }

        try
        {
            var json = bytes.AsSpan();
            if (json.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
            return JsonNode.Parse(json) as JsonObject ?? throw new ValidationException("The input file must contain a JSON object.");
        }
        catch (JsonException) { throw new ValidationException("The input file must contain valid JSON."); }
    }
}

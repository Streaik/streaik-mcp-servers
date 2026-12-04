using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Streaik.Mcp.Servers.Simplicate;

namespace Streaik.Mcp.EntraAuth;

internal sealed class SimplicateVault(SecretClient client, string tenant) : ISimplicateUserCredentials
{
    internal static void AddSimplicateVault(IServiceCollection services, IConfiguration configuration, EntraProfile identity)
    {
        if (!Uri.TryCreate(configuration["Simplicate:KeyVaultUri"], UriKind.Absolute, out var uri) ||
            !uri.IsWellFormedOriginalString() || uri.Scheme != "https" || !uri.IsDefaultPort || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
            !uri.IdnHost.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Simplicate:KeyVaultUri must be an Azure Key Vault HTTPS origin.");

        services.AddSingleton<ISimplicateUserCredentials>(new SimplicateVault(
            new SecretClient(uri, new ClientSecretCredential(identity.TenantId, identity.ClientId, identity.ClientSecret),
                new SecretClientOptions { Diagnostics = { IsLoggingContentEnabled = false } }), identity.TenantId));
    }

    public async ValueTask<SimplicateCredentials?> GetAsync(HttpContext context, CancellationToken ct)
    {
        if (context.User.Identity is not { IsAuthenticated: true, AuthenticationType: McpBearerHandler.SchemeName } ||
            !string.Equals(context.User.FindFirst("tid")?.Value, tenant, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(context.User.FindFirst("oid")?.Value, "D", out var oid) || oid == Guid.Empty)
            return null;

        try
        {
            var record = (await client.GetSecretAsync(oid.ToString("D"), null, ct)).Value;
            return SimplicateCredentials.Create(record.Properties.ContentType, record.Value);
        }
        catch (RequestFailedException error) when (error.Status is 403 or 404) { return null; }
    }
}

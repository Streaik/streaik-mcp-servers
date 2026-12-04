using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Streaik.Mcp.EntraAuth;
using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;
using Streaik.Mcp.Servers.Simplicate;
using Streaik.Telemetry;
using Streaik.Telemetry.SqlServer;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;

var secretNames = new[] { "openai", "google", "anthropic" }.ToDictionary(provider => provider,
    provider => configuration[$"KeyVault:ProviderSecrets:{provider}"]);
if (configuration["KeyVault:VaultUri"] is { Length: > 0 } vaultUri)
{
    if (!Uri.TryCreate(vaultUri, UriKind.Absolute, out var vault) || vault.Scheme != "https" || vault.AbsolutePath != "/" ||
        vault.UserInfo.Length != 0 || vault.Query.Length != 0 || vault.Fragment.Length != 0)
        throw new InvalidOperationException("KeyVault:VaultUri must be an HTTPS vault origin.");

    var secrets = new SecretClient(vault, new DefaultAzureCredential());

    var keys = new Dictionary<string, string?>();
    foreach (var (provider, name) in secretNames)
        if (!string.IsNullOrWhiteSpace(name))
        {
            var key = (await secrets.GetSecretAsync(name)).Value.Value;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException($"The configured Key Vault provider key for '{provider}' is empty.");
            keys[$"Providers:{provider}:ApiKey"] = key;
        }
    configuration.AddInMemoryCollection(keys);
}
else if (secretNames.Values.Any(name => !string.IsNullOrWhiteSpace(name)))
    throw new InvalidOperationException("KeyVault:VaultUri is required when provider secrets are configured.");

var access = McpHosting.ResolveProviderAccess(configuration);
var simplicate = SimplicateOptions.Read(configuration);
var bridge = EntraProfiles.Read(configuration, access, simplicate is not null);
if (simplicate is not null)
{
    if (bridge is null) throw new InvalidOperationException("Simplicate requires MCP Entra OAuth configuration on this host.");
    builder.Services.AddSimplicate(simplicate);
    builder.Services.AddSimplicateCors(configuration);
    SimplicateVault.AddSimplicateVault(builder.Services, configuration, bridge.Profiles["default"]);
}
if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("CustomMcp")) && bridge is null)
    throw new InvalidOperationException("Custom MCP storage requires the existing MCP Entra OAuth configuration.");
if (bridge is not null)
{
    builder.Services.AddMcpOAuth(bridge);
    if (bridge.CustomEnabled) builder.Services.AddCustomMcp(configuration);
    builder.Services.AddStreaikSqlUsageTelemetry<EntraUsageUserIdResolver>(
        configuration.GetConnectionString(SqlUsageTelemetry.ConnectionStringName));
}
builder.Services.AddStreaikMcp(configuration, access);
var app = builder.Build();
if (bridge is { Prefix.Length: > 0 }) app.UsePathBase(bridge.Prefix);
app.UseRouting();
app.UseCors();
if (bridge is not null)
{
    app.UseAuthentication();
    app.UseAuthorization();
    app.MapMcpOAuth(bridge, simplicate);
}
else app.MapStreaikMcp();
if (simplicate is null)
    app.Logger.LogInformation("Simplicate routes are not mounted or discoverable. Set Simplicate__Organization and Simplicate__KeyVaultUri to enable them.");
app.MapStreaikMcpAccessMetadata(graphObo: bridge is not null);
app.MapStreaikMcpDiscovery(bridge is not null ? McpOAuth.Policy : null);
await app.RunAsync();

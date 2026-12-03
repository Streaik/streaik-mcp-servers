namespace Streaik.Mcp.Servers;

/// <summary>Acquires a user-delegated token for an operator-configured downstream target in the current MCP request.</summary>
public interface IMcpOnBehalfOf
{
    /// <summary>The application performing delegation for the current request, when available.</summary>
    string? ApplicationId => null;

    Task<string> GetAccessTokenAsync(string target, CancellationToken cancellationToken = default);
}

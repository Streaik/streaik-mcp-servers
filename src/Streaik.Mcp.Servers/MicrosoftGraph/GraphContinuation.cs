namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphContinuation
{
    internal static string Validate(string next, string expectedPath)
    {
        if (next.Length > 8192 || !Uri.TryCreate(next, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.IdnHost != MicrosoftGraphTools.Target || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != expectedPath)
            throw new GraphToolException("Microsoft Graph returned an invalid continuation link.");
        return uri.AbsoluteUri;
    }
}

using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphAuthenticationMethods
{
    internal static string DeleteMethodSegment(string methodType) => methodType.Trim('/').ToLowerInvariant() switch
    {
        "emailmethods" => "emailMethods",
        "phonemethods" => "phoneMethods",
        "fido2methods" => "fido2Methods",
        "softwareoathmethods" => "softwareOathMethods",
        "temporaryaccesspassmethods" => "temporaryAccessPassMethods",
        "windowshelloforbusinessmethods" => "windowsHelloForBusinessMethods",
        "platformcredentialmethods" => "platformCredentialMethods",
        "microsoftauthenticatormethods" => "microsoftAuthenticatorMethods",
        _ => throw new ValidationException("This authentication method type is not supported for deletion."),
    };

    internal static string Segment(string id)
    {
        GraphToolSupport.ValidateId(id);
        if (id.IndexOfAny(['/', '\\', '%', '?', '#']) >= 0) throw new ValidationException("Invalid authentication method ID.");
        return Uri.EscapeDataString(id);
    }

    internal static Task<CallToolResult> Run(RequestContext<CallToolRequestParams> context,
        Func<(HttpMethod Method, string Path, object? Body)> prepare, CancellationToken ct) => GraphToolSupport.WithExceptionCheck(async () =>
    {
        var (method, path, body) = prepare();
        var client = await context.Services!.GetRequiredService<GraphToolSession>().GetHttpAsync(ct);
        using var request = new HttpRequestMessage(method, MicrosoftGraphTools.Origin + "/beta/" + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new GraphToolException(GraphToolSupport.GraphFailure((int)response.StatusCode));
        var text = await response.Content.ReadAsStringAsync(ct);
        var result = string.IsNullOrWhiteSpace(text)
            ? JsonSerializer.SerializeToElement(new { method = method.Method, path, status = (int)response.StatusCode, message = "Operation completed successfully." })
            : JsonSerializer.Deserialize<JsonElement>(text);
        return new() { StructuredContent = result };
    });
}

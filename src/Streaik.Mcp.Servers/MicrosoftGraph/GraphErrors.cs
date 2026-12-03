using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Graph.Beta.Models.ODataErrors;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

public static partial class GraphErrors
{
    private const int MaxErrorBytes = 16 * 1024;

    /// <summary>Produces a client-facing diagnostic without relaying the raw Graph response.</summary>
    public static async Task<string> DescribeReadFailureAsync(HttpResponseMessage response, string accessToken, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        string? code = null, message = null;
        try
        {
            var bytes = await ImageInputs.ReadBoundedAsync(response.Content, MaxErrorBytes, ct);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object)
            {
                code = ReadString(error, "code");
                message = ReadString(error, "message");
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or ArgumentException)
        { /* Invalid or oversized bodies are not suitable diagnostics. */ }
        return Describe(status, code, message, accessToken);
    }

    internal static string Describe(ODataError error, string? secret = null) =>
        Describe(error.ResponseStatusCode, error.Error?.Code, error.Error?.Message, secret);

    private static string Describe(int status, string? code, string? message, string? secret)
    {
        if (!string.IsNullOrEmpty(secret))
        {
            if (code?.Contains(secret, StringComparison.Ordinal) == true) code = null;
            message = message?.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }

        var label = code is { Length: > 0 and <= 128 } && ErrorCode().IsMatch(code) ? $" [{code}]" : "";
        // Authentication errors can echo token claims or masked credentials. Report the code, not their message.
        var detail = status is 401 or 403 || string.IsNullOrWhiteSpace(message) ? null : Clean(message);
        if (status <= 0 && label.Length == 0 && detail is null) return GraphToolSupport.GraphFailure(status);
        var http = status > 0 ? $" (HTTP {status})" : "";
        return $"Microsoft Graph request failed{http}{label}: {detail ?? GraphToolSupport.GraphFailure(status)}";
    }

    private static string? Clean(string message)
    {
        var lines = message.Split('\n').TakeWhile(line => !line.TrimStart().StartsWith("at ", StringComparison.Ordinal));
        var safe = SensitiveText().Replace(string.Join(" ", lines), "[redacted]");
        var text = new string(safe.Take(2048).Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim();
        return text.Length > 0 ? text : null;
    }

    private static string? ReadString(JsonElement error, string name) =>
        error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCode();

    [GeneratedRegex("""\bBearer\s+[\w.+/=-]+|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|\b(?:https?://|data:)[^\s'"<>]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveText();
}

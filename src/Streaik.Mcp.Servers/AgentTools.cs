using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers;

internal static class AgentTools
{
    [Description("Use the tool to think about something. It will not obtain new information or change the database, but just append the thought to the log. Use it when complex reasoning or some cache memory is needed.")]
    [McpServerTool(Title = "Think and append to log", ReadOnly = true, OpenWorld = false)]
    public static CallToolResult Agent_Think([Description("A thought to think about.")] string thought) =>
        LocalToolSupport.Text(thought);

    [Description("Pause execution for the specified duration and log the pause event.")]
    [McpServerTool(Title = "Pause", ReadOnly = true, OpenWorld = false)]
    public static async Task<CallToolResult> Agent_Pause(
        [Description("Duration in seconds to pause. Must be >= 0.")] int duration_seconds,
        CancellationToken cancellationToken = default)
    {
        const int maxSeconds = 30;
        if (duration_seconds > maxSeconds) return LocalToolSupport.Text($"The maximum pause is {maxSeconds} seconds.", error: true);
        duration_seconds = Math.Max(0, duration_seconds);
        await Task.Delay(TimeSpan.FromSeconds(duration_seconds), cancellationToken);
        return LocalToolSupport.Text($"Paused for {duration_seconds} seconds");
    }

    [Description("Ask the MCP client a follow-up question and present a set of options to choose from. This tool uses MCP Elicitation and returns the raw elicitation result (action/content/etc.) as structured output.")]
    [McpServerTool(Title = "Ask follow-up question", Name = "agent_followup_question", ReadOnly = true,
        Idempotent = true, OpenWorld = false, Destructive = false)]
    public static CallToolResult Agent_FollowUpQuestion(
        [Description("The question to show to the user/client.")] string question,
        [Description("List of options the user can pick from. Each option is shown as a selectable choice.")] string[] options,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(question)) return LocalToolSupport.Text("Question is required.", error: true);
        var cleaned = (options ?? []).Select(option => option?.Trim()).OfType<string>()
            .Where(option => option.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
        if (cleaned.Length == 0) return LocalToolSupport.Text("At least one option is required.", error: true);

        const string field = "selection";
        var schema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                [field] = new ElicitRequestParams.TitledSingleSelectEnumSchema
                {
                    Title = "Selection",
                    OneOf = [.. cleaned.Select(option => new ElicitRequestParams.EnumSchemaOption { Title = option, Const = option })],
                },
            },
            Required = [field],
        };
        var state = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { question, cleaned })));
        try
        {
            var result = requestContext.ElicitFormResult(field, question, schema, cancellationToken, ":" + state);
            if (result is null) return LocalToolSupport.Structured(new
            {
                action = "input-required",
                message = "This client does not support elicitation, so no selection could be collected.",
                question,
                options = cleaned,
            });
            if (result.Action == "accept" && (result.Content![field] is not { ValueKind: JsonValueKind.String } choice ||
                !cleaned.Contains(choice.GetString(), StringComparer.Ordinal)))
                return LocalToolSupport.Text("Select one of the supplied options.", error: true);
            return new() { StructuredContent = JsonSerializer.SerializeToElement(result, InputResponse.ElicitResultJsonTypeInfo) };
        }
        catch (ToolElicitationException ex) { return LocalToolSupport.Text(ex.Message, error: true); }
    }

    [Description("Signal that the agent task is finished. This is a lightweight tool that returns a structured completion payload.")]
    [McpServerTool(Title = "Task finished", Name = "agent_task_finished", ReadOnly = true,
        Idempotent = true, OpenWorld = false, Destructive = false)]
    public static CallToolResult Agent_TaskFinished([Description("Required completion comment to send back to the client.")] string comment) =>
        string.IsNullOrWhiteSpace(comment) ? LocalToolSupport.Text("comment is required", error: true) : LocalToolSupport.Text(comment);
}

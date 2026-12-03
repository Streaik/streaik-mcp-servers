using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Servers.Anthropic;
using static Streaik.Mcp.Servers.ProviderToolSupport;

namespace Streaik.Mcp.Servers;

internal static class AnthropicSkills
{
    private const string BaseUrl = AnthropicApi.Origin + "/v1/skills";

    internal static McpServerPrimitiveCollection<McpServerTool> CreateTools(bool _)
    {
        var tools = CreateProviderTools(typeof(AnthropicSkills),
            (nameof(AnthropicSkills_List), "List Anthropic skills, optionally filtering by source or passing a page token.", true),
            (nameof(AnthropicSkills_Get), "Read the details of a single Anthropic skill.", true),
            (nameof(AnthropicSkills_Create), "Deploy files to create an Anthropic skill.", false),
            (nameof(AnthropicSkills_CreateVersion), "Deploy files to create an Anthropic skill version.", false));
        foreach (var tool in LocalToolSupport.CreateTools(typeof(AnthropicSkills))) tools.Add(tool);
        return tools;
    }

    private static Task<CallToolResult> AnthropicSkills_List(
        IServiceProvider services, CancellationToken ct,
        [Description("Number of results, from 1 through 100.")] int limit = 20,
        [Description("Continuation token from the previous page.")] string? page = null,
        [Description("Filter by anthropic or custom.")] string? source = null) => Run(async ct =>
    {
        if (limit is < 1 or > 100 || source is not (null or "anthropic" or "custom"))
            throw new ArgumentException("Invalid skills limit or source.");
        var path = $"{BaseUrl}?limit={limit}" + (page is null ? "" : $"&page={Uri.EscapeDataString(RequiredText(page, 1024))}")
            + (source is null ? "" : $"&source={source}");
        return Text((await GetAsync(services, path, ct)).ToJsonString());
    }, ct);

    private static Task<CallToolResult> AnthropicSkills_Get(
        [Description("The skill ID to read.")] string skillId, IServiceProvider services, CancellationToken ct) => Run(async ct =>
    {
        return Text((await GetAsync(services, $"{BaseUrl}/{SkillId(skillId)}", ct)).ToJsonString());
    }, ct);

    private const string SourceDescription = "A SharePoint or OneDrive folder in Microsoft sign-in mode, or a skill ZIP URL on a configured HTTPS host. The skill must contain a top-level SKILL.md.";

    private static Task<CallToolResult> AnthropicSkills_Create(
        [Description("The new skill's display title.")] string displayTitle,
        [Description(SourceDescription)] string folderUrl,
        IServiceProvider services, RequestContext<CallToolRequestParams> context, CancellationToken ct) =>
        AnthropicToolSupport.RunJson(async token =>
        {
            var input = context.Review(new CreateSkillInput { DisplayTitle = displayTitle, FolderUrl = folderUrl }, token);
            return await UploadSkill(services, BaseUrl, input.FolderUrl, RequiredText(input.DisplayTitle, 255), token);
        }, ct);

    private static Task<CallToolResult> AnthropicSkills_CreateVersion(
        [Description("The skill ID to add a version to.")] string skillId,
        [Description(SourceDescription)] string folderUrl,
        IServiceProvider services, RequestContext<CallToolRequestParams> context, CancellationToken ct) =>
        AnthropicToolSupport.RunJson(async token =>
        {
            var input = context.Review(new CreateVersionInput { SkillId = skillId, FolderUrl = folderUrl }, token);
            return await UploadSkill(services, $"{BaseUrl}/{SkillId(input.SkillId)}/versions", input.FolderUrl, null, token);
        }, ct);

    [Description("Delete an Anthropic Skill by ID.")]
    [McpServerTool(Name = "anthropic_delete_skill", Title = "Delete Anthropic Skill", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> DeleteSkill([Description("ID of the skill to delete.")] string skillId,
        IServiceProvider services, RequestContext<CallToolRequestParams> context, CancellationToken ct) =>
        AnthropicToolSupport.RunJson(token =>
        {
            var path = $"{BaseUrl}/{SkillId(skillId)}";
            context.ConfirmTarget(skillId, token);
            return AnthropicApi.SendAsync(services, HttpMethod.Delete, path, null, AnthropicApi.SkillsBeta, token);
        }, ct);

    [Description("Delete an Anthropic Skill version by Skill ID and Version ID.")]
    [McpServerTool(Name = "anthropic_delete_skill_version", Title = "Delete Anthropic Skill Version", ReadOnly = false, OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> DeleteVersion([Description("ID of the skill.")] string skillId,
        [Description("ID of the skill version.")] string versionId, IServiceProvider services,
        RequestContext<CallToolRequestParams> context, CancellationToken ct) => AnthropicToolSupport.RunJson(token =>
        {
            var path = $"{BaseUrl}/{SkillId(skillId)}/versions/{SkillId(versionId)}";
            context.ConfirmTarget(versionId, token);
            return AnthropicApi.SendAsync(services, HttpMethod.Delete, path, null, AnthropicApi.SkillsBeta, token);
        }, ct);

    private static string SkillId(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 200 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? value : throw new ArgumentException("Invalid skill ID.");

    private static async Task<JsonNode> UploadSkill(IServiceProvider services, string path, string folderUrl, string? title, CancellationToken ct)
    {
        _ = Key(services, "anthropic");
        var files = await AnthropicInputs.ReadSkillAsync(services, folderUrl, ct);
        using var form = new MultipartFormDataContent();
        if (title is not null) form.Add(new StringContent(title), "display_title");
        foreach (var file in files)
        {
            var content = new ByteArrayContent(file.Bytes);
            content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.Mime, out var mime) ? mime : new("application/octet-stream");
            form.Add(content, "files[]", file.Path);
        }
        return await AnthropicApi.SendAsync(services, HttpMethod.Post, path, form, AnthropicApi.SkillsBeta, ct);
    }

    private static Task<JsonNode> GetAsync(IServiceProvider services, string path, CancellationToken ct) =>
        AnthropicApi.SendAsync(services, HttpMethod.Get, path, null, AnthropicApi.SkillsBeta, ct);

    private sealed class CreateSkillInput
    {
        [Required] public required string DisplayTitle { get; set; }
        [Required] public required string FolderUrl { get; set; }
    }

    private sealed class CreateVersionInput
    {
        [Required] public required string SkillId { get; set; }
        [Required] public required string FolderUrl { get; set; }
    }
}

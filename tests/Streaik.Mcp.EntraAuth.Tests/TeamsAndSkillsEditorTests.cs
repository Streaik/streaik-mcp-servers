using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Servers;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string Teams = Base + "/microsoft-teams";
    private const string SkillsEditor = Base + "/onedrive-skills-editor";
    private const string TeamsTool = "graph_teams_";
    private const string EditorTool = "onedrive_skills_editor_";

    // Tool surface from the AI Happey GraphTeams and OneDriveSkillsEditor plugin methods.
    [Fact]
    public async Task TeamsAndSkillsEditorPublishTheLegacyContracts()
    {
        using var reads = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            Assert.Equal("GET", call.Method);
            return GraphJson(new { value = Array.Empty<object>() });
        });
        await using var host = await Fixture.StartAsync(graphReads: reads);
        var teams = await GraphToken(host, Teams);
        var editor = await GraphToken(host, SkillsEditor);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.McpAsync(SkillsEditor, teams)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.McpAsync(Teams, editor)).StatusCode);

        await CheckTools(Teams, teams, TeamsTool,
        [
            ("create_team", "displayName,teamVisibilityType,description", "displayName"),
            ("edit_team", "teamId,displayName,description,visibility", "teamId"),
            ("add_member", "teamId,userId", "teamId,userId"),
            ("remove_member", "teamId,userId", "teamId,userId"),
            ("add_owner", "teamId,userId", "teamId,userId"),
            ("remove_owner", "teamId,userId", "teamId,userId"),
            ("delete", "teamId", "teamId"),
            ("create_calendar_event", "teamId,subject,body,bodyType,startDateTime,endDateTime,timeZone,location,attendees", "teamId"),
            ("update_channel", "teamId,channelId,displayName,description", "teamId,channelId"),
            ("delete_channel", "teamId,channelId", "teamId,channelId"),
            ("create_channel", "teamId,displayName,membershipType,description", "teamId,displayName"),
            ("create_channel_message", "teamId,channelId,subject,content", "teamId,channelId"),
            ("reply_with_mentions", "teamId,channelId,messageId,mentionUserIds,content", "teamId,channelId,messageId,mentionUserIds"),
            ("set_photo_from_url", "teamId,logoUrl", ""),
            ("set_status_message", "statusMessage,messageType", "statusMessage"),
            ("set_presence", "availability,activity,expirationDuration", "availability,activity"),
        ]);
        await CheckTools(SkillsEditor, editor, EditorTool,
        [
            ("delete_file", "skillName,relativePath", "skillName,relativePath"),
            ("list_files", "skillName", "skillName"),
            ("inspect", "skillName", "skillName"),
            ("create", "name,description,instructions,license,compatibility,allowedTools,metadata", "name,description,instructions,license,compatibility,allowedTools,metadata"),
            ("upsert_file", "skillName,relativePath,content", "skillName,relativePath,content"),
            ("update_manifest", "skillName,description,instructions,license,compatibility,allowedTools,metadata", "skillName,description,instructions,license,compatibility,allowedTools,metadata"),
            ("import_file", "skillName,fileUrl,relativePath", "skillName,fileUrl,relativePath"),
            ("delete_skill", "skillName", "skillName"),
        ]);

        var catalog = McpCatalog.Servers["microsoft-teams"].Capabilities;
        foreach (var (method, key, count) in new[] { ("resources/list", "resources", 6), ("resources/templates/list", "resourceTemplates", 11), ("prompts/list", "prompts", 5) })
        {
            var list = (await ReadRpc(await host.McpAsync(Teams, teams, method))).GetProperty("result").GetProperty(key);
            Assert.Equal(count, list.GetArrayLength());
            Assert.Equal(catalog.GetProperty(key).EnumerateArray().Select(entry => (key == "prompts" ? entry.GetProperty("template") : entry).GetProperty("name").GetString()),
                list.EnumerateArray().Select(entry => entry.GetProperty("name").GetString()));
        }

        const string search = "https://graph.microsoft.com/beta/users?$search=%22displayName:Ada%20Lovelace%22";
        const string channel = "https://graph.microsoft.com/beta/teams/team-1/channels/19%3Achannel%40thread.tacv2/messages?$top=20";
        const string join = "https://graph.microsoft.com/beta/me/joinedTeams?$select=displayName,id";
        foreach (var uri in new[] { search, channel, join })
        {
            var contents = (await ReadRpc(await host.McpAsync(Teams, teams, "resources/read", uri, new() { ["uri"] = uri })))
                .GetProperty("result").GetProperty("contents");
            Assert.Equal(uri, contents[0].GetProperty("uri").GetString());
        }
        Assert.Equal(3, reads.Calls.Count);
        var prompt = (await ReadRpc(await host.McpAsync(Teams, teams, "prompts/get", "send-team-channel-message", new()
        {
            ["name"] = "send-team-channel-message", ["arguments"] = new { channelName = "Daily", teamName = "Engineering", message = "Hello" },
        }))).GetProperty("result");
        Assert.Equal("Send the following message to the Daily channel in the Engineering team: Hello.",
            prompt.GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString());

        async Task CheckTools(string endpoint, string token, string prefix, (string Name, string Properties, string Required)[] contract)
        {
            var list = (await ReadRpc(await host.McpAsync(endpoint, token, "tools/list"))).GetProperty("result").GetProperty("tools")
                .EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!);
            Assert.Equal(contract.Select(row => prefix + row.Name).Order(), list.Keys.Order());
            foreach (var (name, properties, required) in contract)
            {
                var schema = list[prefix + name].GetProperty("inputSchema");
                Assert.Equal(Split(properties), schema.GetProperty("properties").EnumerateObject().Select(field => field.Name).Order());
                Assert.Equal(Split(required), schema.TryGetProperty("required", out var fields) ? fields.EnumerateArray().Select(field => field.GetString()!).Order() : []);
            }
            static IEnumerable<string> Split(string names) => names.Split(',', StringSplitOptions.RemoveEmptyEntries).Order();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeamsAndEditorMutationsRespectOptionalFormSupport(bool withForms)
    {
        string folderId = "skill-item";
        using var graph = new ToolGraphStub(call => (call.Method, Uri.UnescapeDataString(call.Uri.AbsolutePath)) switch
        {
            ("POST", "/beta/teams/team-1/channels") => GraphJson(new { id = "channel-1" }, HttpStatusCode.Created),
            ("DELETE", "/beta/teams/team-1/channels/channel-1") => new(HttpStatusCode.NoContent),
            ("GET", "/beta/teams/team-1/members") => GraphJson(new { value = new[] { new Dictionary<string, object>
            {
                ["@odata.type"] = "#microsoft.graph.aadUserConversationMember", ["id"] = "membership-1", ["userId"] = "user-1",
            } } }),
            ("DELETE", "/beta/teams/team-1/members/membership-1") => new(HttpStatusCode.NoContent),
            ("GET", "/beta/me/drive") => GraphJson(new { id = "drive-1" }),
            ("GET", "/beta/drives/drive-1/root:/skills:") => GraphJson(new { id = "skills-root", folder = new { } }),
            ("GET", "/beta/drives/drive-1/root:/skills/demo:") => GraphJson(new { id = folderId, folder = new { } }),
            ("GET", "/beta/drives/drive-1/root:/skills/demo/note.md:") => GraphJson(new { id = "file-item", file = new { } }),
            ("PUT", "/beta/drives/drive-1/root:/skills/demo/note.md:/content") => GraphJson(new { id = "file-item" }),
            ("DELETE", "/beta/drives/drive-1/items/skill-item" or "/beta/drives/drive-1/items/file-item") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException($"Unexpected {call.Method} {call.Uri.AbsolutePath}"),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var teams = await GraphToken(host, Teams);
        var drive = await GraphToken(host, SkillsEditor);
        var forms = withForms ? new { elicitation = new { form = new { } } } : null;

        await Mutate(Teams, teams, TeamsTool + "create_channel", new { teamId = "team-1", displayName = "Draft" },
            new { displayName = "Reviewed", membershipType = "private" });
        await Mutate(Teams, teams, TeamsTool + "delete_channel", new { teamId = "team-1", channelId = "channel-1" },
            new { name = "channel-1" }, new { name = "other" });
        await Mutate(Teams, teams, TeamsTool + "remove_member", new { teamId = "team-1", userId = "user-1" },
            new { name = "user-1" }, new { name = "other" });
        await Mutate(SkillsEditor, drive, EditorTool + "upsert_file", new { skillName = "demo", relativePath = "note.md", content = "Draft" },
            new { relativePath = "note.md", content = "Reviewed" });
        await Mutate(SkillsEditor, drive, EditorTool + "delete_file", new { skillName = "demo", relativePath = "note.md" },
            new { name = "note.md" }, new { name = "another.md" });
        await Mutate(SkillsEditor, drive, EditorTool + "delete_skill", new { skillName = "demo" }, new { name = "demo" }, new { name = "other" });

        var expected = withForms ? "Reviewed" : "Draft";
        Assert.Equal(expected, Body(Assert.Single(graph.Calls, call => call.Method == "POST")).GetProperty("displayName").GetString());
        Assert.Equal(expected, Assert.Single(graph.Calls, call => call.Method == "PUT").Body);
        Assert.Equal(4, graph.Calls.Count(call => call.Method == "DELETE"));

        async Task Mutate(string endpoint, string token, string tool, object args, object accept, object? wrong = null)
        {
            var parameters = Tool(tool, args);
            var before = graph.Calls.Count(call => call.Method != "GET");
            var first = await Call();
            var result = first;
            if (withForms)
            {
                Assert.Equal("input_required", first.GetProperty("resultType").GetString());
                var form = Assert.Single(first.GetProperty("inputRequests").EnumerateObject());
                parameters["requestState"] = first.GetProperty("requestState").GetString()!;
                foreach (var action in new[] { "decline", "cancel" })
                {
                    Set(action, accept);
                    Assert.True((await Call()).GetProperty("isError").GetBoolean());
                }
                if (wrong is not null)
                {
                    Set("accept", wrong);
                    Assert.True((await Call()).GetProperty("isError").GetBoolean());
                }
                Set("accept", accept);
                if (tool == EditorTool + "delete_skill")
                {
                    folderId = "different-skill-item";
                    Assert.True((await Call()).GetProperty("isError").GetBoolean());
                    folderId = "skill-item";
                }
                Assert.Equal(before, graph.Calls.Count(call => call.Method != "GET"));
                result = await Call();
                void Set(string action, object content) => parameters["inputResponses"] = new Dictionary<string, object> { [form.Name] = new { action, content } };
            }
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(),
                $"{tool}: {result.GetRawText()}\nGraph calls: {string.Join(", ", graph.Calls.Select(call => $"{call.Method} {call.Uri.PathAndQuery}"))}");
            Assert.False(result.TryGetProperty("inputRequests", out _));
            Assert.Equal(before + 1, graph.Calls.Count(call => call.Method != "GET"));

            async Task<JsonElement> Call() => (await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, parameters, forms))).GetProperty("result");
        }
    }

    private static void AssertNoToolError(JsonElement result) =>
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());

    [Fact]
    public async Task TeamsPresenceAndPhotoUseTheRouteProfileAndDelegatedFiles()
    {
        const string teamId = "11111111-2222-3333-4444-555555555555";
        const string logoUrl = "https://example.sharepoint.com/Brand/Logo.png";
        using var bitmap = new SkiaSharp.SKBitmap(2, 2);
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var files = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            if (call.Uri.AbsolutePath.StartsWith("/v1.0/shares/", StringComparison.Ordinal))
                return GraphJson(new { id = "logo-item", name = "Logo.png", parentReference = new { driveId = "drive-1" }, file = new { mimeType = "image/png" } });
            Assert.Equal("/v1.0/drives/drive-1/items/logo-item/content", call.Uri.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(png.ToArray()) };
        });
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("downstream-token", call.Bearer);
            switch (call.Method, Uri.UnescapeDataString(call.Uri.AbsolutePath))
            {
                case ("POST", "/beta/me/presence/setPresence"):
                    Assert.Equal(DefaultApp, Body(call).GetProperty("sessionId").GetString());
                    Assert.Equal("PT1H", Body(call).GetProperty("expirationDuration").GetString());
                    break;
                case ("PUT", $"/beta/teams/{teamId}/photo/$value"):
                    Assert.Equal("image/jpeg", call.ContentType);
                    break;
                default: throw new InvalidOperationException($"Unexpected {call.Method} {call.Uri.AbsolutePath}");
            }
            return new(HttpStatusCode.NoContent);
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files));
        var token = await GraphToken(host, Teams);
        AssertNoToolError(await GraphCall(host, Teams, token, TeamsTool + "set_presence", new { availability = "Available", activity = "Available" }));
        var photo = await GraphCall(host, Teams, token, TeamsTool + "set_photo_from_url", new { teamId, logoUrl });
        Assert.False(photo.TryGetProperty("isError", out var error) && error.GetBoolean(),
            $"{photo.GetRawText()}\nGraph calls: {string.Join(", ", files.Calls.Concat(graph.Calls).Select(call => $"{call.Method} {call.Uri.AbsolutePath} {call.ContentType}"))}");
        Assert.Equal("image/jpeg", photo.GetProperty("structuredContent").GetProperty("uploadedFormat").GetString());
        Assert.Equal(2, files.Calls.Count);
        Assert.Equal(2, graph.Calls.Count);
    }

    [Fact]
    public async Task EditorCreatesInspectsUpdatesAndListsSkillFiles()
    {
        string? manifest = null;
        using var files = new ToolGraphStub(call =>
        {
            Assert.Equal("/v1.0/drives/drive-1/items/manifest/content", call.Uri.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent(manifest!) };
        });
        using var graph = new ToolGraphStub(call => (call.Method, Uri.UnescapeDataString(call.Uri.AbsolutePath)) switch
        {
            ("GET", "/beta/me/drive") => GraphJson(new { id = "drive-1" }),
            ("GET", "/beta/drives/drive-1/root:/skills:") => GraphJson(new { id = "root", folder = new { } }),
            ("GET", "/beta/drives/drive-1/root:/skills/demo:") when manifest is null => GraphJson(new { error = new { code = "itemNotFound" } }, HttpStatusCode.NotFound),
            ("GET", "/beta/drives/drive-1/root:/skills/demo:") or ("POST", "/beta/drives/drive-1/items/root/children") => GraphJson(new { id = "skill", folder = new { } }),
            ("GET", "/beta/drives/drive-1/root:/skills/demo/SKILL.md:") when manifest is null => GraphJson(new { error = new { code = "itemNotFound" } }, HttpStatusCode.NotFound),
            ("GET", "/beta/drives/drive-1/root:/skills/demo/SKILL.md:") => GraphJson(new { id = "manifest", file = new { } }),
            ("PUT", "/beta/drives/drive-1/root:/skills/demo/SKILL.md:/content") => Saved(call),
            ("GET", "/beta/drives/drive-1/items/skill/children") => GraphJson(new { value = new[] { new { id = "manifest", name = "SKILL.md", file = new { } } } }),
            _ => throw new InvalidOperationException($"Unexpected {call.Method} {call.Uri.AbsolutePath}"),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph, configureServices: services =>
            services.AddHttpClient("mcp-graph-files").ConfigurePrimaryHttpMessageHandler(() => files));
        var token = await GraphToken(host, SkillsEditor);
        AssertNoToolError(await Call("create", new { name = "demo", description = "A test skill", instructions = "# Test", license = "MIT", compatibility = "local", allowedTools = "", metadata = "owner=editor" }));
        var inspected = (await Call("inspect", new { skillName = "demo" })).GetProperty("structuredContent");
        Assert.True(inspected.GetProperty("isValid").GetBoolean());
        Assert.Equal("editor", inspected.GetProperty("metadata").EnumerateObject().Single().Value.GetString());
        AssertNoToolError(await Call("update_manifest", new { skillName = "demo", description = "Revised", instructions = "# Test", license = "MIT", compatibility = "local", allowedTools = "", metadata = "owner=editor" }));
        Assert.Contains("Revised", manifest);
        Assert.Equal("SKILL.md", (await Call("list_files", new { skillName = "demo" })).GetProperty("structuredContent").GetProperty("files")[0].GetString());
        Assert.True((await Call("delete_file", new { skillName = "demo", relativePath = "skill.md" })).GetProperty("isError").GetBoolean());
        Assert.True((await Call("upsert_file", new { skillName = "demo", relativePath = "../elsewhere.md", content = "bad" })).GetProperty("isError").GetBoolean());
        Assert.Equal(2, graph.Calls.Count(call => call.Method == "PUT"));

        Task<JsonElement> Call(string tool, object args) => GraphCall(host, SkillsEditor, token, EditorTool + tool, args);
        HttpResponseMessage Saved(ToolGraphCall call)
        {
            manifest = call.Body;
            return GraphJson(new { id = "manifest" });
        }
    }
}

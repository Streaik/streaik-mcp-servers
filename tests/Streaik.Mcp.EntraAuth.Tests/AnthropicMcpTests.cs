using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private static readonly Dictionary<string, string> AnthropicCallerKey = new() { ["x-api-key"] = "caller-anthropic" };
    private static readonly object AnthropicForm = new { elicitation = new { form = new { } } };

    [Theory]
    [InlineData("agents", 26, 1, 4)]
    [InlineData("environments", 22, 1, 2)]
    [InlineData("memories", 3, 0, 2)]
    [InlineData("memory-stores", 5, 1, 1)]
    [InlineData("memory-versions", 1, 0, 2)]
    [InlineData("vaults", 5, 1, 1)]
    [InlineData("skills", 6, 3, 3)]
    public async Task AnthropicDiscoveryMatchesInBothAuthModes(string name, int toolCount, int resourceCount, int templateCount)
    {
        await using var header = await Fixture.StartAsync(headerAuth: true);
        await using var entra = await Fixture.StartAsync();
        var id = $"anthropic-{name}";
        var headerUri = $"https://localhost/{id}";
        var managedUri = $"{Base}/{id}";
        var token = await ManagedToken(entra, managedUri);
        using var unauthorized = await entra.McpAsync(managedUri, headers: AnthropicCallerKey);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        await Check("tools/list", "tools", toolCount);
        await Check("resources/list", "resources", resourceCount);
        await Check("resources/templates/list", "resourceTemplates", templateCount);
        var metadata = await header.Client.GetFromJsonAsync<JsonElement>("/.well-known/streaik-mcp-access");
        Assert.Equal("headers", metadata.GetProperty("providerModes").GetProperty(id).GetString());

        async Task Check(string method, string property, int count)
        {
            var headerItems = Result(await ReadRpc(await header.McpAsync(headerUri, method: method))).GetProperty(property);
            var managedItems = Result(await ReadRpc(await entra.McpAsync(managedUri, token, method))).GetProperty(property);
            Assert.Equal(count, headerItems.GetArrayLength());
            Assert.True(JsonElement.DeepEquals(headerItems, managedItems));
        }
    }

    [Fact]
    public async Task AnthropicMutationReviewAndExactDeleteConfirmationAreOptional()
    {
        const string endpoint = "https://localhost/anthropic-environments";
        using var anthropic = new ProviderStub(async (request, ct) =>
        {
            Assert.Equal("caller-anthropic", request.Headers.GetValues("x-api-key").Single());
            Assert.Equal("managed-agents-2026-04-01", request.Headers.GetValues("anthropic-beta").Single());
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/v1/environments", request.RequestUri!.AbsolutePath);
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal("Reviewed", body.GetProperty("name").GetString());
            }
            else
            {
                Assert.Equal(HttpMethod.Delete, request.Method);
                Assert.Equal("/v1/environments/env_123", request.RequestUri!.AbsolutePath);
            }
            return JsonResponse(new { id = "env_123" });
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, configureServices: services => UseStub(services, "mcp-anthropic", anthropic));

        const string create = "anthropic_environments_create";
        var createArgs = Tool(create, new { name = "Draft" });
        var pending = await Call(create, createArgs);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(createArgs, pending, "decline", new { });
        Assert.True(IsError(await Call(create, createArgs)));
        Assert.Equal(0, anthropic.Calls);
        ResumeReview(createArgs, pending, "accept", new { name = "Reviewed" });
        Assert.False(IsError(await Call(create, createArgs)));

        const string delete = "anthropic_environments_delete";
        var deleteArgs = Tool(delete, new { environmentId = "env_123" });
        pending = await Call(delete, deleteArgs);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(deleteArgs, pending, "accept", new { confirmation = "ENV_123" });
        Assert.True(IsError(await Call(delete, deleteArgs)));
        ResumeReview(deleteArgs, pending, "accept", new { confirmation = "env_123" });
        deleteArgs["arguments"] = new { environmentId = "env_other" };
        Assert.True(IsError(await Call(delete, deleteArgs)));
        Assert.Equal(1, anthropic.Calls);
        deleteArgs["arguments"] = new { environmentId = "env_123" };
        Assert.False(IsError(await Call(delete, deleteArgs)));
        Assert.False(IsError(await ProviderCall(host, endpoint, delete, new { environmentId = "env_123" }, headers: AnthropicCallerKey)));
        Assert.Equal(3, anthropic.Calls);

        async Task<JsonElement> Call(string tool, Dictionary<string, object> args) => Result(await ReadRpc(await host.McpAsync(endpoint,
            method: "tools/call", name: tool, parameters: args, clientCapabilities: AnthropicForm, headers: AnthropicCallerKey)));
    }

    [Fact]
    public async Task AnthropicReadsUseTheCorrectKeyAndProtectDelegatedMemory()
    {
        const string endpoint = "/anthropic-memories";
        const string origin = "https://api.anthropic.com";
        var paths = new List<(string, string)>();
        using var anthropic = new ProviderStub((request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            var key = request.Headers.GetValues("x-api-key").Single();
            Assert.Null(request.Headers.Authorization);
            paths.Add((key, path));
            var owner = path.EndsWith("store_owned", StringComparison.Ordinal) ? User : "aaaaaaaa-aaaa-4aaa-aaaa-aaaaaaaaaaaa";
            return Task.FromResult(JsonResponse(new
            {
                data = new[] { "example" },
                metadata = new Dictionary<string, string> { ["Owners"] = owner },
            }));
        });
        await using var header = await Fixture.StartAsync(headerAuth: true, configureServices: services => UseStub(services, "mcp-anthropic", anthropic));
        await using var entra = await Fixture.StartAsync(configureServices: services => UseStub(services, "mcp-anthropic", anthropic));
        var token = await ManagedToken(entra, Base + endpoint);
        Assert.True((await Read(header, "https://localhost" + endpoint, origin + "/v1/memory_stores/store_other/memories", headers: AnthropicCallerKey)).TryGetProperty("result", out _));
        Assert.True((await Read(entra, Base + endpoint, origin + "/v1/memory_stores/store_other/memories", token, AnthropicCallerKey)).TryGetProperty("error", out _));
        Assert.True((await Read(entra, Base + endpoint, origin + "/v1/memory_stores/store_owned/memories?limit=2", token, AnthropicCallerKey)).TryGetProperty("result", out _));
        Assert.True((await Read(header, "https://localhost" + endpoint, origin + "/v1/vaults", headers: AnthropicCallerKey)).TryGetProperty("error", out _));
        Assert.Equal(new (string, string)[]
        {
            ("caller-anthropic", "/v1/memory_stores/store_other/memories"),
            ("central-anthropic", "/v1/memory_stores/store_other"),
            ("central-anthropic", "/v1/memory_stores/store_owned"),
            ("central-anthropic", "/v1/memory_stores/store_owned/memories?limit=2"),
        }, paths);

        static async Task<JsonElement> Read(Fixture host, string endpoint, string uri, string? token = null, IReadOnlyDictionary<string, string>? headers = null) =>
            await ReadRpc(await host.McpAsync(endpoint, token, "resources/read", uri, parameters: new() { ["uri"] = uri }, headers: headers));
    }

    [Fact]
    public async Task HeaderSkillsDeployFromAnApprovedZipWithoutForwardingCredentials()
    {
        const string endpoint = "https://localhost/anthropic-skills";
        const string tool = "AnthropicSkills_Create";
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry("SKILL.md").Open()))
            await writer.WriteAsync("---\nname: example\ndescription: Example\n---\n");

        using var files = new ProviderStub((request, _) =>
        {
            Assert.Equal("https://files.example.test/skill.zip", request.RequestUri!.AbsoluteUri);
            Assert.False(request.Headers.Contains("x-api-key"));
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip.ToArray()) });
        });
        using var anthropic = new ProviderStub((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/skills", request.RequestUri!.AbsolutePath);
            Assert.Equal("caller-anthropic", request.Headers.GetValues("x-api-key").Single());
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            Assert.Contains(form, part => part.Headers.ContentDisposition?.FileName?.Trim('"') == "skill/SKILL.md");
            return Task.FromResult(JsonResponse(new { id = "skill_123" }));
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, overrides: new() { ["Mcp:AnthropicInputHosts:0"] = "files.example.test" },
            configureServices: services =>
            {
                UseStub(services, "mcp-anthropic-input", files);
                UseStub(services, "mcp-anthropic", anthropic);
            });
        Assert.True(IsError(await ProviderCall(host, endpoint, tool, new { displayTitle = "Example", folderUrl = "https://team.sharepoint.com/folder" }, headers: AnthropicCallerKey)));
        Assert.Equal(0, files.Calls);
        Assert.Equal(0, anthropic.Calls);
        var deployed = await ProviderCall(host, endpoint, tool, new { displayTitle = "Example", folderUrl = "https://files.example.test/skill.zip" }, headers: AnthropicCallerKey);
        Assert.False(IsError(deployed), deployed.GetRawText());
        Assert.Equal(1, files.Calls);
        Assert.Equal(1, anthropic.Calls);
    }
}

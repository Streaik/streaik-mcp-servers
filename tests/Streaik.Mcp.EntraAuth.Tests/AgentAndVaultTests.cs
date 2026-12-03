using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public partial class BridgeTests
{
    [Theory]
    [InlineData("google-agents", 5, 1, 2, 0, false)]
    [InlineData("openai-agents", 30, 1, 2, 0, false)]
    [InlineData("google-agent-editor", 23, 0, 0, 0, true)]
    [InlineData("azure-vault", 2, 1, 11, 7, true)]
    public async Task AgentAndVaultCatalogUsesPrimitiveToolsOnTheExpectedHosts(string id, int toolCount, int resources,
        int templates, int prompts, bool delegatedOnly)
    {
        await using var header = await Fixture.StartAsync(headerAuth: true);
        await using var entra = await Fixture.StartAsync();
        var endpoint = Base + "/" + id;
        using var local = await header.McpAsync("https://localhost/" + id);
        Assert.Equal(delegatedOnly ? HttpStatusCode.NotFound : HttpStatusCode.OK, local.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await entra.McpAsync(endpoint)).StatusCode);
        var token = await ReadWrapped(await entra.TokenAsync("default", Exchange(entra.Jwt(DefaultApp, Spa), endpoint)));
        var tools = await List("tools/list", "tools");
        Assert.Equal(toolCount, tools.GetArrayLength());
        if (!delegatedOnly)
        {
            var headerTools = Result(await ReadRpc(local)).GetProperty("tools");
            Assert.Equal(toolCount, headerTools.GetArrayLength());
            var schemas = headerTools.EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!, tool => tool.GetProperty("inputSchema"));
            Assert.All(tools.EnumerateArray(), tool => Assert.True(JsonElement.DeepEquals(
                schemas[tool.GetProperty("name").GetString()!], tool.GetProperty("inputSchema"))));
        }
        foreach (var tool in tools.EnumerateArray())
        foreach (var field in tool.GetProperty("inputSchema").GetProperty("properties").EnumerateObject())
        {
            var type = field.Value.GetProperty("type");
            if (type.ValueKind == JsonValueKind.Array) Assert.All(type.EnumerateArray(), value => AssertScalar(value.GetString()));
            else AssertScalar(type.GetString());
            Assert.DoesNotContain("raw JSON", field.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        if (resources > 0) Assert.Equal(resources, (await List("resources/list", "resources")).GetArrayLength());
        if (templates > 0) Assert.Equal(templates, (await List("resources/templates/list", "resourceTemplates")).GetArrayLength());
        if (prompts > 0) Assert.Equal(prompts, (await List("prompts/list", "prompts")).GetArrayLength());

        async Task<JsonElement> List(string method, string property) => Result(await ReadRpc(await entra.McpAsync(endpoint, token, method))).GetProperty(property);
        static void AssertScalar(string? kind) => Assert.Contains(kind, new[] { "string", "integer", "number", "boolean", "null" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiAgentSchemaUsesPublicOrDelegatedInputWithoutForwardingProviderCredentials(bool delegated)
    {
        const string tool = "openai_agents_text_json_schema_set";
        const string publicUrl = "https://files.example.test/output.json";
        const string protectedUrl = "https://tenant.sharepoint.com/sites/team/Docs/output.json";
        var endpoint = (delegated ? Base : "https://localhost") + "/openai-agents";
        using var publicFiles = new ProviderStub((request, _) =>
        {
            Assert.Equal(publicUrl, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(JsonResponse(new { type = "object" }));
        });
        using var graph = new ProviderStub((request, _) =>
        {
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Assert.Equal("Bearer downstream-token", request.Headers.Authorization?.ToString());
            var path = request.RequestUri.AbsolutePath;
            if (path.StartsWith("/v1.0/shares/u!", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(new { id = "schema", file = new { mimeType = "application/json" }, parentReference = new { driveId = "drive" } }));
            Assert.Equal("/v1.0/drives/drive/items/schema/content", path);
            return Task.FromResult(JsonResponse(new { type = "object" }));
        });
        using var provider = new ProviderStub(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/agents/agent_1", request.RequestUri!.AbsolutePath);
            Assert.Equal(delegated ? "Bearer central-openai" : "Bearer caller-openai", request.Headers.Authorization?.ToString());
            Assert.Equal("agents=v1", Assert.Single(request.Headers.GetValues("OpenAI-Beta")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var format = body.RootElement.GetProperty("text").GetProperty("format");
            Assert.Equal("object", format.GetProperty("schema").GetProperty("type").GetString());
            return JsonResponse(new { id = "agent_1" });
        });
        await using var host = await Fixture.StartAsync(headerAuth: !delegated,
            overrides: new() { ["Mcp:AgentInputHosts:0"] = "files.example.test" }, configureServices: services =>
            {
                UseStub(services, "mcp-openai-agents", provider);
                UseStub(services, "mcp-agent-input-file", publicFiles);
                UseStub(services, "mcp-graph-files", graph);
            });
        var token = delegated ? await ManagedToken(host, endpoint) : "caller-openai";
        var result = await ProviderCall(host, endpoint, tool, new { agentId = "agent_1", schemaFileUrl = publicUrl }, token);
        Assert.False(IsError(result), result.GetRawText());
        result = await ProviderCall(host, endpoint, tool, new { agentId = "agent_1", schemaFileUrl = protectedUrl }, token);
        Assert.Equal(!delegated, IsError(result));
        Assert.Equal(1, publicFiles.Calls);
        Assert.Equal(delegated ? 2 : 1, provider.Calls);
        Assert.Equal(delegated ? 2 : 0, graph.Calls);
        if (delegated) Assert.Equal("https://graph.microsoft.com/Files.ReadWrite", host.Entra.LastForm["scope"].ToString());
    }

    [Fact]
    public async Task AgentReviewAndTypedDeleteUseStructuredResultsAndOptionalFallback()
    {
        using var provider = new ProviderStub(async (request, ct) =>
        {
            Assert.Equal("caller-google", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Null(request.Headers.Authorization);
            if (request.Method == HttpMethod.Post)
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
                Assert.Equal("reviewed", body.GetProperty("id").GetString());
                Assert.Equal("google_search", body.GetProperty("tools")[0].GetProperty("type").GetString());
            }
            else
            {
                Assert.Equal(HttpMethod.Delete, request.Method);
                Assert.Equal("/v1beta/agents/reviewed", request.RequestUri!.AbsolutePath);
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "reviewed" }) };
        });
        await using var host = await Fixture.StartAsync(headerAuth: true, configureServices: services => UseStub(services, "mcp-google", provider));
        const string create = "google_agents_create", delete = "google_agents_delete";
        var parameters = Tool(create, new { id = "initial", googleWebSearch = true });
        var first = await Call(create, parameters, FormCapability);
        Assert.Equal("input_required", first.GetProperty("resultType").GetString());
        Assert.Equal(0, provider.Calls);
        parameters["requestState"] = first.GetProperty("requestState").GetString()!;
        parameters["inputResponses"] = new { reviewInputs = new { action = "accept", content = new { id = "reviewed", googleWebSearch = true } } };
        var created = await Call(create, parameters, FormCapability);
        Assert.Equal("reviewed", created.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Equal(1, provider.Calls);

        parameters = Tool(delete, new { agentId = "reviewed" });
        first = await Call(delete, parameters, FormCapability);
        Assert.Equal("input_required", first.GetProperty("resultType").GetString());
        parameters["requestState"] = first.GetProperty("requestState").GetString()!;
        parameters["inputResponses"] = new { confirmDelete = new { action = "accept", content = new { confirmation = "different" } } };
        Assert.True(IsError(await Call(delete, parameters, FormCapability)));
        parameters["inputResponses"] = new { confirmDelete = new { action = "decline" } };
        Assert.True(IsError(await Call(delete, parameters, FormCapability)));
        Assert.Equal(1, provider.Calls);
        parameters["inputResponses"] = new { confirmDelete = new { action = "accept", content = new { confirmation = "reviewed" } } };
        Assert.False(IsError(await Call(delete, parameters, FormCapability)));
        Assert.False(IsError(await Call(delete, Tool(delete, new { agentId = "reviewed" }), null)));
        Assert.Equal(3, provider.Calls);

        async Task<JsonElement> Call(string tool, Dictionary<string, object> arguments, object? caps) => Result(await ReadRpc(await host.McpAsync(
            "https://localhost/google-agents", method: "tools/call", name: tool, parameters: arguments, clientCapabilities: caps,
            headers: new Dictionary<string, string> { ["x-goog-api-key"] = "caller-google" })));
    }

    [Fact]
    public async Task AzureVaultUsesVaultAudienceAndDoesNotEchoSecretValues()
    {
        const string vaultUri = "https://test-vault.vault.azure.net/";
        const string tool = "azure_vault_secret_set";
        using var vault = new ProviderStub(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(new Uri(vaultUri + "secrets/Example?api-version=7.4"), request.RequestUri);
            Assert.Equal("Bearer downstream-token", request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("secret-text", body.RootElement.GetProperty("value").GetString());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = vaultUri + "secrets/Example/v1", value = "secret-text" }) };
        });
        var endpoint = Base + "/azure-vault";
        await using var host = await Fixture.StartAsync(configureServices: services => UseStub(services, "mcp-azure-vault", vault));
        var token = await ReadWrapped(await host.TokenAsync("default", Exchange(host.Jwt(DefaultApp, Spa), endpoint)));
        var parameters = Tool(tool, new { vaultUri, secretName = "Example", secretValue = "secret-text" });
        var review = Result(await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, parameters, FormCapability)));
        Assert.Equal("input_required", review.GetProperty("resultType").GetString());
        Assert.DoesNotContain("secret-text", review.GetRawText());
        Assert.Equal(0, vault.Calls);
        var result = Result(await ReadRpc(await host.McpAsync(endpoint, token, "tools/call", tool, parameters)));
        Assert.False(IsError(result), result.GetRawText());
        Assert.Equal("v1", result.GetProperty("structuredContent").GetProperty("secretVersion").GetString());
        Assert.DoesNotContain("secret-text", result.GetRawText());
        Assert.Equal("https://vault.azure.net/.default", host.Entra.LastForm["scope"].ToString());
        Assert.Equal(1, vault.Calls);
    }

    [Fact]
    public async Task GoogleAgentEditorCreatesAndDeploysOneDriveDraftWithSeparateCredentials()
    {
        const string basePath = "/v1.0/drives/drive";
        const string file = basePath + "/root:/google-agents/example/agent.json";
        string? stored = null;
        using var graph = new ProviderStub(async (request, ct) =>
        {
            Assert.Equal("Bearer downstream-token", request.Headers.Authorization?.ToString());
            Assert.False(request.Headers.Contains("x-goog-api-key"));
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get) return path switch
            {
                "/v1.0/me/drive" => JsonResponse(new { id = "drive" }),
                basePath + "/root:/google-agents/example" => new(HttpStatusCode.NotFound),
                basePath + "/root:/google-agents" => JsonResponse(new { id = "root", folder = new { } }),
                file => JsonResponse(new { id = "file", file = new { mimeType = "application/json" } }),
                basePath + "/items/file/content" => new(HttpStatusCode.OK) { Content = new StringContent(Assert.IsType<string>(stored)) },
                _ => throw new InvalidOperationException("Unexpected Graph read: " + path),
            };
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal(basePath + "/items/root/children", path);
                using var folder = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal("example", folder.RootElement.GetProperty("name").GetString());
                return JsonResponse(new { id = "draft", folder = new { } });
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(file + ":/content", path);
            stored = await request.Content!.ReadAsStringAsync(ct);
            using var body = JsonDocument.Parse(stored);
            Assert.Equal("example", body.RootElement.GetProperty("id").GetString());
            return JsonResponse(new { id = "file" });
        });
        using var google = new ProviderStub(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1beta/agents", request.RequestUri!.AbsolutePath);
            Assert.Equal("central-google", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Null(request.Headers.Authorization);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("example", body.RootElement.GetProperty("id").GetString());
            return JsonResponse(new { id = "example" });
        });
        await using var host = await Fixture.StartAsync(configureServices: services =>
        {
            UseStub(services, "mcp-google", google);
            UseStub(services, "mcp-graph-files", graph);
        });
        var endpoint = Base + "/google-agent-editor";
        var token = await ManagedToken(host, endpoint);
        var args = new { draftName = "example" };
        var create = await ProviderCall(host, endpoint, "google_agent_editor_create", args, token);
        Assert.False(IsError(create), create.GetRawText());
        Assert.Equal("/google-agents/example/agent.json", create.GetProperty("structuredContent").GetProperty("path").GetString());
        var deploy = await ProviderCall(host, endpoint, "google_agent_editor_deploy", args, token);
        Assert.False(IsError(deploy), deploy.GetRawText());
        Assert.Equal("example", deploy.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Equal(1, google.Calls);
        Assert.Equal("https://graph.microsoft.com/Files.ReadWrite", host.Entra.LastForm["scope"].ToString());
    }
}

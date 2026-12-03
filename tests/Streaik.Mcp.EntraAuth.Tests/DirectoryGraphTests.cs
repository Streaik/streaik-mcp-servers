using System.Net;
using System.Text.Json;
using Streaik.Mcp.Servers;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string Users = Base + "/microsoft-users";
    private const string UserManagement = Base + "/microsoft-user-management";
    private const string GroupByDepartment = "graph_users_group_users_by_department";
    private const string AddUser = "graph_users_add_user_to_group";
    private const string CreateUser = "graph_users_create_user";
    private const string UpdateUser = "graph_users_update_user";
    private const string DeleteUser = "graph_users_delete_user";
    private const string InitialPassword = "Mock-only-password-12!";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryGroupingFollowsPagesAndKeepsStableOrdering(bool includeDisabled)
    {
        const string next = "https://graph.microsoft.com/beta/users?$skiptoken=next";
        using var graph = new ToolGraphStub(call =>
        {
            Assert.Equal("GET", call.Method);
            Assert.Equal("/beta/users", call.Uri.AbsolutePath);
            Assert.Equal("downstream-token", call.Bearer);
            if (call.Uri.AbsoluteUri == next)
                return GraphJson(new { value = new[] { new { department = "engineering", userPrincipalName = "ada@example.test" } } });
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(call.Uri.Query);
            Assert.Equal(!includeDisabled, query.TryGetValue("$filter", out var filter));
            if (!includeDisabled) Assert.Equal("accountEnabled eq true", filter.ToString());
            return GraphJson(new Dictionary<string, object>
            {
                ["@odata.nextLink"] = next,
                ["value"] = new[] { new { department = "Engineering", userPrincipalName = "zoe@example.test" }, new { department = "", userPrincipalName = "no-dept@example.test" } },
            });
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, Users);
        var result = await GraphCall(host, Users, token, GroupByDepartment, new { includeDisabled, includeEmpty = includeDisabled });
        var departments = result.GetProperty("structuredContent").GetProperty("departments");
        Assert.Equal(includeDisabled ? 2 : 1, departments.GetArrayLength());
        if (includeDisabled) Assert.Equal("(none)", departments[0].GetProperty("department").GetString());
        var engineering = departments[departments.GetArrayLength() - 1];
        Assert.Equal("Engineering", engineering.GetProperty("department").GetString());
        Assert.Equal(new[] { "ada@example.test", "zoe@example.test" }, engineering.GetProperty("users").EnumerateArray().Select(user => user.GetString()));
        Assert.Equal(2, graph.Calls.Count);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.McpAsync(UserManagement, token)).StatusCode);
    }

    [Fact]
    public async Task DirectoryPhotoReadReturnsUnmodifiedBytesThroughDelegation()
    {
        var bytes = new byte[] { 0xff, 0xd8, 0x01, 0x00, 0xff, 0xd9 };
        using var graph = new ToolGraphStub(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        await using var host = await Fixture.StartAsync(graphReads: graph);
        var token = await GraphToken(host, Users);
        const string uri = "https://graph.microsoft.com/beta/users/ada%40example.test/photos/48x48/$value";
        var result = await ReadRpc(await host.McpAsync(Users, token, "resources/read", uri, new() { ["uri"] = uri }));
        var photo = result.GetProperty("result").GetProperty("contents")[0];
        Assert.Equal(uri, photo.GetProperty("uri").GetString());
        Assert.Equal("application/octet-stream", photo.GetProperty("mimeType").GetString());
        Assert.Equal(bytes, photo.GetProperty("blob").GetBytesFromBase64());
        Assert.Equal("downstream-token", Assert.Single(graph.Calls).Bearer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryMutationsProceedWithoutForms(bool urlOnly)
    {
        using var graph = new ToolGraphStub(call => (call.Method, Uri.UnescapeDataString(call.Uri.AbsolutePath)) switch
        {
            ("POST", "/beta/users") => GraphJson(new { id = "user-1", passwordProfile = new { password = InitialPassword } }, HttpStatusCode.Created),
            ("GET", "/beta/users/ada@example.test") => GraphJson(new { id = "user-1", displayName = "Ada", department = "Research" }),
            ("PATCH", "/beta/users/user-1") or ("DELETE", "/beta/users/user-1") or ("POST", "/beta/groups/group-1/members/$ref") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException($"Unexpected {call.Method} {call.Uri.AbsolutePath}"),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, UserManagement);
        var caps = urlOnly ? new { elicitation = new { url = new { } } } : null;
        foreach (var (name, args) in new (string, object)[]
        {
            (CreateUser, new { displayName = "Ada", userPrincipalName = "ada@example.test", mailNickname = "ada", businessPhone = "1234", password = InitialPassword }),
            (AddUser, new { userId = "user-1", groupId = "group-1" }),
            (UpdateUser, new { userId = "ada@example.test", useageLocation = "NL" }),
            (DeleteUser, new { userId = "ada@example.test" }),
        })
        {
            var result = (await ReadRpc(await host.McpAsync(UserManagement, token, "tools/call", name, Tool(name, args), caps))).GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
            Assert.False(result.TryGetProperty("inputRequests", out _), result.GetRawText());
            Assert.DoesNotContain(InitialPassword, result.GetRawText());
        }
        var created = Body(Assert.Single(graph.Calls, call => call.Uri.AbsolutePath == "/beta/users"));
        Assert.True(created.GetProperty("accountEnabled").GetBoolean());
        Assert.Equal("1234", created.GetProperty("businessPhones")[0].GetString());
        Assert.True(created.GetProperty("passwordProfile").GetProperty("forceChangePasswordNextSignIn").GetBoolean());
        Assert.Equal(InitialPassword, created.GetProperty("passwordProfile").GetProperty("password").GetString());
        var membership = Body(Assert.Single(graph.Calls, call => call.Uri.AbsolutePath.EndsWith("/$ref", StringComparison.Ordinal)));
        Assert.Equal("https://graph.microsoft.com/beta/users/user-1", membership.GetProperty("@odata.id").GetString());
        var patch = Body(Assert.Single(graph.Calls, call => call.Method == "PATCH"));
        Assert.Equal("NL", patch.GetProperty("usageLocation").GetString());
        Assert.False(patch.TryGetProperty("department", out _));
        Assert.False(patch.TryGetProperty("accountEnabled", out _));
        Assert.Single(graph.Calls, call => call.Method == "DELETE");
    }

    [Fact]
    public async Task DirectoryMutationFormsApplyEditsAndPinDeleteToTheResolvedUser()
    {
        var id = "user-1";
        using var graph = new ToolGraphStub(call => call.Method switch
        {
            "GET" => GraphJson(new { id, displayName = "Ada", accountEnabled = true }),
            "POST" when call.Uri.AbsolutePath == "/beta/users" => GraphJson(new { id = "new-user" }, HttpStatusCode.Created),
            _ => new(HttpStatusCode.NoContent),
        });
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, UserManagement);
        var caps = new { elicitation = new { form = new { } } };

        await Review(CreateUser, new { displayName = "Draft", userPrincipalName = "new@example.test", mailNickname = "new", password = InitialPassword },
            new { displayName = "New user", userPrincipalName = "new@example.test", mailNickname = "new", forceChangePasswordNextSignIn = true },
            fields => Assert.False(fields.TryGetProperty("password", out _)));
        await Review(AddUser, new { userId = "user-1", groupId = "group-1" }, new { userId = "user-2", groupId = "group-2" });
        await Review(UpdateUser, new { userId = "ada@example.test", displayName = "Draft" }, new { displayName = "Reviewed" },
            fields => Assert.True(fields.GetProperty("accountEnabled").GetProperty("default").GetBoolean()));
        await Review(DeleteUser, new { userId = "ada@example.test" }, new { name = "Ada" });

        var writes = graph.Calls.Where(call => call.Method != "GET").ToArray();
        Assert.Equal(4, writes.Length);
        Assert.Equal("New user", Body(writes[0]).GetProperty("displayName").GetString());
        Assert.Equal("/beta/groups/group-2/members/$ref", writes[1].Uri.AbsolutePath);
        Assert.Equal("https://graph.microsoft.com/beta/users/user-2", Body(writes[1]).GetProperty("@odata.id").GetString());
        Assert.Equal("Reviewed", Body(writes[2]).GetProperty("displayName").GetString());
        Assert.Equal("/beta/users/user-1", writes[3].Uri.AbsolutePath);

        async Task Review(string name, object args, object accepted, Action<JsonElement>? validateFields = null)
        {
            var parameters = Tool(name, args);
            var writesBefore = graph.Calls.Count(call => call.Method != "GET");
            var pending = await Call();
            Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
            Assert.DoesNotContain(InitialPassword, pending.GetRawText());
            var request = Assert.Single(pending.GetProperty("inputRequests").EnumerateObject());
            validateFields?.Invoke(request.Value.GetProperty("params").GetProperty("requestedSchema").GetProperty("properties"));
            parameters["requestState"] = pending.GetProperty("requestState").GetString()!;
            foreach (var action in new[] { "decline", "cancel" })
            {
                SetResponse(action, accepted);
                Assert.True((await Call()).GetProperty("isError").GetBoolean());
            }
            if (name == DeleteUser)
            {
                SetResponse("accept", new { name = "Wrong" });
                Assert.True((await Call()).GetProperty("isError").GetBoolean());
                id = "different-user-with-the-same-display-name";
                SetResponse("accept", accepted);
                Assert.True((await Call()).GetProperty("isError").GetBoolean());
                id = "user-1";
            }
            Assert.Equal(writesBefore, graph.Calls.Count(call => call.Method != "GET"));
            SetResponse("accept", accepted);
            var result = await Call();
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
            Assert.Equal(writesBefore + 1, graph.Calls.Count(call => call.Method != "GET"));

            void SetResponse(string action, object content) => parameters["inputResponses"] = new Dictionary<string, object> { [request.Name] = new { action, content } };
            async Task<JsonElement> Call() => (await ReadRpc(await host.McpAsync(UserManagement, token, "tools/call", name, parameters, caps))).GetProperty("result");
        }
    }

    private static JsonElement Body(ToolGraphCall call) => JsonSerializer.Deserialize<JsonElement>(call.Body!);
}

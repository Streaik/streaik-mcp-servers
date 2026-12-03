using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string SitesEndpoint = Base + "/microsoft-sites";
    private const string PagesEndpoint = Base + "/microsoft-sharepoint-pages";
    private const string ContactsEndpoint = Base + "/microsoft-contacts";

    [Fact]
    public async Task SitesContentTypeRemovalUsesOneFormWhenTargetsAreOmitted()
    {
        using var graph = new ToolGraphStub(call => call.Method == "GET"
            ? GraphJson(new { value = new[] { new { id = "0x0101", name = "Document" } } })
            : new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, SitesEndpoint);
        const string name = "graph_sharepoint_remove_content_type_from_list";
        var args = Tool(name, new { });
        var pending = await CallReviewedAsync(host, SitesEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);

        ResumeReview(args, pending, "accept", new { siteId = "site-1", listId = "list-1", contentTypeId = "0x0101", confirmation = "other" });
        Assert.True((await CallReviewedAsync(host, SitesEndpoint, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);

        ResumeReview(args, pending, "accept", new { siteId = "site-1", listId = "list-1", contentTypeId = "0x0101", confirmation = "0x0101" });
        var confirmed = await CallReviewedAsync(host, SitesEndpoint, token, name, args);
        Assert.True(confirmed.GetProperty("structuredContent").GetProperty("removed").GetBoolean());
        Assert.Equal("/beta/sites/site-1/lists/list-1/contentTypes/0x0101", Assert.Single(graph.Calls, call => call.Method == "DELETE").Uri.AbsolutePath);
    }

    [Fact]
    public async Task PageCreationUsesReviewedHtmlAndDoesNotPostOnCancel()
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new { id = "page-1", title = "Reviewed page" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, PagesEndpoint);
        const string name = "graph_sharepoint_pages_create";
        var args = Tool(name, new { siteId = "site-1", title = "Draft" });
        var pending = await CallReviewedAsync(host, PagesEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "cancel", new { });
        Assert.True((await CallReviewedAsync(host, PagesEndpoint, token, name, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);

        ResumeReview(args, pending, "accept", new { title = "Reviewed page", introductoryHtml = "<p>Reviewed body</p>", showComments = false });
        var created = await CallReviewedAsync(host, PagesEndpoint, token, name, args);
        Assert.Equal("page-1", created.GetProperty("structuredContent").GetProperty("id").GetString());
        var post = Assert.Single(graph.Calls);
        Assert.Equal("POST", post.Method);
        Assert.Equal("/beta/sites/site-1/pages", post.Uri.AbsolutePath);
        var body = JsonSerializer.Deserialize<JsonElement>(post.Body!);
        Assert.Equal("Reviewed-page.aspx", body.GetProperty("name").GetString());
        Assert.False(body.GetProperty("showComments").GetBoolean());
        Assert.Equal("<p>Reviewed body</p>", body.GetProperty("canvasLayout").GetProperty("horizontalSections")[0]
            .GetProperty("columns")[0].GetProperty("webparts")[0].GetProperty("innerHtml").GetString());
    }

    [Theory]
    [InlineData(PagesEndpoint, "graph_sharepoint_pages_delete", "/beta/sites/site-1/pages/item-1")]
    [InlineData(ContactsEndpoint, "graph_contacts_delete_contact_folder", "/beta/me/contactFolders/item-1")]
    public async Task GraphDeleteRequiresMatchingConfirmationOnlyForFormClients(string endpoint, string tool, string path)
    {
        using var graph = new ToolGraphStub(_ => new(HttpStatusCode.NoContent));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, endpoint);
        object arguments = endpoint == PagesEndpoint ? new { siteId = "site-1", pageId = "item-1" } : new { folderId = "item-1" };
        var args = Tool(tool, arguments);
        var pending = await CallReviewedAsync(host, endpoint, token, tool, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        ResumeReview(args, pending, "accept", new { name = "ITEM-1" });
        Assert.True((await CallReviewedAsync(host, endpoint, token, tool, args)).GetProperty("isError").GetBoolean());
        Assert.Empty(graph.Calls);
        ResumeReview(args, pending, "accept", new { name = "item-1" });
        Assert.Contains("deleted", (await CallReviewedAsync(host, endpoint, token, tool, args)).GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("deleted", (await GraphCall(host, endpoint, token, tool, arguments)).GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(2, graph.Calls.Count);
        Assert.All(graph.Calls, call =>
        {
            Assert.Equal("DELETE", call.Method);
            Assert.Equal(path, call.Uri.AbsolutePath);
        });
    }

    [Fact]
    public async Task ContactUpdatePreservesEmailWhenTheFormOnlyEditsTheName()
    {
        using var graph = new ToolGraphStub(_ => GraphJson(new
        {
            id = "contact-1", givenName = "Ada", emailAddresses = new[] { new { address = "ada@example.test", type = "main" } },
        }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, ContactsEndpoint);
        const string name = "graph_contacts_update_contact";
        var args = Tool(name, new { contactId = "contact-1", givenName = "Proposed" });
        var pending = await CallReviewedAsync(host, ContactsEndpoint, token, name, args);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Contains("ada@example.test", pending.GetRawText());
        Assert.All(graph.Calls, call => Assert.Equal("GET", call.Method));

        ResumeReview(args, pending, "accept", new { givenName = "Reviewed" });
        var updated = await CallReviewedAsync(host, ContactsEndpoint, token, name, args);
        Assert.Equal("contact-1", updated.GetProperty("structuredContent").GetProperty("id").GetString());
        var patch = Assert.Single(graph.Calls, call => call.Method == "PATCH");
        Assert.Equal("/beta/me/contacts/contact-1", patch.Uri.AbsolutePath);
        var body = JsonSerializer.Deserialize<JsonElement>(patch.Body!);
        Assert.Equal("Reviewed", body.GetProperty("givenName").GetString());
        Assert.Equal("ada@example.test", body.GetProperty("emailAddresses")[0].GetProperty("address").GetString());
    }
}

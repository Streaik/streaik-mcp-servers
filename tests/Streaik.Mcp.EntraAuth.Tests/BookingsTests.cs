using System.Net;
using System.Text.Json;

namespace Streaik.Mcp.EntraAuth.Tests;

public sealed partial class BridgeTests
{
    private const string BookingsEndpoint = Base + "/microsoft-bookings";
    private const string BookingsBusiness = "booking@example.test";
    private const string BookingsPath = "/beta/solutions/bookingBusinesses/" + BookingsBusiness;

    [Fact]
    public async Task BookingsPublishesTheNineToolInputContracts()
    {
        await using var host = await Fixture.StartAsync();
        var token = await GraphToken(host, BookingsEndpoint);
        var tools = (await ReadRpc(await host.McpAsync(BookingsEndpoint, token, "tools/list")))
            .GetProperty("result").GetProperty("tools");
        const string appointmentOptions = "customerPhone customerId staffMemberIdsCsv serviceNotes";
        const string appointmentFields = "serviceId start end timeZone customerName customerEmailAddress";
        const string serviceOptions = "description notes isHiddenFromCustomers isLocationOnline staffMemberIdsCsv";
        (string Tool, string Required, string Optional)[] contracts =
        [
            ("create_appointment", "businessId " + appointmentFields, appointmentOptions),
            ("update_appointment", "businessId appointmentId", appointmentFields + " " + appointmentOptions),
            ("delete_appointment", "businessId appointmentId", ""),
            ("create_service", "businessId displayName defaultDurationMinutes", serviceOptions),
            ("update_service", "businessId serviceId", "displayName defaultDurationMinutes " + serviceOptions),
            ("delete_service", "businessId serviceId", ""),
            ("create_customer", "businessId displayName emailAddress", ""),
            ("update_customer", "businessId customerId", "displayName emailAddress"),
            ("delete_customer", "businessId customerId", ""),
        ];
        Assert.Equal(contracts.Length, tools.GetArrayLength());
        foreach (var (name, required, optional) in contracts)
        {
            var tool = Assert.Single(tools.EnumerateArray(), item => item.GetProperty("name").GetString() == "graph_bookings_" + name);
            var schema = tool.GetProperty("inputSchema");
            Assert.Equal(required.Split(' '), schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal((required + " " + optional).Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal),
                schema.GetProperty("properties").EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task BookingsWritesUseProvidedArgumentsWithoutFormSupport()
    {
        using var graph = new ToolGraphStub(call => call.Method == "DELETE"
            ? new(HttpStatusCode.NoContent) : GraphJson(new { id = "booking-item" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, BookingsEndpoint);
        const string start = "2026-12-08T09:30:00+01:00";
        const string end = "2026-12-08T10:00:00+01:00";
        (string Tool, string Method, string Path, object Arguments)[] operations =
        [
            ("create_appointment", "POST", "/appointments", new { businessId = BookingsBusiness, serviceId = "service-1", start, end,
                timeZone = "Europe/Amsterdam", customerName = "Ada", customerEmailAddress = "ada@example.test", staffMemberIdsCsv = "staff-1, staff-2" }),
            ("update_appointment", "PATCH", "/appointments/appointment-1", new { businessId = BookingsBusiness, appointmentId = "appointment-1", serviceNotes = "Updated" }),
            ("delete_appointment", "DELETE", "/appointments/appointment-1", new { businessId = BookingsBusiness, appointmentId = "appointment-1" }),
            ("create_service", "POST", "/services", new { businessId = BookingsBusiness, displayName = "Consultation", defaultDurationMinutes = 30 }),
            ("update_service", "PATCH", "/services/service-1", new { businessId = BookingsBusiness, serviceId = "service-1", isLocationOnline = false }),
            ("delete_service", "DELETE", "/services/service-1", new { businessId = BookingsBusiness, serviceId = "service-1" }),
            ("create_customer", "POST", "/customers", new { businessId = BookingsBusiness, displayName = "Ada", emailAddress = "ada@example.test" }),
            ("update_customer", "PATCH", "/customers/customer-1", new { businessId = BookingsBusiness, customerId = "customer-1", displayName = "Ada Lovelace" }),
            ("delete_customer", "DELETE", "/customers/customer-1", new { businessId = BookingsBusiness, customerId = "customer-1" }),
        ];
        foreach (var (tool, method, path, arguments) in operations)
        {
            var previous = graph.Calls.Count;
            var result = await GraphCall(host, BookingsEndpoint, token, "graph_bookings_" + tool, arguments);
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
            var call = Assert.Single(graph.Calls.Skip(previous));
            Assert.Equal(method, call.Method);
            Assert.Equal(BookingsPath + path, Uri.UnescapeDataString(call.Uri.AbsolutePath));
            Assert.Equal("downstream-token", call.Bearer);
            if (method != "DELETE") Assert.Equal("booking-item", result.GetProperty("structuredContent").GetProperty("id").GetString());
        }

        var appointment = JsonSerializer.Deserialize<JsonElement>(graph.Calls[0].Body!);
        Assert.Equal("2026-12-08T09:30:00.0000000", appointment.GetProperty("start").GetProperty("dateTime").GetString());
        Assert.Equal("Europe/Amsterdam", appointment.GetProperty("start").GetProperty("timeZone").GetString());
        Assert.Equal("ada@example.test", appointment.GetProperty("customers")[0].GetProperty("emailAddress").GetString());
        Assert.Equal(new[] { "staff-1", "staff-2" }, appointment.GetProperty("staffMemberIds").EnumerateArray().Select(item => item.GetString()));
        var appointmentPatch = JsonSerializer.Deserialize<JsonElement>(graph.Calls[1].Body!);
        Assert.Equal("Updated", appointmentPatch.GetProperty("serviceNotes").GetString());
        Assert.False(appointmentPatch.TryGetProperty("serviceId", out _));
        Assert.Equal("PT30M", JsonSerializer.Deserialize<JsonElement>(graph.Calls[3].Body!).GetProperty("defaultDuration").GetString());
        var servicePatch = JsonSerializer.Deserialize<JsonElement>(graph.Calls[4].Body!);
        Assert.False(servicePatch.GetProperty("isLocationOnline").GetBoolean());
        Assert.False(servicePatch.TryGetProperty("defaultDuration", out _));
        Assert.False(JsonSerializer.Deserialize<JsonElement>(graph.Calls[7].Body!).TryGetProperty("emailAddress", out _));
    }

    [Fact]
    public async Task BookingsUsesReviewedValuesAndRequiresConfirmationWhenFormsAreAvailable()
    {
        using var graph = new ToolGraphStub(call => call.Method == "DELETE"
            ? new(HttpStatusCode.NoContent) : GraphJson(new { id = "customer-1" }));
        await using var host = await Fixture.StartAsync(graphTools: graph);
        var token = await GraphToken(host, BookingsEndpoint);
        const string create = "graph_bookings_create_customer";
        var createArgs = Tool(create, new { businessId = BookingsBusiness, displayName = "Original", emailAddress = "ada@example.test" });
        var createPending = await CallReviewedAsync(host, BookingsEndpoint, token, create, createArgs);
        Assert.Equal("input_required", createPending.GetProperty("resultType").GetString());
        Assert.Empty(graph.Calls);
        ResumeReview(createArgs, createPending, "accept", new { displayName = "Reviewed", emailAddress = "ada@example.test" });
        await CallReviewedAsync(host, BookingsEndpoint, token, create, createArgs);
        var post = Assert.Single(graph.Calls);
        Assert.Equal("Reviewed", JsonSerializer.Deserialize<JsonElement>(post.Body!).GetProperty("displayName").GetString());

        const string update = "graph_bookings_update_customer";
        var updateArgs = Tool(update, new { businessId = BookingsBusiness, customerId = "customer-1", displayName = "Proposed" });
        var updatePending = await CallReviewedAsync(host, BookingsEndpoint, token, update, updateArgs);
        Assert.Equal("input_required", updatePending.GetProperty("resultType").GetString());
        Assert.Single(graph.Calls);
        ResumeReview(updateArgs, updatePending, "accept", new { displayName = "Corrected" });
        await CallReviewedAsync(host, BookingsEndpoint, token, update, updateArgs);
        var patch = Assert.Single(graph.Calls, call => call.Method == "PATCH");
        Assert.Equal("Corrected", JsonSerializer.Deserialize<JsonElement>(patch.Body!).GetProperty("displayName").GetString());

        const string delete = "graph_bookings_delete_customer";
        var deleteArgs = Tool(delete, new { businessId = BookingsBusiness, customerId = "customer-1" });
        var pending = await CallReviewedAsync(host, BookingsEndpoint, token, delete, deleteArgs);
        Assert.Equal("input_required", pending.GetProperty("resultType").GetString());
        Assert.Contains("customer-1", pending.GetRawText());
        ResumeReview(deleteArgs, pending, "decline", new { });
        Assert.True((await CallReviewedAsync(host, BookingsEndpoint, token, delete, deleteArgs)).GetProperty("isError").GetBoolean());
        ResumeReview(deleteArgs, pending, "accept", new { name = "customer-2" });
        Assert.True((await CallReviewedAsync(host, BookingsEndpoint, token, delete, deleteArgs)).GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(graph.Calls, call => call.Method == "DELETE");

        ResumeReview(deleteArgs, pending, "accept", new { name = "customer-1" });
        var confirmed = await CallReviewedAsync(host, BookingsEndpoint, token, delete, deleteArgs);
        Assert.Contains("deleted", confirmed.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(BookingsPath + "/customers/customer-1",
            Uri.UnescapeDataString(Assert.Single(graph.Calls, call => call.Method == "DELETE").Uri.AbsolutePath));
    }
}

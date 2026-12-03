using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta;
using Microsoft.Graph.Beta.Models;
using Microsoft.Graph.Beta.Users.Item.AssignLicense;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphLicensing
{
    [Description("Assign a license SKU to a user by SKU ID.")]
    [McpServerTool(Name = "graph_users_assign_license", Title = "Assign license to user",
        OpenWorld = false, Destructive = true, ReadOnly = false, Idempotent = false)]
    public static Task<CallToolResult> GraphUsers_AssignLicense(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The user id or UPN.")] string userId,
        [Description("The license SKU id (GUID).")] string skuId,
        CancellationToken cancellationToken = default) => ChangeLicense(requestContext, userId, skuId, true, cancellationToken);

    [Description("Revoke a license SKU from a user by SKU ID.")]
    [McpServerTool(Name = "graph_users_revoke_license", Title = "Revoke license from user",
        OpenWorld = false, Destructive = true, ReadOnly = false, Idempotent = false)]
    public static Task<CallToolResult> GraphUsers_RevokeLicense(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The user id or UPN.")] string userId,
        [Description("The license SKU id (GUID).")] string skuId,
        CancellationToken cancellationToken = default) => ChangeLicense(requestContext, userId, skuId, false, cancellationToken);

    private static Task<CallToolResult> ChangeLicense(RequestContext<CallToolRequestParams> context,
        string userId, string skuId, bool assign, CancellationToken ct) => context.WithOboGraphClient(async client =>
    {
        var input = context.Elicit(new GraphLicenseChange { UserId = userId, SkuId = skuId }, ct,
            assign ? "assign" : "revoke");
        var user = GraphToolSupport.ValidateId(input.UserId);
        if (!Guid.TryParse(input.SkuId, out var sku) || sku == Guid.Empty)
            throw new ValidationException("The license SKU ID must be a GUID.");

        return await context.WithStructuredContent(() => client.Users[user].AssignLicense.PostAsync(new AssignLicensePostRequestBody
        {
            AddLicenses = assign ? [new AssignedLicense { SkuId = sku }] : [],
            RemoveLicenses = assign ? [] : [sku],
        }, cancellationToken: ct));
    });

    [Description("Provide the user and license SKU to {0}.")]
    private sealed class GraphLicenseChange
    {
        [Required, Description("The user id or UPN.")]
        public string UserId { get; set; } = default!;
        [Required, Description("The license SKU id (GUID).")]
        public string SkuId { get; set; } = default!;
    }

    [Description("Get user SKUs grouped by department. If departmentName is set, only include that department.")]
    [McpServerTool(Name = "graph_users_get_user_skus_per_department", Title = "Get user SKUs per department",
        UseStructuredContent = true, OutputSchemaType = typeof(UserSkuDepartmentList),
        ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphUsers_GetUserSkusPerDepartment(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional department name to filter by.")] string? departmentName = null,
        CancellationToken cancellationToken = default) => Report(requestContext, departmentName, cancellationToken);

    // Retain the existing callable alias, but do not advertise any MCP App UI metadata.
    [Description("Render user SKUs grouped by department in a UI widget.")]
    [McpServerTool(Name = "graph_users_render_user_skus_per_department_widget", Title = "User SKUs per department widget",
        UseStructuredContent = true, OutputSchemaType = typeof(UserSkuDepartmentList),
        ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    public static Task<CallToolResult> GraphUsers_RenderUserSkusPerDepartmentWidget(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional department name to render.")] string? departmentName = null,
        CancellationToken cancellationToken = default) => Report(requestContext, departmentName, cancellationToken);

    private static Task<CallToolResult> Report(RequestContext<CallToolRequestParams> context, string? departmentName,
        CancellationToken ct) => context.WithOboGraphClient(client => context.WithStructuredContent(() => GetUserSkusPerDepartment(client, departmentName, ct)));

    private static async Task<UserSkuDepartmentList?> GetUserSkusPerDepartment(GraphServiceClient client, string? departmentName, CancellationToken ct)
    {
        var skus = await client.SubscribedSkus.GetAsync(config => config.QueryParameters.Select = ["skuId", "skuPartNumber"], ct);
        var skuMap = new Dictionary<Guid, string>();
        foreach (var sku in skus?.Value ?? [])
            if (sku.SkuId is Guid id && !string.IsNullOrWhiteSpace(sku.SkuPartNumber)) skuMap[id] = sku.SkuPartNumber;

        var filter = "userType eq 'Member' and accountEnabled eq true";
        if (!string.IsNullOrWhiteSpace(departmentName)) filter += $" and department eq '{departmentName.Replace("'", "''")}'";
        var users = await client.Users.GetAsync(config =>
        {
            config.QueryParameters.Filter = filter;
            config.QueryParameters.Select = ["userPrincipalName", "assignedLicenses", "department"];
            config.QueryParameters.Top = 999;
        }, ct);

        var result = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in users?.Value ?? [])
        {
            // Match the existing report: without a department argument, show ungrouped users.
            if (string.IsNullOrWhiteSpace(user.UserPrincipalName) ||
                (string.IsNullOrEmpty(departmentName) && !string.IsNullOrEmpty(user.Department))) continue;
            var licenses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var license in user.AssignedLicenses ?? [])
                if (license.SkuId is Guid id && skuMap.TryGetValue(id, out var sku)) licenses.Add(sku);
            if (licenses.Count == 0) continue;
            var department = string.IsNullOrWhiteSpace(user.Department) ? "(Blank)" : user.Department;
            if (!result.TryGetValue(department, out var group)) result[department] = group = new(StringComparer.OrdinalIgnoreCase);
            group[user.UserPrincipalName] = [.. licenses.Order(StringComparer.OrdinalIgnoreCase)];
        }

        return new()
        {
            Departments = [.. result.OrderBy(department => department.Key, StringComparer.OrdinalIgnoreCase).Select(department => new UserSkuDepartment
            {
                Name = department.Key,
                Users = [.. department.Value.OrderBy(user => user.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(user => new UserSkuUser { UserId = user.Key, Skus = user.Value })],
            })],
        };
    }

    public sealed class UserSkuDepartmentList
    {
        [JsonPropertyName("departments")]
        public List<UserSkuDepartment> Departments { get; set; } = [];
    }

    public sealed class UserSkuDepartment
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = default!;
        [JsonPropertyName("users")]
        public List<UserSkuUser> Users { get; set; } = [];
    }

    public sealed class UserSkuUser
    {
        [JsonPropertyName("userId")]
        public string UserId { get; set; } = default!;
        [JsonPropertyName("skus")]
        public List<string> Skus { get; set; } = [];
    }
}

using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphUsers
{
    [Description("List all users grouped by department.")]
    [McpServerTool(Title = "Group users by department", OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(UsersByDepartmentResult), ReadOnly = true)]
    public static Task<CallToolResult> GraphUsers_GroupUsersByDepartment(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Include users without a department (null/empty). Default is false.")] bool includeEmpty = false,
        [Description("Include disabled users. Default is false.")] bool includeDisabled = false,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client => requestContext.WithStructuredContent(async () =>
        {
            var departments = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var page = await client.Users.GetAsync(request =>
            {
                request.QueryParameters.Select = ["id", "userPrincipalName", "department"];
                request.QueryParameters.Top = 999;
                if (!includeDisabled) request.QueryParameters.Filter = "accountEnabled eq true";
            }, cancellationToken);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (page is not null)
            {
                foreach (var user in page.Value ?? [])
                {
                    var department = user.Department;
                    if (string.IsNullOrWhiteSpace(department))
                    {
                        if (!includeEmpty) continue;
                        department = "(none)";
                    }

                    if (!departments.TryGetValue(department, out var users)) departments[department] = users = [];
                    if (!string.IsNullOrWhiteSpace(user.UserPrincipalName)) users.Add(user.UserPrincipalName);
                }

                if (string.IsNullOrWhiteSpace(page.OdataNextLink)) break;
                if (!Uri.TryCreate(page.OdataNextLink, UriKind.Absolute, out var next) || next.Scheme != "https" ||
                    next.IdnHost != MicrosoftGraphTools.Target || !next.IsDefaultPort || next.UserInfo.Length > 0 ||
                    next.Fragment.Length > 0 || next.AbsolutePath != "/beta/users" || !seen.Add(next.AbsoluteUri))
                    throw new GraphToolException("Microsoft Graph returned an invalid users continuation link.");
                page = await client.Users.WithUrl(next.AbsoluteUri).GetAsync(cancellationToken: cancellationToken);
            }

            return new UsersByDepartmentResult
            {
                Departments = departments.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => new DepartmentUsers
                {
                    Department = pair.Key,
                    Users = pair.Value.Order(StringComparer.OrdinalIgnoreCase).ToList(),
                }).ToList(),
            };
        }));

    public sealed class UsersByDepartmentResult
    {
        public required List<DepartmentUsers> Departments { get; init; }
    }

    public sealed class DepartmentUsers
    {
        public required string Department { get; init; }
        public required List<string> Users { get; init; }
    }
}

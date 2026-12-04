using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Streaik.Mcp.Custom;

internal sealed record MicrosoftResourceTarget(Uri Uri, string? Scope, bool GraphDownload = false, SharePointNews? News = null)
{
    internal const string GraphHost = "graph.microsoft.com";
    internal const string Graph = "https://" + GraphHost;

    internal static MicrosoftResourceTarget Resolve(Uri uri, string? sharePointTenant)
    {
        var host = uri.IdnHost;
        var path = uri.AbsolutePath;
        if (host == GraphHost) return GraphTarget(uri);
        if (host.EndsWith(".sharepoint.com", StringComparison.Ordinal))
        {
            if (!IsTenantSharePoint(host, sharePointTenant)) throw CustomWebResources.Failure("This SharePoint tenant is not configured for delegated MCP reads.");
            if (path.Contains("/_api/", StringComparison.OrdinalIgnoreCase))
                return new(uri, $"https://{sharePointTenant}.sharepoint.com/.default");
            if (SharePointNews.TryResolve(uri) is { } news)
                return new(news.SiteUri, Graph + "/Sites.Read.All", News: news);
            return SharedFile(uri);
        }
        if (host is "1drv.ms" or "onedrive.live.com") return SharedFile(uri);
        if (host.EndsWith(".dynamics.com", StringComparison.Ordinal))
            return new(uri, $"https://{host}/.default");
        if (host is "api.applicationinsights.io" or "api.applicationinsights.azure.com")
            return new(uri, "https://api.applicationinsights.io/.default");
        if (host == "planner.cloud.microsoft")
        {
            var match = Regex.Match(path, @"\A/webui/plan/([^/]+)(?:/view/[^/]+(?:/task/([^/]+))?)?/?\z", RegexOptions.IgnoreCase);
            if (match.Success) return AtGraph(match.Groups[2].Success ? $"planner/tasks/{Segment(match.Groups[2].Value)}" :
                $"planner/plans/{Segment(match.Groups[1].Value)}/tasks", "Tasks.Read");
            throw Unsupported();
        }
        if (host is "teams.microsoft.com" or "teams.cloud.microsoft")
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["l", "message", var thread, var message])
            {
                if (QueryHelpers.ParseQuery(uri.Query).TryGetValue("groupId", out var group) && Guid.TryParse(group.ToString(), out var groupId))
                    return AtGraph($"teams/{groupId:D}/channels/{Segment(thread)}/messages/{Segment(message)}", "ChannelMessage.Read.All");
                return AtGraph($"chats/{Segment(thread)}/messages/{Segment(message)}", "Chat.Read");
            }
            throw Unsupported();
        }
        if (host is "outlook.office.com" or "outlook.office365.com" or "outlook.cloud.microsoft")
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var key = QueryHelpers.ParseQuery(uri.Query).FirstOrDefault(pair => pair.Key.Equals("ItemID", StringComparison.OrdinalIgnoreCase));
            var id = key.Value.Count == 1 ? key.Value[0] : parts.TakeLast(2).ToArray() is ["id" or "deeplink", var final] ? final : null;
            if (id is null) throw Unsupported();
            var mailbox = parts is ["mail", var name, ..] && Uri.UnescapeDataString(name).Contains('@') ? Segment(name) : null;
            return AtGraph($"{(mailbox is null ? "me" : "users/" + mailbox)}/messages/{Segment(id)}?$expand=attachments", mailbox is null ? "Mail.Read" : "Mail.Read.Shared");
        }
        return new(uri, null);
    }

    internal static bool CanDownload(Uri uri, string? tenant) => IsTenantSharePoint(uri.IdnHost, tenant) || uri.IdnHost == "reports.office.com";

    // Sharing links are resolved at Graph; never send a Graph bearer to the original URL.
    private static MicrosoftResourceTarget SharedFile(Uri uri)
    {
        var share = "u!" + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(uri.AbsoluteUri));
        return new(new Uri($"{Graph}/v1.0/shares/{share}/driveItem/content"), Graph + "/Files.ReadWrite", true);
    }

    private static bool IsTenantSharePoint(string host, string? tenant) => !string.IsNullOrWhiteSpace(tenant) &&
        (host == $"{tenant}.sharepoint.com" || host == $"{tenant}-my.sharepoint.com");

    private static string Segment(string value)
    {
        var decoded = Uri.UnescapeDataString(value);
        return decoded is "." or ".." ? throw Unsupported() : Uri.EscapeDataString(decoded);
    }

    private static MicrosoftResourceTarget AtGraph(string path, string scope) => new(new Uri($"{Graph}/v1.0/{path}"), $"{Graph}/{scope}");

    private static MicrosoftResourceTarget GraphTarget(Uri uri)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] is not ("v1.0" or "beta") ||
            parts.Any(part => part.Contains('%') && Uri.UnescapeDataString(part).ContainsAny('/', '\\'))) throw Unsupported();
        var p = parts.Select(part => part.ToLowerInvariant()).ToArray();
        bool Has(string name) => p.Contains(name);
        string? scope = p[1] switch
        {
            "me" or "users" when Has("messages") || Has("mailfolders") => p[1] == "me" ? "Mail.Read" : "Mail.Read.Shared",
            "me" or "users" when Has("mailboxsettings") => "MailboxSettings.Read",
            "me" or "users" when Has("contacts") || Has("contactfolders") => "Contacts.Read",
            "me" or "users" when Has("calendars") || Has("calendar") || Has("events") || Has("calendarview") => "Calendars.Read",
            "me" or "users" when Has("onlinemeetings") => Has("transcripts") ? "OnlineMeetingTranscript.Read.All" : "OnlineMeetings.Read",
            "me" or "users" when Has("onenote") => "Notes.Read",
            "me" or "users" when Has("todo") || Has("planner") => "Tasks.Read",
            "me" or "users" when Has("chats") => "Chat.Read",
            "me" or "users" when Has("drive") || Has("drives") => "Files.Read",
            "me" or "users" when Has("authentication") => p[1] == "me" ? "UserAuthenticationMethod.Read" : "UserAuthenticationMethod.Read.All",
            "me" or "users" when Has("memberof") || Has("transitivememberof") => p[1] == "me" ? "User.Read" : "User.Read.All",
            "me" => "User.Read",
            "users" => "User.Read.All",
            "groups" when Has("members") || Has("transitivemembers") => "GroupMember.Read.All",
            "groups" when Has("planner") => "Tasks.Read",
            "groups" when Has("drive") || Has("drives") => "Files.Read.All",
            "groups" => "Group.Read.All",
            "teams" when Has("messages") => "ChannelMessage.Read.All",
            "teams" when Has("channels") => "Channel.ReadBasic.All",
            "teams" => "Team.ReadBasic.All",
            "chats" => "Chat.Read",
            "sites" => "Sites.Read.All",
            "drives" => "Files.Read.All",
            "shares" => "Files.ReadWrite",
            "planner" => "Tasks.Read",
            "places" => "Place.Read.All",
            "reports" when Has("authenticationmethods") => "AuditLog.Read.All",
            "reports" => "Reports.Read.All",
            "auditlogs" => "AuditLog.Read.All",
            "devices" => "Device.Read.All",
            "devicemanagement" when Has("manageddevices") => "DeviceManagementManagedDevices.Read.All",
            "identityprotection" when Has("riskyusers") => "IdentityRiskyUser.Read.All",
            "identityprotection" when Has("riskdetections") => "IdentityRiskEvent.Read.All",
            "rolemanagement" when Has("roleassignmentscheduleinstances") || Has("roleassignmentschedules") => "RoleAssignmentSchedule.Read.Directory",
            "rolemanagement" when Has("roleeligibilityscheduleinstances") || Has("roleeligibilityschedules") => "RoleEligibilitySchedule.Read.Directory",
            "rolemanagement" => "RoleManagement.Read.Directory",
            "identitygovernance" when Has("accessreviews") => "AccessReview.Read.All",
            "identitygovernance" when Has("entitlementmanagement") => "EntitlementManagement.Read.All",
            "search" when Has("bookmarks") => "Bookmark.Read.All",
            "external" when Has("connections") => "ExternalItem.Read.All",
            "storage" when Has("filestoragecontainers") => "FileStorageContainer.Selected",
            "solutions" when Has("bookingbusinesses") => "Bookings.Read.All",
            "subscribedskus" => "LicenseAssignment.Read.All",
            "organization" => "Organization.Read.All",
            _ => null,
        };
        if (scope is null) throw Unsupported();
        return new(uri, $"{Graph}/{scope}", p[^1] == "content" && (Has("drive") || Has("drives") || Has("shares")) || p[1] == "reports");
    }

    private static Exception Unsupported() => CustomWebResources.Failure("No delegated permission mapping is available for this resource URL.");
}

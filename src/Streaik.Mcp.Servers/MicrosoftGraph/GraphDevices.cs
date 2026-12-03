using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class GraphDevices
{
    [Description("Retire (remove company data from) an Intune managed device by ID.")]
    [McpServerTool(Title = "Retire Intune device", OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> GraphDevices_Retire(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("The device id to retire.")] string deviceId,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(async client =>
        await requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(new GraphRetireDevice { DeviceId = deviceId }, cancellationToken);
            var id = GraphToolSupport.ValidateId(input.DeviceId);
            await client.DeviceManagement.ManagedDevices[id].Retire.PostAsync(cancellationToken: cancellationToken);
            return new
            {
                deviceId = id,
                action = "retire",
                status = "submitted",
                submittedAtUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                graphPath = $"/deviceManagement/managedDevices/{id}/retire",
            };
        }));

    [Description("Delete an Intune managed device (removes it from Intune).")]
    [McpServerTool(Title = "Delete Intune device", OpenWorld = false, Destructive = true)]
    public static Task<CallToolResult> GraphDevices_DeleteIntune(
        [Description("The Intune managedDevice ID to delete.")] string deviceId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(async client =>
        {
            var target = client.DeviceManagement.ManagedDevices[GraphToolSupport.ValidateId(deviceId)];
            var device = await target.GetAsync(static rq => rq.QueryParameters.Select = ["id", "deviceName", "userPrincipalName"], cancellationToken)
                ?? throw new GraphToolException("Microsoft Graph could not find the Intune device.");
            var id = device.Id ?? deviceId;
            var display = string.IsNullOrWhiteSpace(device.DeviceName) ? id : device.DeviceName;

            return await requestContext.ConfirmAndDeleteAsync<GraphDeleteDevice>(display,
                ct => target.DeleteAsync(cancellationToken: ct),
                $"Device '{display}' ({id}) has been deleted from Intune.", cancellationToken, targetId: id, exactMatch: true);
        });

    [Description("Delete an Entra ID device object. Accepts either the Entra deviceId (GUID) or an Intune managedDeviceId (will resolve to azureADDeviceId).")]
    [McpServerTool(Title = "Delete Entra device", OpenWorld = false, Destructive = true, ReadOnly = false)]
    public static Task<CallToolResult> GraphDevices_DeleteEntra(
        [Description("Entra device object ID (GUID). Optional if managedDeviceId is provided.")]
        string? entraDeviceId,
        [Description("Intune managedDeviceId (will be resolved to the Entra device’s azureADDeviceId). Optional if entraDeviceId is provided.")]
        string? managedDeviceId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(async client =>
        {
            string[] projection = ["id", "displayName", "deviceId", "deviceOwnership", "operatingSystem"];
            Device? device;
            if (!string.IsNullOrWhiteSpace(entraDeviceId))
            {
                device = await client.Devices[GraphToolSupport.ValidateId(entraDeviceId)]
                    .GetAsync(rq => rq.QueryParameters.Select = projection, cancellationToken);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(managedDeviceId))
                    throw new ArgumentException("Provide either entraDeviceId or managedDeviceId.");
                var managed = await client.DeviceManagement.ManagedDevices[GraphToolSupport.ValidateId(managedDeviceId)]
                    .GetAsync(static rq => rq.QueryParameters.Select = ["id", "azureADDeviceId", "deviceName", "userPrincipalName"], cancellationToken);
                // Intune returns the device registration GUID, not the Entra directory object ID used by DELETE.
                if (!Guid.TryParse(managed?.AzureADDeviceId, out var registrationId) || registrationId == Guid.Empty)
                    throw new GraphToolException("The Intune device has no Entra device registration ID.");
                var matches = await client.Devices.GetAsync(rq =>
                {
                    rq.QueryParameters.Filter = $"deviceId eq '{registrationId:D}'";
                    rq.QueryParameters.Select = projection;
                    rq.QueryParameters.Top = 2;
                }, cancellationToken);
                device = matches?.Value is { Count: 1 } devices ? devices[0] : null;
            }

            if (device?.Id is not { Length: > 0 } id)
                throw new GraphToolException("Microsoft Graph could not identify a single Entra device.");
            if (string.IsNullOrWhiteSpace(device.OperatingSystem))
                throw new GraphToolException("Refusing to delete: object does not look like a device (no operatingSystem).");
            var display = string.IsNullOrWhiteSpace(device.DisplayName) ? id : device.DisplayName;
            var target = client.Devices[GraphToolSupport.ValidateId(id)];
            return await requestContext.ConfirmAndDeleteAsync<GraphDeleteDevice>(display,
                ct => target.DeleteAsync(cancellationToken: ct),
                $"Entra device '{display}' ({id}) deleted.", cancellationToken, targetId: id, exactMatch: true);
        });

    [Description("Review the Intune managed device ID to retire.")]
    public sealed class GraphRetireDevice
    {
        [Required, JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = default!;
    }

    [Description("Please confirm the device name or ID to delete: {0}")]
    public sealed class GraphDeleteDevice : IHasName
    {
        [Required, JsonPropertyName("name")]
        public string Name { get; set; } = default!;
    }
}

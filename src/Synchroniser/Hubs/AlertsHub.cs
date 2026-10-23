using Microsoft.AspNetCore.SignalR;

namespace Synchroniser.Hubs;

/// <summary>
/// SignalR hub for broadcasting real-time alert events to connected UI clients.
/// Clients join tenant-specific groups to receive relevant updates. Feed-scoped events
/// (AnalysisResult, AppraisalResult, NewsResult) reuse the same flat group namespace with
/// the feedId (correlationId) as the key.
/// </summary>
public class AlertsHub(ILogger<AlertsHub> logger) : Hub
{
    public override async Task OnConnectedAsync()
    {
        logger.LogInformation("AlertsHub connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        logger.LogInformation("AlertsHub disconnected: {ConnectionId}{Reason}", Context.ConnectionId,
            exception is null ? "" : $" ({exception.Message})");
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Allows clients to join a tenant-specific (or feed-specific) group to receive its updates.
    /// </summary>
    public async Task JoinTenantGroup(string tenantId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, tenantId);
        logger.LogInformation("AlertsHub join: {ConnectionId} → {Group}", Context.ConnectionId, tenantId);
    }

    /// <summary>
    /// Allows clients to leave a tenant-specific (or feed-specific) group.
    /// </summary>
    public async Task LeaveTenantGroup(string tenantId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, tenantId);
        logger.LogInformation("AlertsHub leave: {ConnectionId} ← {Group}", Context.ConnectionId, tenantId);
    }
}

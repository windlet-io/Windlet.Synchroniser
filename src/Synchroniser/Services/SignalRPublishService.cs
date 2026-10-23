using Microsoft.AspNetCore.SignalR;
using Synchroniser.Hubs;

namespace Synchroniser.Services;

/// <summary>Pushes a projection's message to the tenant's SignalR group; the method name is the message type. Nothing is pushed while catching up.</summary>
public class SignalRPublishService(IHubContext<SynionHub> hubContext, HubConnections connections, PresenceLeases presence, IChangeStream changes, ILogger<SignalRPublishService> logger) : Core.IPublishService
{
    public bool IsConnected => true;
    public event Action<bool>? ConnectionStatusChanged;

    public void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted)
    {
        if (!liveProcessingStarted || string.IsNullOrWhiteSpace(tenantId)) return;
        try
        {
            hubContext.Clients.Group(tenantId.Trim().ToLowerInvariant()).SendAsync(msg.GetType().Name, msg).ConfigureAwait(false);
            // The same change for agents, on the stream (Synion.Docs#100).
            changes.Append(tenantId, msg.GetType().Name, msg);
            logger.LogInformation("Pushed {MessageType} to a tenant group", msg.GetType().Name);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to push {MessageType}", msg.GetType().Name);
        }
    }

    public void RemoveFromGroup(string personId, string group, bool liveProcessingStarted, bool tellPresence = true)
    {
        if (!liveProcessingStarted || string.IsNullOrWhiteSpace(personId) || string.IsNullOrWhiteSpace(group)) return;
        var name = group.Trim().ToLowerInvariant();
        foreach (var connection in connections.Of(personId))
        {
            try { hubContext.Groups.RemoveFromGroupAsync(connection, name).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogError(ex, "Failed to take a connection out of a group"); }
        }
        // Out of the account, off its views at once: its people stop seeing them there now, not when the lease lapses.
        var gone = presence.HideAll(personId, name);
        if (tellPresence) Tell(gone);
    }

    public void EndAgentConnections(string accountId, bool liveProcessingStarted)
    {
        if (!liveProcessingStarted || string.IsNullOrWhiteSpace(accountId)) return;
        var ended = connections.EndAgents(accountId);
        if (ended > 0) logger.LogInformation("Ended {Count} agent connection(s): their key no longer opens the account", ended);
        // The places its calls held, on every account the key opened, end with it.
        Tell(presence.HideAgents(accountId));
    }

    private void Tell(IReadOnlyList<PresenceLease> gone)
    {
        foreach (var lease in PresenceLeases.Views(gone))
        {
            try { PresenceLeases.TellAsync(hubContext.Clients, lease, changes).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogError(ex, "Failed to tell an account that someone left its view"); }
        }
    }

    public void PublishToAll(object msg, bool liveProcessingStarted)
    {
        if (!liveProcessingStarted) return;
        try { hubContext.Clients.All.SendAsync(msg.GetType().Name, msg).ConfigureAwait(false); }
        catch (Exception ex) { logger.LogError(ex, "Failed to push {MessageType} to all", msg.GetType().Name); }
    }
}

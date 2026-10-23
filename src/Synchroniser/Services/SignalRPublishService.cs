using Microsoft.AspNetCore.SignalR;
using Windlet.Synchroniser.Hubs;

namespace Windlet.Synchroniser.Services;

/// <summary>Pushes a projection's message to the account's SignalR group; the method name is the message type. Nothing is pushed while catching up.</summary>
public class SignalRPublishService(IHubContext<WindletHub> hubContext, ILogger<SignalRPublishService> logger) : Core.IPublishService
{
    public void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted)
    {
        if (!liveProcessingStarted || string.IsNullOrWhiteSpace(tenantId)) return;
        try
        {
            hubContext.Clients.Group(tenantId.Trim().ToLowerInvariant()).SendAsync(msg.GetType().Name, msg).ConfigureAwait(false);
            logger.LogInformation("Pushed {MessageType} to an account's group", msg.GetType().Name);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to push {MessageType}", msg.GetType().Name);
        }
    }
}

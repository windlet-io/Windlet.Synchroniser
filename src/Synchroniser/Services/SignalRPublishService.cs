using Microsoft.AspNetCore.SignalR;
using Windlet.Synchroniser.Hubs;

namespace Windlet.Synchroniser.Services;

/// <summary>Pushes a projection's message to the account's SignalR group; the method name is the message type. Nothing is pushed while catching up.</summary>
public class SignalRPublishService(IHubContext<WindletHub> hubContext, ILogger<SignalRPublishService> logger) : Core.IPublishService
{
    public void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted)
    {
        if (!liveProcessingStarted || string.IsNullOrWhiteSpace(tenantId)) return;
        // Not awaited: a fold never waits on a page. A send that fails later is logged when it does, never reported as pushed.
        Task sending;
        try
        {
            sending = hubContext.Clients.Group(tenantId.Trim().ToLowerInvariant()).SendAsync(msg.GetType().Name, msg);
        }
        catch (Exception ex)
        {
            sending = Task.FromException(ex);
        }
        _ = sending.ContinueWith(sent =>
        {
            if (sent.IsFaulted) logger.LogError(sent.Exception!.GetBaseException(), "Failed to push {MessageType}", msg.GetType().Name);
            else logger.LogInformation("Pushed {MessageType} to an account's group", msg.GetType().Name);
        }, TaskScheduler.Default);
    }
}

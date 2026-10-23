using Windlet.Synchroniser.Contracts;

namespace Windlet.Synchroniser;

/// <summary>Starts the platform projection (one service, one index every account shares, every entity by DocType) when its position stream is configured.</summary>
public abstract class WorkerBase : BackgroundService
{
    protected Settings Settings { get; }
    protected ILogger Logger { get; }

    protected WorkerBase(Settings settings, ILogger logger)
    {
        Settings = settings;
        Logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so the host finishes starting (Kestrel binding) before the subscription opens.
        await Task.Yield();

        if (string.IsNullOrWhiteSpace(Settings.PlatformPositionStreamName))
        {
            Logger.LogError("PlatformPositionStreamName is not set: no projection runs");
            return;
        }
        try
        {
            Logger.LogInformation(await BuildPlatformSyncService(Settings).StartAsync());
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to start the Platform projection: {Error}", ex.GetBaseException().Message);
        }
    }

    protected abstract ISyncService BuildPlatformSyncService(Settings settings);
}

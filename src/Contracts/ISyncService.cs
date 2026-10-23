namespace Windlet.Synchroniser.Contracts;

public interface ISyncService
{
    Task<string> StartAsync();
}
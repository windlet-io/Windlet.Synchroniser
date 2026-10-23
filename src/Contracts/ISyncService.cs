namespace Contracts;

public interface ISyncService
{
    Task<string> StartAsync();
}
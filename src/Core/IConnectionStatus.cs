namespace Core;

public interface IConnectionStatus
{
    bool IsConnected { get; }
    event Action<bool> ConnectionStatusChanged;
}
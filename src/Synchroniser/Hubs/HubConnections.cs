using System.Collections.Concurrent;

namespace Windlet.Synchroniser.Hubs;

/// <summary>
/// Who holds which live connection: a group is joined once, at the join, so what ends a right to listen has to reach the
/// connections already open (a member removed leaves the workspace's group at once). Kept in this process: the hub runs one replica.
/// </summary>
public sealed class HubConnections
{
    private readonly ConcurrentDictionary<string, string> _open = new(StringComparer.Ordinal);

    public void Opened(string connectionId, string? person)
    {
        if (!string.IsNullOrWhiteSpace(person)) _open[connectionId] = person.Trim().ToLowerInvariant();
    }

    public void Closed(string connectionId) => _open.TryRemove(connectionId, out _);

    /// <summary>The connections a person holds now.</summary>
    public IReadOnlyList<string> Of(string person)
    {
        var who = person.Trim().ToLowerInvariant();
        return _open.Where(c => c.Value == who).Select(c => c.Key).ToList();
    }
}

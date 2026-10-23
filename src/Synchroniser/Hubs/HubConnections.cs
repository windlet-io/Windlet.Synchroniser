using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace Synchroniser.Hubs;

/// <summary>
/// Who holds which live connection (2026-10-14, Synion.Docs#94): a group is joined once, at the join, so what ends a right to
/// listen has to reach the connections already open — a member removed leaves the workspace's group at once, and a key revoked,
/// replaced or closed with its account ends the connections it opened. Kept in this process: the hub runs one replica.
/// </summary>
public sealed class HubConnections
{
    private readonly ConcurrentDictionary<string, (string Person, bool Agent, HubCallerContext Context)> _open = new(StringComparer.Ordinal);

    public void Opened(HubCallerContext context, string? person, bool agent)
    {
        if (!string.IsNullOrWhiteSpace(person)) _open[context.ConnectionId] = (person.Trim().ToLowerInvariant(), agent, context);
    }

    public void Closed(string connectionId) => _open.TryRemove(connectionId, out _);

    /// <summary>The connections a person holds now (their sessions and their agents').</summary>
    public IReadOnlyList<string> Of(string person) =>
        _open.Where(c => c.Value.Person == person.Trim().ToLowerInvariant()).Select(c => c.Key).ToList();

    /// <summary>Ends the connections an agent's key opened for this account; returns how many.</summary>
    public int EndAgents(string account)
    {
        var who = account.Trim().ToLowerInvariant();
        var ended = 0;
        foreach (var (id, c) in _open.Where(c => c.Value.Agent && c.Value.Person == who).ToList())
        {
            c.Context.Abort();
            _open.TryRemove(id, out _);
            ended++;
        }
        return ended;
    }
}

using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace Synchroniser.Hubs;

/// <summary>One person on one view of an account (Synion.Docs#99): a page's connection, or a person's agent through its calls.</summary>
/// <param name="Key">The page's connection id, or agent:{person}:{account} for an agent.</param>
/// <param name="Kind">page | agent.</param>
public sealed record PresenceLease(string Key, string Person, string Kind, string TenantId, string? ProjectId, string? ProductionId, string? Tab, DateTime Since, DateTime LastSeen);

/// <summary>
/// Who is on which view of which account, now (Synion.Docs#99). Leases, never events: held here in memory (the Synchroniser runs as
/// ONE replica; a second one would need a backplane), each renewed by its holder — a page's heartbeat, an agent's next call — and
/// gone a while after the last renewal or when the page's connection closes. Ids only: who a person is, is read by the Api.
/// </summary>
public sealed class PresenceLeases(Func<DateTime>? clock = null)
{
    public const string Page = "page", Agent = "agent";
    /// <summary>Three minutes: a hidden browser tab's timers slow to once a minute, so its 20-second beat can come a minute apart.
    /// A page that closes, or whose connection drops, leaves at once (OnDisconnectedAsync); the lease only ends a page that stays
    /// connected and stops beating.</summary>
    public static readonly TimeSpan PageLease = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan AgentLease = TimeSpan.FromMinutes(2);

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly ConcurrentDictionary<string, PresenceLease> _leases = new(StringComparer.Ordinal);

    /// <summary>
    /// Someone is on a view. Changed = what others see moved (they arrived, moved, or came back after their lease ended); a
    /// heartbeat on the same view only renews. Before = where they were, when it was elsewhere (that view's people re-read too).
    /// </summary>
    public (bool Changed, PresenceLease? Before) Show(string key, string person, string kind, string tenant, string? project, string? production, string? tab)
    {
        var now = _now();
        PresenceLease? before = null;
        var same = false;
        // Either factory may run more than once before one wins (a concurrent Hide or Expire between them): each sets both, so
        // what is returned is what the winning one saw.
        _leases.AddOrUpdate(key,
            _ =>
            {
                before = null;
                same = false;
                return new PresenceLease(key, person, kind, tenant, project, production, tab, now, now);
            },
            (_, old) =>
            {
                before = old;
                same = old.Person == person && old.TenantId == tenant && old.ProjectId == project && old.ProductionId == production && old.Tab == tab
                       && now - old.LastSeen <= LeaseOf(old.Kind);
                return new PresenceLease(key, person, kind, tenant, project, production, tab, same ? old.Since : now, now);
            });
        return (!same, same ? null : before);
    }

    /// <summary>
    /// A call that names no part of the account (an agent listing its projects): its holder is still here and still where it was;
    /// only a first call, or one after its lease ended, puts it on the account itself.
    /// </summary>
    public (bool Changed, PresenceLease? Before) Renew(string key, string person, string kind, string tenant)
    {
        var now = _now();
        // A call that moved the holder meanwhile changed the lease under us: renew THAT one, never put it back on the account.
        while (_leases.TryGetValue(key, out var old) && old.Person == person && old.TenantId == tenant && now - old.LastSeen <= LeaseOf(old.Kind))
            if (_leases.TryUpdate(key, old with { LastSeen = now }, old)) return (false, null);
        return Show(key, person, kind, tenant, null, null, null);
    }

    /// <summary>The holder left (the page closed, moved off the account, its connection ended): the lease it held, if any.</summary>
    public PresenceLease? Hide(string key) => _leases.TryRemove(key, out var lease) ? lease : null;

    /// <summary>A person's leases on an account, taken out (they were removed from it, left it, or it closed): its people re-read.</summary>
    public IReadOnlyList<PresenceLease> HideAll(string person, string tenant)
    {
        var who = person.Trim().ToLowerInvariant();
        var where = tenant.Trim().ToLowerInvariant();
        var gone = new List<PresenceLease>();
        foreach (var lease in _leases.Values)
            if (lease.Person == who && lease.TenantId == where && _leases.TryRemove(new KeyValuePair<string, PresenceLease>(lease.Key, lease))) gone.Add(lease);
        return gone;
    }

    /// <summary>The leases a person's agent holds through its calls, on every account: its key ended.</summary>
    public IReadOnlyList<PresenceLease> HideAgents(string person)
    {
        var who = person.Trim().ToLowerInvariant();
        var gone = new List<PresenceLease>();
        foreach (var lease in _leases.Values)
            if (lease.Kind == Agent && lease.Person == who && _leases.TryRemove(new KeyValuePair<string, PresenceLease>(lease.Key, lease))) gone.Add(lease);
        return gone;
    }

    /// <summary>The leases nobody renewed in time, taken out: their views' people re-read.</summary>
    public IReadOnlyList<PresenceLease> Expire()
    {
        var now = _now();
        var gone = new List<PresenceLease>();
        // Only the lease as it was read: one renewed meanwhile is a new value, and stays.
        foreach (var (key, lease) in _leases)
            if (now - lease.LastSeen > LeaseOf(lease.Kind) && _leases.TryRemove(new KeyValuePair<string, PresenceLease>(key, lease))) gone.Add(lease);
        return gone;
    }

    /// <summary>Whether a lease's view differs from another's: the people of the view it left re-read too (a tab alone is the same view).</summary>
    public static bool Elsewhere(PresenceLease before, string tenant, string? project, string? production) =>
        before.TenantId != tenant || before.ProjectId != project || before.ProductionId != production;

    /// <summary>Who is on the account now, oldest arrival first.</summary>
    public IReadOnlyList<PresenceLease> Of(string tenant)
    {
        var now = _now();
        return _leases.Values.Where(l => l.TenantId == tenant && now - l.LastSeen <= LeaseOf(l.Kind)).OrderBy(l => l.Since).ToList();
    }

    private static TimeSpan LeaseOf(string kind) => kind == Agent ? AgentLease : PageLease;

    /// <summary>An id as the read models key it, or null for anything that is not one (the hub takes what a client sends).</summary>
    public static string? Id(string? raw)
    {
        var id = raw?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? null : id;
    }

    /// <summary>What a field takes, said with its refusal.</summary>
    public static string Accepts(string field) => field == "tab"
        ? "a tab is lowercase letters and '-', at most 32 characters (renders, storyboard…)"
        : $"{field} is an id as the studio mints it: letters, digits and '-', at most 64 characters";

    /// <summary>The views these leases were on, each once: one tell per view, however many people or tabs left it.</summary>
    public static IEnumerable<PresenceLease> Views(IEnumerable<PresenceLease> leases) =>
        leases.DistinctBy(l => (l.TenantId, l.ProjectId, l.ProductionId));

    /// <summary>A page's tab ("renders", "history"…), or null.</summary>
    public static string? Tab(string? raw)
    {
        var tab = raw?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(tab) || tab.Length > 32 || !tab.All(c => char.IsAsciiLetterLower(c) || c == '-') ? null : tab;
    }

    /// <summary>
    /// What a caller sent as the view, taken or refused: nothing sent is no part (the account's own pages); something sent that is
    /// not an id or a tab is the field it names, never quietly the whole account.
    /// </summary>
    public static (string? Project, string? Production, string? Tab, string? Wrong) View(string? project, string? production, string? tab)
    {
        if (!string.IsNullOrWhiteSpace(project) && Id(project) is null) return (null, null, null, "projectId");
        if (!string.IsNullOrWhiteSpace(production) && Id(production) is null) return (null, null, null, "productionId");
        if (!string.IsNullOrWhiteSpace(tab) && Tab(tab) is null) return (null, null, null, "tab");
        return (Id(project), Id(production), Tab(tab), null);
    }

    /// <summary>The account's people re-read who is where: ids only, never who they are. Its agents read it from the change stream.</summary>
    public static Task TellAsync(IHubClients<IClientProxy> clients, PresenceLease lease, Services.IChangeStream? changes = null)
    {
        var told = new { tenantId = lease.TenantId, projectId = lease.ProjectId, productionId = lease.ProductionId };
        changes?.Append(lease.TenantId, "PresenceChanged", told);
        return clients.Group(lease.TenantId).SendAsync("PresenceChanged", told);
    }
}

/// <summary>Takes out the leases nobody renewed, every 15 seconds, and tells their accounts.</summary>
public sealed class PresenceSweeper(PresenceLeases presence, IHubContext<SynionHub> hub, Services.IChangeStream changes, ILogger<PresenceSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var lease in PresenceLeases.Views(presence.Expire()))
                {
                    try { await PresenceLeases.TellAsync(hub.Clients, lease, changes); }
                    catch (Exception e) { logger.LogWarning("Presence: a lapsed lease could not be told: {Reason}", e.GetBaseException().Message); }
                }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}

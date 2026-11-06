using System.Diagnostics.CodeAnalysis;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Tests.Fakes;

/// <summary>An in-memory index + reader keyed by (tenant, id): what the projection writes is what the next event reads.</summary>
public class InMemoryStore<T> : IMultiTenantIndexer<T>, IMultiTenantDataReader<T> where T : class, IDocument
{
    public Dictionary<string, T> Docs { get; } = new(StringComparer.Ordinal);
    public List<string> Writes { get; } = [];
    public string IndexName => "test";
    private static string Key(string? tenantId, string id) => $"{(string.IsNullOrWhiteSpace(tenantId) ? "-" : tenantId.ToLowerInvariant())}|{id}";

    public T this[string id, string? tenantId = null] => Docs[Key(tenantId, id)];
    public IEnumerable<T> All => Docs.Values;

    public void Index(T doc) => Index(doc, null);
    public void Index(T doc, string? tenantId) { Docs[Key(tenantId, doc.Id)] = doc; Writes.Add(doc.Id); }
    public void IndexMany(IEnumerable<T> docs, string? tenantId) { foreach (var d in docs) Index(d, tenantId); }
    public void Remove(string id) => Remove(id, null);
    /// <summary>Runs before each removal: a test throws there to fail one write as Elasticsearch would.</summary>
    public Action<string, string?>? OnRemove { get; set; }
    public void Remove(string id, string? tenantId) { OnRemove?.Invoke(id, tenantId); Docs.Remove(Key(tenantId, id)); }
    public void RemoveMany(IEnumerable<string> ids, string tenantId) { foreach (var id in ids) Remove(id, tenantId); }
    public void DeleteIndex(string tenantId) { foreach (var k in Docs.Keys.Where(k => k.StartsWith(tenantId.ToLowerInvariant() + "|")).ToList()) Docs.Remove(k); }
    public void WithNoDelay() { }
    public List<string> MadeSearchable { get; } = [];
    public void WaitForIndex(string? tenantId) => MadeSearchable.Add(tenantId ?? "-");
    public List<string> Flushed { get; } = [];
    public void FlushPartition(string? tenantId) => Flushed.Add(tenantId ?? "-");

    public bool TryGet(string id, [NotNullWhen(true)] out T? doc) => TryGet(id, null, out doc);
    public bool TryGet(string id, string? tenantId, [NotNullWhen(true)] out T? doc) => Docs.TryGetValue(Key(tenantId, id), out doc);
    public bool TryGetMany(IEnumerable<string> ids, out IEnumerable<T> docs) => TryGetMany(ids, null, out docs);
    public bool TryGetMany(IEnumerable<string> ids, string tenantId, out IEnumerable<T> docs) => TryGetMany(ids, tenantId, out docs, true);
    public bool TryGetMany(IEnumerable<string> ids, string? tenantId, out IEnumerable<T> docs, bool refreshIndex = true)
    {
        docs = ids.Select(id => Docs.GetValueOrDefault(Key(tenantId, id))).Where(d => d is not null)!.ToList()!;
        return docs.Any();
    }
}

/// <summary>The platform index in memory: one store, every DocType, keyed by partition and id — exactly what the projection sees.</summary>
public class FakePlatformStore : InMemoryStore<PlatformDoc>, IPlatformDataReader
{
    public IEnumerable<PlatformDoc> OfType(string docType) => Docs.Values.Where(d => d.DocType == docType);
    public int EmailSearches { get; private set; }
    public IReadOnlyList<PlatformDoc> MembersOf(string workspaceId) =>
        Docs.Where(kv => kv.Key.StartsWith(workspaceId.ToLowerInvariant() + "|") && kv.Value.DocType == DocTypes.Member).Select(kv => kv.Value).ToList();
    public IReadOnlyList<PlatformDoc> PendingRepliesOf(string account) =>
        Docs.Where(kv => kv.Key.StartsWith(account.ToLowerInvariant() + "|") && kv.Value.DocType == DocTypes.SupportReply && kv.Value.SupportEmail == "pending").Select(kv => kv.Value).ToList();

    public IReadOnlyList<PlatformDoc> PendingInvitationsOf(string workspaceId) =>
        OfType(DocTypes.Invitation).Where(d => d.WorkspaceId == workspaceId && d.Status == "pending").ToList();
    /// <summary>How many of the next email searches fail as an Elasticsearch that does not answer.</summary>
    public int EmailSearchesUnanswered { get; set; }
    /// <summary>Whether every email search is refused, as Elasticsearch refuses a request it cannot take (a 400).</summary>
    public bool EmailSearchesRefused { get; set; }
    public IReadOnlyList<string> FindAccountsByEmail(string email)
    {
        if (EmailSearchesRefused) throw new InvalidOperationException("Search refused: 400");
        if (EmailSearchesUnanswered > 0)
        {
            EmailSearchesUnanswered--;
            throw new Windlet.Synchroniser.Core.StoreUnavailableException("Search failed: no answer");
        }
        EmailSearches++;
        return OfType(DocTypes.Account).Where(d => d.ClosedAt is null && string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase) && d.TenantId is not null).Select(d => d.TenantId!).Distinct().ToList();
    }
}

/// <summary>What the projection told which account's group, and whether it was live (the real publisher drops what is not).</summary>
public class FakePublisher : IPublishService
{
    public List<(string TenantId, object Message, bool Live)> Told { get; } = [];
    public void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted) => Told.Add((tenantId, msg, liveProcessingStarted));
    public List<(string Person, string Group)> RemovedFromGroups { get; } = [];
    public void RemoveFromGroup(string personId, string group, bool liveProcessingStarted) => RemovedFromGroups.Add((personId, group));
}

/// <summary>Builds the (data, metadata) pair a projection receives, the way Evento writes them: PascalCase data, `$correlationId` / `$applies` / `tenant-id` metadata.</summary>
public static class Events
{
    public static (System.Text.Json.JsonElement Data, System.Text.Json.JsonElement Metadata) Of(object evt, string correlationId, string? tenantId, DateTime applies, IReadOnlyDictionary<string, string>? more = null)
    {
        var data = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(evt)).RootElement;
        var meta = new Dictionary<string, string> { ["$correlationId"] = correlationId, ["$applies"] = applies.ToString("O"), ["source"] = "test" };
        if (tenantId is not null) meta["tenant-id"] = tenantId;
        foreach (var (k, v) in more ?? new Dictionary<string, string>()) meta[k] = v;
        var metadata = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(meta)).RootElement;
        return (data, metadata);
    }

    public static SyncroniserParams<T> Params<T>(IMultiTenantIndexer<T> indexer, string ns) where T : class => new(new object(), indexer, new object(), new object(), ns, 1);
}

/// <summary>What the projection appended to the account streams, in order: (account, CloudEvent), and the store's position of each event.</summary>
public class FakeChangeStream : IChangeStream
{
    public List<(string TenantId, System.Text.Json.Nodes.JsonObject Envelope)> Appended { get; } = [];
    public List<KurrentDB.Client.Position?> Positions { get; } = [];
    /// <summary>Runs on every append: a test reads there what had happened by then.</summary>
    public Action<string, System.Text.Json.Nodes.JsonObject>? OnAppend { get; set; }
    /// <summary>Whether the projection told the stream it is live; <see cref="OnLive"/> runs then, for a test to read what had happened by then.</summary>
    public bool IsLive { get; private set; }
    public Action? OnLive { get; set; }
    public void Live()
    {
        OnLive?.Invoke();
        IsLive = true;
    }
    /// <summary>What the stream has told up to (null: nothing yet, so every event is told); <see cref="Tells"/> answers by it.</summary>
    public KurrentDB.Client.Position? Checkpoint { get; set; }
    public bool Tells(KurrentDB.Client.Position? at) => at is not { } position || Checkpoint is not { } told || position > told;
    public void Append(KurrentDB.Client.Position? at, IReadOnlyList<AccountEvent> messages)
    {
        Positions.Add(at);
        foreach (var (tenantId, envelope) in messages)
        {
            OnAppend?.Invoke(tenantId, envelope);
            Appended.Add((tenantId, envelope));
        }
    }
}

/// <summary>
/// A position stream in memory, answering as the real repository does: a missing stream is its start (true), a read it could not
/// make is false (it never throws); what was saved last, and every save.
/// </summary>
public class FakePositions : EventStore.PositionRepository.Gprc.IPositionRepository
{
    public KurrentDB.Client.Position? Stored { get; set; }
    public List<KurrentDB.Client.Position> Saves { get; } = [];
    public bool Unreadable { get; set; }
    public string PositionEventType => "PositionSaved";
    public KurrentDB.Client.Position Get() => Stored ?? KurrentDB.Client.Position.Start;
    public bool TryGet(out KurrentDB.Client.Position position)
    {
        position = Stored ?? KurrentDB.Client.Position.Start;
        return !Unreadable;
    }
    public void Set(KurrentDB.Client.Position position)
    {
        Stored = position;
        Saves.Add(position);
    }
}

using System.Diagnostics.CodeAnalysis;
using Contracts;
using Core;
using Synchroniser.Platform;
using Synchroniser.Platform.Model;

namespace Tests.Fakes;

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
    public void Remove(string id, string? tenantId) => Docs.Remove(Key(tenantId, id));
    public void RemoveMany(IEnumerable<string> ids, string tenantId) { foreach (var id in ids) Remove(id, tenantId); }
    public void DeleteIndex(string tenantId) { foreach (var k in Docs.Keys.Where(k => k.StartsWith(tenantId.ToLowerInvariant() + "|")).ToList()) Docs.Remove(k); }
    public void WithNoDelay() { }
    public List<string> MadeSearchable { get; } = [];
    public void WaitForIndex(string? tenantId) => MadeSearchable.Add(tenantId ?? "-");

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

/// <summary>The platform index in memory: one store, every DocType — exactly what the projection sees.</summary>
public class FakePlatformStore : InMemoryStore<PlatformDoc>, IPlatformDataReader
{
    public IReadOnlyList<PlatformDoc> GetAssetsByProject(string projectId, string tenantId) =>
        Docs.Where(kv => kv.Key.StartsWith(tenantId.ToLowerInvariant() + "|") && kv.Value.DocType == DocTypes.Asset && kv.Value.ProjectId == projectId).Select(kv => kv.Value).ToList();
    public IReadOnlyList<PlatformDoc> GetByTenant(string docType, string tenantId, int size = 5000) =>
        Docs.Where(kv => kv.Key.StartsWith(tenantId.ToLowerInvariant() + "|") && kv.Value.DocType == docType).Select(kv => kv.Value).Take(size).ToList();
    public IEnumerable<PlatformDoc> OfType(string docType) => Docs.Values.Where(d => d.DocType == docType);
    public IReadOnlyList<string> FindAccountsByEmail(string email) =>
        Docs.Values.Where(d => d.DocType == DocTypes.UserProfile && d.ClosedAt is null && string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase) && d.TenantId is not null)
            .Select(d => d.TenantId!).Distinct().ToList();
}

public class FakePublisher : IPublishService
{
    public bool IsConnected => true;
    public event Action<bool>? ConnectionStatusChanged;
    public List<(string TenantId, object Message)> TenantMessages { get; } = [];
    public List<object> All { get; } = [];
    public void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted) => TenantMessages.Add((tenantId, msg));
    public void PublishToAll(object msg, bool liveProcessingStarted) => All.Add(msg);
    public List<(string Person, string Group)> RemovedFromGroups { get; } = [];
    public List<string> AgentConnectionsEnded { get; } = [];
    public void RemoveFromGroup(string personId, string group, bool liveProcessingStarted, bool tellPresence = true) => RemovedFromGroups.Add((personId, group));
    public void EndAgentConnections(string accountId, bool liveProcessingStarted) => AgentConnectionsEnded.Add(accountId);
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

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Windlet.Synchroniser.Contracts;
using Microsoft.Extensions.Logging;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// The read model's store: one Elasticsearch index family per projection, written through a per-tenant WRITE BUFFER
/// while the subscription catches up (flushed in bulk on a timer) and straight to Elasticsearch once it is live.
///
/// The contract every projection relies on — catching up must fold exactly as live does:
/// <list type="bullet">
/// <item><b>A read sees the projection's own writes.</b> Every read looks in the write buffer first, then in
///   Elasticsearch. A subclass never asks Elasticsearch for a document directly: a read that goes around the buffer
///   sees the state of the last flush, and a read-modify-write built on it loses what the previous event wrote.
///   Use <see cref="TryGet(string,string?,out T?)"/>, <see cref="TryGetFrom"/> (a document routed to its own index),
///   <see cref="TryGetBuffered"/> and <see cref="Find"/> (a search).</item>
/// <item><b>Nobody shares an instance with the buffer.</b> A read hands out a copy and a write buffers a copy, so
///   what a handler does to a document before or after has no effect on what is flushed — the flush runs on its own
///   thread — and a document changed but never indexed is not written, exactly as when live.</item>
/// <item><b>A flush that fails keeps its documents.</b> What Elasticsearch did not acknowledge stays in the buffer
///   (still read first) and is sent again on the next pass. Only a document Elasticsearch REFUSES (400: it can never
///   be indexed as it is) is dropped, with an error — the live path skips such an event the same way.</item>
/// <item><b>A clean pass is announced</b> (<see cref="FlushSucceeded"/>), which is what lets the checkpoint stay
///   behind the durable writes (<see cref="FlushGatedPositionRepository"/>).</item>
/// <item><b>What a reader must never see half replayed waits for the head.</b> A document <see cref="HeldUntilLive"/>
///   names stays in the buffer through every flush of a catch-up and lands at the hand-over (<see cref="WithNoDelay"/>),
///   so the index keeps how the last start left it until the replay has reached what is true now. A pass that kept one
///   back is not clean: the document is not durable yet.</item>
/// </list>
///
/// Two ways to lay the partitions out (<see cref="Partitioning"/>): an index per tenant (`{tenant}-{index}`, DotQuant's and
/// Sudio's), or ONE index every partition shares (Windlet's: an Elasticsearch shared with the siblings has no shard to spare
/// for an index per account). Shared, every document carries its partition (<see cref="IPartitionedDocument.Partition"/>),
/// is stored under `{partition}:{id}` so two partitions never meet on an id, and every search is held to its partition.
/// The buffer, the reads and the flush keep the same contract either way.
/// </summary>
public abstract class DocumentRepo<T> : IMultiTenantIndexer<T>, IMultiTenantDataReader<T>, IFlushSignalling, IDisposable
 where T : class, IDocument
{
    protected readonly ILogger Logger;
    protected readonly ElasticsearchClient MyElasticClient;
    private readonly bool _multiTenant;
    private readonly ConcurrentDictionary<string, WriteBuffer> _buffers = new();
    private volatile int _interval;
    private readonly bool _enableCacheOnlyCatchup;
    private bool NoDelay => _interval == 0;
    private bool CacheOnlyCatchup => _enableCacheOnlyCatchup && _interval == -1;
    private System.Timers.Timer? _flushTimer;
    private readonly object _timerGate = new();
    // One flush pass at a time: a pass that overlapped the next would announce a clean end for writes the other
    // pass is still sending.
    private readonly object _flushPass = new();
    public string IndexName { get; }
    private const string DefaultIndexPrefix = "windlet";
    private readonly Partitioning _partitioning = Partitioning.IndexPerTenant;
    private bool Shared => _partitioning == Partitioning.SharedIndex;
    /// <summary>The field a shared index holds each document's partition in, as Elasticsearch maps it (camelCase, exact).</summary>
    public const string PartitionField = "partition.keyword";

    // Elasticsearch refuses a bulk body over a size limit and a single huge request spikes memory: a flush goes out
    // in batches, so its peak size does not depend on how much a catch-up buffered.
    private const int BulkBatchSize = 500;
    // The timer a repo gets when it must keep flushing but was built without one (it went live holding documents).
    private const int DrainIntervalMs = 5000;

    // An index is checked (and created) once and then trusted for a while: asking on every live write is a request
    // per document, and an index deleted from under a running synchroniser is still noticed.
    private readonly ConcurrentDictionary<string, long> _knownIndices = new();

    // ── where a catch-up's time goes (kept from Sudio's store): each store call counted and timed until the hand-over to live ──
    // A replay that takes minutes needs a measurement, not a guess: the hand-over logs how many GETs, refreshes, searches,
    // bulk writes and document clones the catch-up made and the milliseconds each kind took, so the lever is known.
    private volatile bool _timing = true;
    private long _gets, _getTicks, _refreshes, _refreshTicks, _searches, _searchTicks, _bulks, _bulkDocs, _bulkTicks, _clones, _cloneTicks;
    private static long Ms(long ticks) => ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;
    private void Timed(ref long count, ref long ticks, long elapsedTicks) { if (!_timing) return; Interlocked.Increment(ref count); Interlocked.Add(ref ticks, elapsedTicks); }
    /// <summary>The catch-up's store calls so far: (count, ms) of GETs, refreshes, searches, bulk writes and clones, for a test or a log.</summary>
    public (long Gets, long GetMs, long Refreshes, long RefreshMs, long Searches, long SearchMs, long Bulks, long BulkDocs, long BulkMs, long Clones, long CloneMs) CatchUpCalls =>
        (_gets, Ms(_getTicks), _refreshes, Ms(_refreshTicks), _searches, Ms(_searchTicks), _bulks, _bulkDocs, Ms(_bulkTicks), _clones, Ms(_cloneTicks));
    private static readonly long RecheckIndexAfterMs = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;

    protected DocumentRepo(ElasticsearchClient elastic, string indexName, int interval, ILogger logger)
    {
        Logger = logger;
        MyElasticClient = elastic;
        _multiTenant = true;
        IndexName = indexName;
        _interval = interval;
#if DEBUG
        _enableCacheOnlyCatchup = true;
#endif
        if (!NoDelay && !CacheOnlyCatchup)
            StartFlushTimer(_interval);
    }

    protected DocumentRepo(ElasticsearchClient elastic, string indexName, bool multiTenant, int interval, ILogger logger) : this(elastic, indexName, interval, logger)
    {
        _multiTenant = multiTenant;
    }

    /// <summary>A multi-tenant repo laid out as <paramref name="partitioning"/> says. Shared, the document type must carry its partition.</summary>
    protected DocumentRepo(ElasticsearchClient elastic, string indexName, int interval, ILogger logger, Partitioning partitioning) : this(elastic, indexName, interval, logger)
    {
        if (partitioning == Partitioning.SharedIndex && !typeof(IPartitionedDocument).IsAssignableFrom(typeof(T)))
            throw new ArgumentException($"{typeof(T).Name} must be an {nameof(IPartitionedDocument)} to share an index", nameof(partitioning));
        _partitioning = partitioning;
    }

    // ── the flush timer ──────────────────────────────────────────────────────

    private void StartFlushTimer(double intervalMs)
    {
        lock (_timerGate)
        {
            if (_flushTimer is { Enabled: true }) return;
            _flushTimer?.Dispose();
            _flushTimer = new System.Timers.Timer
            {
                Interval = intervalMs,
                AutoReset = true
            };
            _flushTimer.Elapsed += (_, _) => OnFlushTimer();
            _flushTimer.Start();
        }
    }

    private void StopFlushTimer()
    {
        lock (_timerGate)
        {
            if (_flushTimer?.Enabled ?? false)
                _flushTimer?.Stop();
        }
    }

    private void OnFlushTimer()
    {
        // A pass still running (a slow cluster) is not joined by a second one: this tick is skipped.
        FlushAllTenants(wait: false);
        // Live, and nothing left over from the hand-over: the timer has no more work.
        if (NoDelay && PendingWrites == 0)
            StopFlushTimer();
    }

    /// <summary>
    /// The subscription caught up: from now on a write goes straight to Elasticsearch. What the buffer still holds is
    /// flushed first; if Elasticsearch does not take it, it stays buffered — read first, and sent again on a timer —
    /// until it does, rather than being stranded in memory for the life of the process.
    /// </summary>
    public void WithNoDelay()
    {
        _interval = 0;
        FlushAllTenants();
        if (_timing)
        {
            _timing = false;
            var c = CatchUpCalls;
            Logger.LogInformation("{Index}: the catch-up's store calls: {Gets} GETs {GetMs} ms, {Refreshes} refreshes {RefreshMs} ms, {Searches} searches {SearchMs} ms, {Bulks} bulk writes of {BulkDocs} docs {BulkMs} ms, {Clones} clones {CloneMs} ms",
                IndexName, c.Gets, c.GetMs, c.Refreshes, c.RefreshMs, c.Searches, c.SearchMs, c.Bulks, c.BulkDocs, c.BulkMs, c.Clones, c.CloneMs);
        }
        if (PendingWrites == 0)
        {
            StopFlushTimer();
            return;
        }
        Logger.LogError("{Index}: {Pending} document(s) could not be flushed at the hand-over to live and stay buffered until Elasticsearch takes them",
            IndexName, PendingWrites);
        StartFlushTimer(DrainIntervalMs);
    }

    /// <inheritdoc />
    public bool WritesSynchronously => NoDelay;

    /// <inheritdoc />
    public int PendingWrites => _buffers.Values.Sum(b => b.Docs.Count);

    /// <inheritdoc />
    public event Action? FlushStarting;

    /// <inheritdoc />
    public event Action? FlushSucceeded;

    // ── indices ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Ensures the per-tenant index exists. Default behaviour creates it on first use; override only when a
    /// subclass needs custom mappings/settings at creation time.
    /// </summary>
    protected virtual void Init(string tenantId) => EnsureIndex(GetIndexName(tenantId));

    /// <summary>
    /// Resolves the target index for a single write. Defaults to the tenant index; override to route a
    /// document elsewhere (e.g. a regional shard derived from a field on the document). A repo that routes this
    /// way reads a document back with <see cref="TryGetFrom"/>, naming the same index.
    /// </summary>
    protected virtual string ResolveWriteIndex(T doc, string? tenantId) => GetIndexName(tenantId);

    /// <summary>
    /// Whether a buffered document waits for the hand-over to live instead of landing on a catch-up's flush: one an outside
    /// reader acts on as it stands (a key it lets in), whose replayed copy would read as true until the replay reaches the
    /// event that changed it. None by default.
    /// </summary>
    protected virtual bool HeldUntilLive(T doc) => false;

    /// <summary>
    /// Whether a buffered delete waits for the hand-over too: one of a document a later event may make again, so that the replayed
    /// delete would take away what is true now until the replay reached that event. None by default: a delete mostly can only take
    /// something away. The buffer holds a delete by its id alone, so this answers by the id.
    /// </summary>
    protected virtual bool DeleteHeldUntilLive(string id) => false;

    /// <summary>Creates <paramref name="indexName"/> if it does not already exist.</summary>
    protected void EnsureIndex(string indexName)
    {
        if (_knownIndices.TryGetValue(indexName, out var confirmedAt) && Environment.TickCount64 - confirmedAt < RecheckIndexAfterMs)
            return;
        var exists = MyElasticClient.Indices.Exists(indexName);
        if (!exists.Exists)
        {
            var create = MyElasticClient.Indices.Create<T>(indexName, c => c.Mappings(Mappings));
            // Left unconfirmed when it could not be created: the next write asks again.
            if (!create.IsSuccess() && create.ElasticsearchServerError?.Error?.Type != "resource_already_exists_exception")
            {
                Logger.LogError("Failed to create index {Index}: {Info}", indexName, create.DebugInformation);
                return;
            }
        }
        _knownIndices[indexName] = Environment.TickCount64;
    }

    /// <summary>
    /// The mapping an index of <typeparamref name="T"/> is created with: every date, number and flag property mapped by its C#
    /// type, and no date detection, so a string field is text (with its exact `.keyword`) whatever its first value looks like.
    /// Left to dynamic mapping, the first value ever written decides a field's type for the whole index: a message that reads
    /// "2026-10-23" would make the field a date, and every later message a document Elasticsearch refuses. A shared index
    /// would spread that to every partition.
    /// </summary>
    public static void Mappings(Elastic.Clients.Elasticsearch.Mapping.TypeMappingDescriptor<T> mapping)
    {
        mapping.DateDetection(false).NumericDetection(false);
        mapping.Properties(properties =>
        {
            foreach (var property in typeof(T).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                var name = char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
                if (type == typeof(DateTime) || type == typeof(DateTimeOffset)) properties.Date(name);
                else if (type == typeof(double) || type == typeof(float) || type == typeof(decimal)) properties.DoubleNumber(name);
                else if (type == typeof(int) || type == typeof(long) || type == typeof(short)) properties.LongNumber(name);
                else if (type == typeof(bool)) properties.Boolean(name);
            }
        });
    }

    public void Dispose()
    {
        lock (_timerGate)
        {
            _flushTimer?.Stop();
            _flushTimer?.Dispose();
        }
    }

    // ── writes ───────────────────────────────────────────────────────────────

    public void Index(T doc)
    {
        Index(doc, null);
    }

    public void Index(T doc, string? tenantId)
    {
        if (NoDelay)
        {
            var index = ResolveWriteIndex(doc, tenantId);
            var buffer = GetBuffer(tenantId);
            // Under the buffer's lock: a drain still in flight must not land an older copy on top of this write.
            lock (buffer.Lock)
            {
                EnsureIndex(index);
                Stamp(doc, tenantId);
                // Refresh.False (not WaitFor): WaitFor blocks each write until the index's next refresh (~1s),
                // which on the single ordered subscription serialises live projection to ~1 doc/sec (a 40-period
                // refresh took ~40s). The read model is consumed cross-process (eventual consistency is fine), and
                // the in-process readers are real-time anyway: Get-by-id (TryGet) serves from the translog, and the
                // search-based readers refresh the index explicitly first (see Find / AnalysisDocumentRepo.GetAgentSignals).
                // So a per-write refresh wait is pure dead time.
                var resp = MyElasticClient.Index(doc, d => d
                    .Index(index)
                    .Id(StoredId(doc.Id, tenantId))
                    .Refresh(Elastic.Clients.Elasticsearch.Refresh.False));
                CheckResponse(resp, StoredId(doc.Id, tenantId));
                // A copy still held from a flush that failed is older than this write, and is now superseded.
                buffer.Docs.TryRemove(doc.Id, out _);
            }
            return;
        }
        IndexToBuffer(doc, tenantId);
    }

    public void IndexMany(IEnumerable<T> docs, string? tenantId)
    {
        var documents = docs.ToArray();
        if (documents.Length == 0) return;
        if (NoDelay)
        {
            var buffer = GetBuffer(tenantId);
            lock (buffer.Lock)
            {
                foreach (var doc in documents)
                    Stamp(doc, tenantId);
                var writes = documents.Select(d => new PendingWrite(d.Id, d, ResolveWriteIndex(d, tenantId), StoredId(d.Id, tenantId))).ToList();
                foreach (var index in writes.Select(w => w.Index).Distinct())
                    EnsureIndex(index);
                SendLive(buffer, writes);
            }
            return;
        }
        foreach (var doc in documents)
            IndexToBuffer(doc, tenantId);
    }

    // A COPY goes into the buffer: the flush serialises buffered documents on its own thread, so the instance the
    // handler holds (and may keep changing) must never be the one that is flushed.
    private void IndexToBuffer(T doc, string? tenantId)
    {
        var buffer = GetBuffer(tenantId);
        var copy = Clone(doc)!;
        Stamp(copy, tenantId);
        lock (buffer.Lock)
            buffer.Docs[doc.Id] = copy;
    }

    public void Remove(string id)
    {
        Remove(id, null);
    }

    public void Remove(string id, string? tenantId)
    {
        if (NoDelay)
        {
            var buffer = GetBuffer(tenantId);
            lock (buffer.Lock)
            {
                var indexName = GetIndexName(tenantId);
                var resp = MyElasticClient.Delete<T>(StoredId(id, tenantId), d => d.Index(indexName));
                // Already absent is what a delete wants: a replayed archive must not fail the event.
                if (!resp.IsValidResponse && resp.ApiCallDetails?.HttpStatusCode != 404)
                    CheckResponse(resp, StoredId(id, tenantId));
                buffer.Docs.TryRemove(id, out _);
            }
            return;
        }
        RemoveToBuffer(id, tenantId);
    }

    public void RemoveMany(IEnumerable<string> ids, string tenantId)
    {
        var documents = ids.ToArray();
        if (documents.Length == 0) return;
        if (NoDelay)
        {
            var buffer = GetBuffer(tenantId);
            lock (buffer.Lock)
            {
                var indexName = GetIndexName(tenantId);
                SendLive(buffer, documents.Select(id => new PendingWrite(id, null, indexName, StoredId(id, tenantId))).ToList());
            }
            return;
        }
        foreach (var id in documents)
            RemoveToBuffer(id, tenantId);
    }

    private void RemoveToBuffer(string id, string? tenantId)
    {
        var buffer = GetBuffer(tenantId);
        lock (buffer.Lock)
        {
            if (CacheOnlyCatchup)
                buffer.Docs.Remove(id, out _);
            else
                buffer.Docs[id] = null;
        }
    }

    /// <summary>
    /// Deletes a document from ONE named index — for a repo that routes documents to their own index and is
    /// removing the copy it located there (an archive, the old home of a document that moved). A buffered write
    /// that would land in that same index is the document being removed, and goes with it; one routed elsewhere is
    /// the document's new home and stays. A delete Elasticsearch did not take fails the event, like a live write:
    /// dropping the buffered copy anyway would leave the stored one in place with nothing left to remove it.
    /// </summary>
    protected void RemoveFrom(string id, string? tenantId, string index)
    {
        var buffer = GetBuffer(tenantId);
        lock (buffer.Lock)
        {
            if (!CacheOnlyCatchup)
            {
                var resp = MyElasticClient.Delete<T>(StoredId(id, tenantId), d => d.Index(index));
                if (!resp.IsValidResponse && resp.ApiCallDetails?.HttpStatusCode != 404)
                    throw Failure($"Could not remove {LogId(StoredId(id, tenantId))} from {index}", resp, StoredId(id, tenantId));
            }
            if (buffer.Docs.TryGetValue(id, out var buffered) && buffered is not null && ResolveWriteIndex(buffered, tenantId) == index)
                buffer.Docs.TryRemove(id, out _);
        }
    }

    // ── reads ────────────────────────────────────────────────────────────────

    public bool TryGet(string id, [NotNullWhen(true)] out T? doc)
    {
        return TryGet(id, null, out doc);
    }

    public bool TryGet(string id, string? tenantId, [NotNullWhen(true)] out T? doc)
    {
        return TryGetFrom(id, tenantId, null, out doc);
    }

    /// <summary>
    /// A document by id: what the write buffer holds for it, else what Elasticsearch holds in
    /// <paramref name="index"/> (the tenant index when null). The caller gets its own copy.
    /// </summary>
    protected bool TryGetFrom(string id, string? tenantId, string? index, [NotNullWhen(true)] out T? doc)
    {
        // A missing id is a miss, not a crash: handlers derive ids from event data that may be absent, and both the
        // buffer (a null key) and Elasticsearch (an id is required) throw on it, which would fail the whole event.
        if (string.IsNullOrWhiteSpace(id))
        {
            Logger.LogError("{Repo}: a read with a null or empty id was treated as not found", GetType().Name);
            doc = null;
            return false;
        }

        var buffer = GetBuffer(tenantId);
        lock (buffer.Lock)
        {
            if (buffer.Docs.TryGetValue(id, out var buffered))
            {
                doc = Clone(buffered);
                return doc is not null;
            }
            if (CacheOnlyCatchup)
            {
                doc = null;
                return false;
            }
            var indexName = index ?? GetIndexName(tenantId);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var response = MyElasticClient.Get<T>(StoredId(id, tenantId), g => g.Index(indexName));
            Timed(ref _gets, ref _getTicks, sw.ElapsedTicks);
            if (!response.Found && response.ApiCallDetails?.HttpStatusCode != 404)
                throw Failure($"Get of {LogId(StoredId(id, tenantId))} from {indexName} failed", response, StoredId(id, tenantId));
            doc = response.Found ? response.Source : null;
            return doc is not null;
        }
    }

    /// <summary>
    /// What the write buffer holds for an id, without asking Elasticsearch. True with a copy = a write is pending;
    /// true with null = a delete is pending; false = the buffer says nothing and Elasticsearch is the answer.
    /// </summary>
    protected bool TryGetBuffered(string id, string? tenantId, out T? doc)
    {
        doc = null;
        if (string.IsNullOrWhiteSpace(id)) return false;
        var buffer = GetBuffer(tenantId);
        lock (buffer.Lock)
        {
            if (!buffer.Docs.TryGetValue(id, out var buffered)) return false;
            doc = Clone(buffered);
            return true;
        }
    }

    /// <summary>
    /// A search that sees the write buffer: the buffered documents that satisfy <paramref name="matches"/>, plus the
    /// tenant index's hits for <paramref name="query"/> that the buffer does not hold (the buffer is the newer truth
    /// for every id in it, a pending delete included). The two must say the same thing — one in the query DSL, one
    /// in C# — and keeping them in step is the caller's. A search Elasticsearch did not answer fails the event: half
    /// an answer would read as "these are all". In a shared index the search is held to the partition here, never by the caller.
    /// </summary>
    protected IReadOnlyList<T> Find(string? tenantId, Action<QueryDescriptor<T>> query, Func<T, bool> matches, int size, bool refreshIndex = true)
    {
        var buffer = GetBuffer(tenantId);
        lock (buffer.Lock)
        {
            var found = new List<T>();
            foreach (var (_, buffered) in buffer.Docs)
                if (buffered is not null && matches(buffered))
                    found.Add(Clone(buffered)!);
            if (CacheOnlyCatchup) return found;

            var indexName = GetIndexName(tenantId);
            var held = buffer.Docs.Keys.Select(id => StoredId(id, tenantId)).ToArray();
            var key = GetKey(tenantId);
            Action<QueryDescriptor<T>> scoped = Shared
                ? q => q.Bool(b => b.Filter(f => f.Term(t => t.Field(PartitionField).Value(key))).Must(query))
                : query;
            // Writes use Refresh.False: make what was just written searchable before searching for it.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (refreshIndex)
            {
                MyElasticClient.Indices.Refresh(indexName);
                Timed(ref _refreshes, ref _refreshTicks, sw.ElapsedTicks);
                sw.Restart();
            }
            var response = MyElasticClient.Search<T>(s =>
            {
                s.Indices(indexName).Size(size);
                if (held.Length == 0)
                    s.Query(scoped);
                else
                    s.Query(q => q.Bool(b => b
                        .Must(scoped)
                        .MustNot(mn => mn.Ids(i => i.Values(new Ids(held))))));
            });
            Timed(ref _searches, ref _searchTicks, sw.ElapsedTicks);
            // An index not made yet (or removed behind the service) holds nothing: the buffer is the whole answer.
            if (IndexMissing(response))
                return found;
            if (!response.IsSuccess() || response.Documents is null)
                throw Failure($"Search on {indexName} failed", response);
            // The query already leaves the buffered ids out; this keeps the answer right if it ever did not.
            found.AddRange(response.Documents.Where(d => !buffer.Docs.ContainsKey(d.Id)));
            return found;
        }
    }

    /// <summary>
    /// A search of every partition of the shared index that sees every write buffer: the buffered documents of any partition that
    /// satisfy <paramref name="matches"/>, plus the index's hits for <paramref name="query"/> that no buffer holds (the buffer is the
    /// newer truth for every id in it). For a read that cannot name a partition before it finds one. Fails the event as
    /// <see cref="Find"/> does when Elasticsearch does not answer.
    /// </summary>
    protected IReadOnlyList<T> FindEverywhere(Action<QueryDescriptor<T>> query, Func<T, bool> matches, int size)
    {
        if (!Shared) throw new InvalidOperationException("A search of every partition needs the shared index");
        var found = new List<T>();
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, buffer) in _buffers)
            lock (buffer.Lock)
                foreach (var (id, buffered) in buffer.Docs)
                {
                    held.Add(StoredId(id, key));
                    if (buffered is not null && matches(buffered)) found.Add(Clone(buffered)!);
                }
        if (CacheOnlyCatchup) return found;
        MyElasticClient.Indices.Refresh(IndexName);
        var response = MyElasticClient.Search<T>(s => s.Indices(IndexName).Size(size).Query(query));
        if (IndexMissing(response)) return found;
        if (!response.IsSuccess() || response.Documents is null)
            throw Failure($"Search on {IndexName} failed", response);
        found.AddRange(response.Documents.Where(d => d is not IPartitionedDocument p || !held.Contains(StoredId(d.Id, p.Partition))));
        return found;
    }

    public bool TryGetMany(IEnumerable<string> ids, out IEnumerable<T> docs)
    {
        return TryGetMany(ids, null, out docs);
    }

    public bool TryGetMany(IEnumerable<string> ids, string? tenantId, out IEnumerable<T> docs, bool refreshIndex = true)
    {
        WaitForIndex(tenantId);
        return TryGetMany(ids, tenantId, out docs);
    }

    public bool TryGetMany(IEnumerable<string> ids, string? tenantId, out IEnumerable<T> docs)
    {
        var buffer = GetBuffer(tenantId);
        lock (buffer.Lock)
        {
            var idSet = ids.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet();
            // Copies, made here under the lock: a deferred enumeration would read the buffer outside it.
            var found = new List<T>();
            foreach (var id in idSet)
                if (buffer.Docs.TryGetValue(id, out var buffered) && buffered is not null)
                    found.Add(Clone(buffered)!);
            if (!CacheOnlyCatchup)
            {
                var indexName = GetIndexName(tenantId);
                foreach (var id in idSet.Where(id => !buffer.Docs.ContainsKey(id)))
                {
                    var response = MyElasticClient.Get<T>(StoredId(id, tenantId), g => g.Index(indexName));
                    if (!response.Found && response.ApiCallDetails?.HttpStatusCode != 404)
                        throw Failure($"Get of {LogId(StoredId(id, tenantId))} from {indexName} failed", response, StoredId(id, tenantId));
                    if (response.Found && response.Source != null)
                        found.Add(response.Source);
                }
            }
            docs = found;
            return found.Count > 0;
        }
    }

    // A read never hands out a buffered instance, and a write never buffers the caller's: the flush serialises
    // buffered documents on its own thread, and a handler that changes a document and then abandons it must not
    // have changed what is read next. The copy goes through the serialiser Elasticsearch itself round-trips
    // documents with, so a buffered read is the same document a live read would be.
    private T? Clone(T? doc)
    {
        if (doc is null) return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return CloneThroughJson(doc); }
        finally { Timed(ref _clones, ref _cloneTicks, sw.ElapsedTicks); }
    }

    private T CloneThroughJson(T doc)
    {
        var serializer = MyElasticClient.ElasticsearchClientSettings.SourceSerializer;
        using var stream = new MemoryStream();
        serializer.Serialize(doc, stream);
        stream.Position = 0;
        return serializer.Deserialize<T>(stream)!;
    }

    // ── flushing ─────────────────────────────────────────────────────────────

    /// <summary>One write: the document's own id (the buffer's key), the document (null = a delete), its index and the id it is stored under there.</summary>
    private readonly record struct PendingWrite(string Id, T? Doc, string Index, string StoredId);

    /// <summary>
    /// One pass over every tenant's write buffer. True when the pass left nothing held for retry — only then is
    /// <see cref="FlushSucceeded"/> raised. False also when another pass was running and this one did not wait.
    /// </summary>
    internal bool FlushAllTenants(bool wait = true)
    {
        if (wait)
            Monitor.Enter(_flushPass);
        else if (!Monitor.TryEnter(_flushPass))
            return false;
        try
        {
            FlushStarting?.Invoke();
            var clean = true;
            foreach (var key in _buffers.Keys)
            {
                try
                {
                    clean &= Flush(key);
                }
                catch (Exception e)
                {
                    // A timer thread has nobody to catch for it; what was not flushed is still in the buffer.
                    clean = false;
                    Logger.LogError(e, "{Index}: flush failed: {Reason}", IndexName, e.GetBaseException().Message);
                }
            }
            if (clean)
                FlushSucceeded?.Invoke();
            return clean;
        }
        finally
        {
            Monitor.Exit(_flushPass);
        }
    }

    private bool Flush(string key)
    {
        if (!_buffers.TryGetValue(key, out var buffer) || buffer.Docs.IsEmpty)
            return true;
        lock (buffer.Lock)
        {
            var tenantIndex = GetIndexName(key);
            // Every buffered document goes through the SAME resolver the live path uses: a repo that routes per
            // document (Analysing: one regional index per exchange) flushes each to its own index.
            // Catching up, what waits for the head stays out of the pass (and keeps it from being clean).
            var writes = buffer.Docs
                .Where(entry => NoDelay || (entry.Value is null ? !DeleteHeldUntilLive(entry.Key) : !HeldUntilLive(entry.Value)))
                .Select(entry => new PendingWrite(entry.Key, entry.Value, entry.Value is null ? tenantIndex : ResolveWriteIndex(entry.Value, key), StoredId(entry.Key, key)))
                .ToList();
            var keptBack = buffer.Docs.Count - writes.Count;
            if (writes.Count == 0) return keptBack == 0;
            foreach (var index in writes.Where(w => w.Doc is not null).Select(w => w.Index).Distinct())
                EnsureIndex(index);

            var swBulk = System.Diagnostics.Stopwatch.StartNew();
            var outcome = Send(writes);
            Timed(ref _bulks, ref _bulkTicks, swBulk.ElapsedTicks);
            if (_timing) Interlocked.Add(ref _bulkDocs, writes.Count);

            // What Elasticsearch acknowledged — and what it refused for good — leaves the buffer. What it did not
            // answer for stays: still read first, and sent again on the next pass.
            foreach (var write in writes)
                if (!outcome.Held.Contains(write.Id))
                    buffer.Docs.TryRemove(write.Id, out _);

            var written = writes.Count - outcome.Held.Count - outcome.RefusedIds.Count;
            if (written > 0)
                Logger.LogInformation("Sync service {TenantId}-{IndexName} flushed {Count} docs across {Indices} index(es)",
                    key, IndexName, written, writes.Select(w => w.Index).Distinct().Count());
            if (outcome.Held.Count > 0)
                Logger.LogError("Sync service {TenantId}-{IndexName}: {Count} document(s) were not acknowledged and stay buffered for the next flush",
                    key, IndexName, outcome.Held.Count);
            return outcome.Held.Count == 0 && keptBack == 0;
        }
    }

    private sealed class BulkOutcome
    {
        /// <summary>Ids Elasticsearch did not answer for, or answered with a failure that may pass: to send again.</summary>
        public HashSet<string> Held { get; } = [];
        /// <summary>Documents Elasticsearch refused as they are (400): sending them again cannot succeed.</summary>
        public HashSet<string> RefusedIds { get; } = [];
        public string? FirstFailure { get; set; }
    }

    // Sends writes in bounded batches and says, per write, whether it landed. Never throws.
    private BulkOutcome Send(IReadOnlyList<PendingWrite> writes)
    {
        var outcome = new BulkOutcome();
        foreach (var batch in writes.Chunk(BulkBatchSize))
            SendBatch(batch, outcome);
        return outcome;
    }

    private void SendBatch(PendingWrite[] batch, BulkOutcome outcome)
    {
        {
            BulkResponse? response = null;
            string? failure = null;
            try
            {
                response = MyElasticClient.Bulk(b =>
                {
                    foreach (var write in batch)
                    {
                        if (write.Doc is null)
                            b.Delete<T>(d => d.Id(write.StoredId).Index(write.Index));
                        else
                            b.Index<T>(write.Doc, i => i.Id(write.StoredId).Index(write.Index));
                    }
                });
            }
            catch (Exception e)
            {
                failure = e.GetBaseException().Message;
            }

            // The request itself failed (a timeout, a refused body, a 5xx): nothing in it is known to have landed.
            // A response with no server error and no items is exactly that — never "no errors".
            var status = response?.ApiCallDetails?.HttpStatusCode;
            if (response is null || status is not (>= 200 and < 300) || response.Items is null || response.Items.Count != batch.Length)
            {
                failure ??= response?.ElasticsearchServerError?.Error?.Reason
                            ?? response?.ApiCallDetails?.OriginalException?.GetBaseException().Message
                            ?? $"HTTP {status?.ToString() ?? "no response"}";
                // Elasticsearch's words about a whole request may name any document in it (an id too long, say).
                failure = ScrubAll(failure, batch.Select(w => w.StoredId))!;
                if (Refused(status) && batch.Length > 1)
                {
                    // One write it can never take refuses the whole request: each again on its own, so the others land and
                    // only that one is refused, rather than holding them all, and the checkpoint with them, for good.
                    Logger.LogError("Bulk request to {Index} was refused for {Count} document(s) ({Reason}): sending each on its own", IndexName, batch.Length, failure);
                    foreach (var write in batch)
                        SendBatch([write], outcome);
                    return;
                }
                outcome.FirstFailure ??= failure;
                foreach (var write in batch)
                {
                    if (Refused(status))
                    {
                        outcome.RefusedIds.Add(write.Id);
                        Logger.LogError("Elasticsearch refused document {Id} in index {Index} — dropped: {Reason}", LogId(write.StoredId), write.Index, failure);
                    }
                    else
                        outcome.Held.Add(write.Id);
                }
                if (!Refused(status))
                    Logger.LogError("Bulk request to {Index} failed for {Count} document(s): {Reason}", IndexName, batch.Length, failure);
                return;
            }

            // Items come back in request order.
            var items = response.Items.ToList();
            for (var i = 0; i < batch.Length; i++)
            {
                var write = batch[i];
                var item = items[i];
                if (item.Status is >= 200 and < 300) continue;
                // A delete of a document that is already absent is what the delete wanted.
                if (write.Doc is null && item.Status == 404) continue;

                var reason = Scrub(item.Error?.Reason, write.StoredId) ?? $"status {item.Status}";
                outcome.FirstFailure ??= reason;
                if (Refused(item.Status))
                {
                    // Refused as it is (a mapping it cannot satisfy): retrying can never succeed, and holding it
                    // would hold the checkpoint with it for good. The live path skips such an event the same way.
                    outcome.RefusedIds.Add(write.Id);
                    Logger.LogError("Elasticsearch refused document {Id} in index {Index} — dropped: {Reason}", LogId(write.StoredId), write.Index, reason);
                }
                else
                {
                    outcome.Held.Add(write.Id);
                    Logger.LogError("Bulk operation failed for document {Id} in index {Index}: {Reason}", LogId(write.StoredId), write.Index, reason);
                }
            }
        }
    }

    /// <summary>
    /// Whether Elasticsearch refused a request as it is, so sending it again can never succeed: a 400, the request or the
    /// document itself is wrong, or a 413, too large as it is (a whole bulk is then sent again write by write, and only a single
    /// write too large is dropped). Every other failure may pass (a 5xx, a timeout, a throttle, a credential rotated, a 404 or a 405
    /// from a gateway in front of a cluster being moved) and is held or waited on, never dropped: a document dropped is an event
    /// lost for good once the checkpoint passes it.
    /// </summary>
    private static bool Refused(int? status) => status is 400 or 413;

    private static bool IndexMissing(Elastic.Transport.Products.Elasticsearch.ElasticsearchResponse response) =>
        response.ApiCallDetails?.HttpStatusCode == 404 && response.ElasticsearchServerError?.Error?.Type == "index_not_found_exception";

    // The live bulk path. Every write Elasticsearch acknowledged supersedes a copy still held from a failed flush —
    // whatever happened to the others, or a later drain would put the older copy back over it. Then a write that did
    // not land fails the event, like a single live write does.
    private void SendLive(WriteBuffer buffer, IReadOnlyList<PendingWrite> writes)
    {
        var outcome = Send(writes);
        foreach (var write in writes)
            if (!outcome.Held.Contains(write.Id) && !outcome.RefusedIds.Contains(write.Id))
                buffer.Docs.TryRemove(write.Id, out _);
        var message = $"Elasticsearch bulk operation failed for {outcome.Held.Count + outcome.RefusedIds.Count} of {writes.Count} document(s): {outcome.FirstFailure}";
        if (outcome.Held.Count > 0)
            throw new StoreUnavailableException(message);
        if (outcome.RefusedIds.Count > 0)
            throw new InvalidOperationException(message);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private WriteBuffer GetBuffer(string? tenantId)
    {
        var key = GetKey(tenantId);
        return _buffers.GetOrAdd(key, _ =>
        {
            if (tenantId is not null) Init(tenantId);
            return new WriteBuffer();
        });
    }

    private string GetKey(string? tenantId)
    {
        return _multiTenant && !string.IsNullOrWhiteSpace(tenantId) ? tenantId.ToLower() : "default";
    }

    protected string GetIndexName(string? tenantId)
    {
        var indexName = IndexName;
        if (Shared)
            return indexName;
        if (_multiTenant)
            indexName = string.IsNullOrWhiteSpace(tenantId) ? $"default-{IndexName}" : $"{tenantId.ToLower()}-{IndexName}";
        else if (!IndexName.StartsWith(DefaultIndexPrefix))
            indexName = $"{DefaultIndexPrefix}-{IndexName}";
        return indexName;
    }

    /// <summary>The id a document is stored under: its own in an index of its partition's, `{partition}:{id}` in a shared one.</summary>
    protected string StoredId(string id, string? tenantId) => Shared ? $"{GetKey(tenantId)}:{id}" : id;

    // A shared index's document says which partition it is: a reader filters on it. Set on the instance about to be written.
    private void Stamp(T doc, string? tenantId)
    {
        if (Shared && doc is IPartitionedDocument partitioned)
            partitioned.Partition = GetKey(tenantId);
    }

    /// <summary>How a document's stored id may appear in a log line or an exception: as it is, unless a subclass says it is a secret.</summary>
    protected virtual string LogId(string storedId) => storedId;

    // A write Elasticsearch did not take fails the event, saying what Elasticsearch answered but never the request: its URL
    // carries the stored id, which may be a secret (LogId).
    private void CheckResponse(Elastic.Transport.Products.Elasticsearch.ElasticsearchResponse response, string storedId)
    {
        if (response == null || response.IsValidResponse is false)
            throw Failure($"Elasticsearch did not take {LogId(storedId)}", response, storedId);
    }

    /// <summary>
    /// The exception a call Elasticsearch did not answer as asked fails the event with: refused (<see cref="Refused"/>: the request
    /// can never succeed as it is) or <see cref="StoreUnavailableException"/> (no answer, a 5xx, a timeout, a throttle, a
    /// credential not taken: the same request may succeed later). It says what Elasticsearch answered, never the request.
    /// </summary>
    private Exception Failure(string what, Elastic.Transport.Products.Elasticsearch.ElasticsearchResponse? response, string? storedId = null)
    {
        var message = $"{what}: {Answer(response, storedId)}";
        return Refused(response?.ApiCallDetails?.HttpStatusCode)
            ? new InvalidOperationException(message)
            : new StoreUnavailableException(message);
    }

    /// <summary>What Elasticsearch answered, without the request it answered (no URL, no body), scrubbed (<see cref="Scrub"/>).</summary>
    private string Answer(Elastic.Transport.Products.Elasticsearch.ElasticsearchResponse? response, string? storedId = null)
    {
        if (response is null) return "no response";
        var status = response.ApiCallDetails?.HttpStatusCode?.ToString() ?? "no status";
        var error = response.ElasticsearchServerError?.Error;
        var cause = error is not null ? $"{error.Type}: {Scrub(error.Reason, storedId)}" : response.ApiCallDetails?.OriginalException?.GetType().Name ?? "no error body";
        return $"HTTP {status}, {cause}";
    }

    /// <summary>
    /// Elasticsearch's own words about a document, fit for a log line: they name the document by its stored id (a device code,
    /// for a registration) and quote the value it could not take (an email, an agent's label). The id becomes its LogId, and
    /// the quoted value is withheld.
    /// </summary>
    private string? Scrub(string? reason, string? storedId) => ScrubAll(reason, storedId is null ? [] : [storedId]);

    /// <summary>
    /// <see cref="Scrub"/> for words that may name any of several documents: every exact stored id is replaced first, longest
    /// first, then whatever other id the words quote, once, leaving an id already replaced as it is. So an id holding a quote
    /// is never cut in two by the quoted-id pass, whatever order the ids come in.
    /// </summary>
    internal string? ScrubAll(string? reason, IEnumerable<string> storedIds)
    {
        if (string.IsNullOrEmpty(reason)) return reason;
        var preview = reason.IndexOf("Preview of field's value", StringComparison.Ordinal);
        if (preview >= 0) reason = reason[..preview] + "(the value is withheld)";
        // One pass over the words for every id at once, longest first: what one replacement wrote is never read by another.
        var ids = storedIds.Where(i => i.Length > 0).Distinct().OrderByDescending(i => i.Length).ToList();
        var replaced = new HashSet<string>(ids.Select(LogId), StringComparer.Ordinal);
        if (ids.Count > 0)
            reason = System.Text.RegularExpressions.Regex.Replace(reason, string.Join("|", ids.Select(System.Text.RegularExpressions.Regex.Escape)), m => LogId(m.Value));
        return System.Text.RegularExpressions.Regex.Replace(reason, "id '([^']*)'",
            m => replaced.Contains(m.Groups[1].Value) ? m.Value : $"id '{LogId(m.Groups[1].Value)}'");
    }

    // The write buffer of one tenant. Null = a pending delete. Private: nothing outside this class reads or writes
    // it directly — that is what keeps every read and every write on the contract above.
    private sealed class WriteBuffer
    {
        public object Lock { get; } = new();
        public readonly ConcurrentDictionary<string, T?> Docs = new();
    }

    public void WaitForIndex(string? tenantId)
    {
        var indexName = GetIndexName(tenantId);
        MyElasticClient.Indices.Refresh(indexName);
    }

    /// <summary>Forgets a tenant: its own index, or, in a shared index, every document of its partition (the index stays for the others).</summary>
    public void DeleteIndex(string tenantId)
    {
        var indexName = GetIndexName(tenantId);
        _buffers.TryRemove(GetKey(tenantId), out _);
        if (Shared)
        {
            var key = GetKey(tenantId);
            // Writes are Refresh.False: what the partition got a moment ago is not searchable yet, and a delete by query only
            // reaches what is.
            MyElasticClient.Indices.Refresh(indexName);
            var response = MyElasticClient.DeleteByQuery<T>(indexName, d => d
                .Refresh(true)
                .Query(q => q.Term(t => t.Field(PartitionField).Value(key))));
            if (IndexMissing(response))
                return;   // no index, nothing of the partition's to forget
            if (!response.IsValidResponse)
                throw Failure($"Could not forget partition {key} in {indexName}", response);
            Logger.LogInformation("Deleted {Count} document(s) of partition {Partition} from {Index}", response.Deleted, key, indexName);
            return;
        }
        MyElasticClient.Indices.Delete(indexName);
        _knownIndices.TryRemove(indexName, out _);
        Logger.LogInformation($"Deleted index {indexName}");
    }
}

/// <summary>How a multi-tenant repo lays its partitions out in Elasticsearch.</summary>
public enum Partitioning
{
    /// <summary>One index per tenant, `{tenant}-{index}`.</summary>
    IndexPerTenant,
    /// <summary>One index every tenant shares; each document carries its partition and is stored under `{partition}:{id}`.</summary>
    SharedIndex
}

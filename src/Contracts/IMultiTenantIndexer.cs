namespace Windlet.Synchroniser.Contracts;

public interface IMultiTenantIndexer<T> where T : class
{
    string IndexName { get; }

    void Index(T doc);
    void Remove(string id);

    void Index(T doc, string? tenantId);
    void IndexMany(IEnumerable<T> docs, string? tenantId);
    void Remove(string id, string? tenantId);
    void RemoveMany(IEnumerable<string> ids, string tenantId);
    void DeleteIndex(string tenantId);
    /// <summary>Makes what was written to a tenant's partition searchable now (writes do not wait for Elasticsearch's refresh).</summary>
    void WaitForIndex(string? tenantId);
    /// <summary>Writes what a tenant's partition holds in the write buffer (a catch-up buffers its writes) to Elasticsearch now; what it does not take stays buffered.</summary>
    void FlushPartition(string? tenantId);

    void WithNoDelay();
}
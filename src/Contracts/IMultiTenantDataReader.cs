using System.Diagnostics.CodeAnalysis;

namespace Windlet.Synchroniser.Contracts;

public interface IMultiTenantDataReader<T> where T : class
{
    string IndexName { get; }
    bool TryGetMany(IEnumerable<string> ids, string? tenantId, out IEnumerable<T> docs, bool refreshIndex = true);
    bool TryGet(string id, [NotNullWhen(true)] out T? doc);
    bool TryGetMany(IEnumerable<string> ids, out IEnumerable<T> docs);

    bool TryGet(string id, string? tenantId, [NotNullWhen(true)] out T? doc);
    bool TryGetMany(IEnumerable<string> ids, string tenantId, out IEnumerable<T> docs);
}
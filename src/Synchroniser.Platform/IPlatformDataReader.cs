using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Platform;

/// <summary>What the folds read back: a document by id in its partition, the write buffer first (the store's contract).</summary>
public interface IPlatformDataReader : IMultiTenantDataReader<PlatformDoc>
{
}

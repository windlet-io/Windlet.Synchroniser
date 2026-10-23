using Contracts;
using Synchroniser.Platform.Model;

namespace Synchroniser.Platform;

public interface IPlatformDataReader : IMultiTenantDataReader<PlatformDoc>
{
    /// <summary>Every Asset document of a project (a search that sees the write buffer, refreshed first): what an archive dates for expiry.</summary>
    IReadOnlyList<PlatformDoc> GetAssetsByProject(string projectId, string tenantId);

    /// <summary>Every document of one kind that a tenant holds (a search that sees the write buffer, refreshed first): what closing an account has to reach.</summary>
    IReadOnlyList<PlatformDoc> GetByTenant(string docType, string tenantId, int size = 5000);

    /// <summary>The accounts (their tenant ids) whose profile carries this email, lowercased: who an invitation is for (Synion.Docs#94).</summary>
    IReadOnlyList<string> FindAccountsByEmail(string email);
}

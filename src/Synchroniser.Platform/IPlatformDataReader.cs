using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Platform;

/// <summary>What the folds read back: a document by id in its partition, the write buffer first (the store's contract).</summary>
public interface IPlatformDataReader : IMultiTenantDataReader<PlatformDoc>
{
    /// <summary>A workspace's Member documents, the write buffer first.</summary>
    IReadOnlyList<PlatformDoc> MembersOf(string workspaceId);

    /// <summary>A workspace's invitations still pending, the write buffer first.</summary>
    IReadOnlyList<PlatformDoc> PendingInvitationsOf(string workspaceId);

    /// <summary>The answers of this account still waiting for their email.</summary>
    IReadOnlyList<PlatformDoc> PendingRepliesOf(string account);

    /// <summary>The open accounts (their ids) holding this email, whatever its casing, the write buffers first: who an invitation is for. Only the ids leave.</summary>
    IReadOnlyList<string> FindAccountsByEmail(string email);
}

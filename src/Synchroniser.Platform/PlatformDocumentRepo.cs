using System.Security.Cryptography;
using System.Text;
using Windlet.Synchroniser.Core;
using Elastic.Clients.Elasticsearch;
using Microsoft.Extensions.Logging;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Platform;

/// <summary>
/// Windlet's one index, shared by every account (<see cref="Partitioning.SharedIndex"/>): each document is stored under
/// `{partition}:{id}` and carries its partition, the account's id or the platform's own (`platform-001`) for what belongs
/// to nobody yet. Reads go through the core, the write buffer first, so a fold that reads while the subscription catches up
/// sees what the previous events wrote.
/// </summary>
public class PlatformDocumentRepo(ElasticsearchClient elastic, string indexName, int interval, ILogger logger)
    : DocumentRepo<PlatformDoc>(elastic, indexName, interval, logger, Partitioning.SharedIndex), IPlatformDataReader
{
    /// <summary>More than a workspace's bounds (50 people, 50 waiting, and the expired not yet closed): a close reads all of them.</summary>
    private const int MaxPeopleRead = 5000;

    /// <summary>
    /// The platform's partition holds the registrations, whose id is a device code that redeems a key until it is claimed: a log
    /// line or an exception names a digest of any document there, never its id.
    /// </summary>
    protected override string LogId(string storedId) => Redacted(storedId);

    /// <summary>
    /// What the API's gate lets a key in by, and what its device flow mints a key from, waits for the head (spec#128): every
    /// start replays from 0 over the last start's index, and a replayed account, administrator or node holding a key that was
    /// later revoked or replaced (or a registration approved and later claimed) would open the door again from the flush
    /// until the replay reached the event that took it. So does a platform setting (spec#148), which the API serves every account
    /// as it stands: a replayed value an administrator later replaced would be served again until the replay reached the
    /// replacement. So does a workspace's Member, what the gates read: a replayed member who was later removed would be let in
    /// again, with the Membership and the Invitation that say the same. So does an account's Cash, which a rebuilt index would serve
    /// as less than it holds until the replay reached its last fact. So does an answer, which market-pm reads to email: a rebuilt
    /// index would serve one already emailed as waiting until the replay reached what came of its email.
    /// </summary>
    protected override bool HeldUntilLive(PlatformDoc doc) =>
        doc.DocType is DocTypes.Account or DocTypes.Administrator or DocTypes.Node or DocTypes.Registration or DocTypes.AdminRegistration
            or DocTypes.PlatformSetting or DocTypes.TenantSetting or DocTypes.ModelKey or DocTypes.Member or DocTypes.Membership or DocTypes.Invitation or DocTypes.Cash or DocTypes.SupportReply;

    /// <summary>
    /// A person removed and later back is in now, and the replayed removal must not put them out until the replay reaches their
    /// return: their Member and Membership keep how the last start left them, the deletes included, until the hand-over.
    /// </summary>
    protected override bool DeleteHeldUntilLive(string id) =>
        id.StartsWith("member:", StringComparison.Ordinal) || id.StartsWith("membership:", StringComparison.Ordinal) || id.StartsWith("model-key:", StringComparison.Ordinal);

    public IReadOnlyList<PlatformDoc> MembersOf(string workspaceId) =>
        Find(workspaceId,
            q => q.Term(t => t.Field("docType.keyword").Value(DocTypes.Member)),
            d => d.DocType == DocTypes.Member,
            MaxPeopleRead);

    public IReadOnlyList<PlatformDoc> PendingInvitationsOf(string workspaceId) =>
        Find(SynchroniserService.PlatformTenantId,
            q => q.Bool(b => b.Must(
                m => m.Term(t => t.Field("docType.keyword").Value(DocTypes.Invitation)),
                m => m.Term(t => t.Field("workspaceId.keyword").Value(workspaceId)),
                m => m.Term(t => t.Field("status.keyword").Value("pending")))),
            d => d.DocType == DocTypes.Invitation && d.WorkspaceId == workspaceId && d.Status == "pending",
            MaxPeopleRead);

    public IReadOnlyList<PlatformDoc> PendingRepliesOf(string account) =>
        Find(account,
            q => q.Bool(b => b.Must(
                m => m.Term(t => t.Field("docType.keyword").Value(DocTypes.SupportReply)),
                m => m.Term(t => t.Field("supportEmail.keyword").Value("pending")))),
            d => d.DocType == DocTypes.SupportReply && d.SupportEmail == "pending",
            MaxPeopleRead);

    /// <summary>
    /// Across every partition of the one index, past the write buffer, because no partition can be named before the email finds it.
    /// It decides no document, only who to nudge: an answer it cannot give leaves a page to read on its next open, never a failed event.
    /// </summary>
    public IReadOnlyList<string> FindAccountsByEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return [];
        try
        {
            var response = MyElasticClient.Search<PlatformDoc>(s => s
                .Indices(IndexName)
                .Size(10)
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value(DocTypes.Account)),
                    m => m.Term(t => t.Field("email.keyword").Value(email.Trim().ToLowerInvariant()).CaseInsensitive(true))))));
            if (response.IsValidResponse)
                return response.Documents.Where(d => d.ClosedAt is null && !string.IsNullOrEmpty(d.TenantId)).Select(d => d.TenantId!).Distinct().ToList();
            logger.LogError("Reading who an invitation is for failed: {Reason}", response.ElasticsearchServerError?.Error?.Reason ?? "no answer");
        }
        catch (Exception e)
        {
            logger.LogError("Reading who an invitation is for failed: {Reason}", e.GetBaseException().Message);
        }
        return [];
    }

    public static string Redacted(string storedId) =>
        storedId.StartsWith(SynchroniserService.PlatformTenantId + ":", StringComparison.Ordinal)
            ? $"{SynchroniserService.PlatformTenantId}:sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storedId)))[..12].ToLowerInvariant()}"
            : storedId;
}

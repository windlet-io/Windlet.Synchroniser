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
    /// replacement.
    /// </summary>
    protected override bool HeldUntilLive(PlatformDoc doc) =>
        doc.DocType is DocTypes.Account or DocTypes.Administrator or DocTypes.Node or DocTypes.Registration or DocTypes.AdminRegistration
            or DocTypes.PlatformSetting or DocTypes.TenantSetting;

    public static string Redacted(string storedId) =>
        storedId.StartsWith(SynchroniserService.PlatformTenantId + ":", StringComparison.Ordinal)
            ? $"{SynchroniserService.PlatformTenantId}:sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storedId)))[..12].ToLowerInvariant()}"
            : storedId;
}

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
    : DocumentRepo<PlatformDoc>(elastic, indexName, interval, logger, Partitioning.SharedIndex), IPlatformDataReader;

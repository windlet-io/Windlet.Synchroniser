using Core;
using Elastic.Clients.Elasticsearch;
using Microsoft.Extensions.Logging;
using Synchroniser.Platform.Model;

namespace Synchroniser.Platform;

/// <summary>
/// The tenant-partitioned platform index (`{tenantId}-{index}`); registrations live in the platform tenant's partition.
/// Its searches go through the core's <c>Find</c>: the query in the DSL and the same predicate in C#, so a fold that
/// searches while the subscription catches up sees what the previous events wrote to the write buffer, never the state
/// of the last flush. A search Elasticsearch does not answer fails the event.
/// </summary>
public class PlatformDocumentRepo(ElasticsearchClient elastic, string indexName, int interval, ILogger logger)
    : DocumentRepo<PlatformDoc>(elastic, indexName, interval, logger), IPlatformDataReader
{
    public IReadOnlyList<PlatformDoc> GetByTenant(string docType, string tenantId, int size = 5000) =>
        Find(tenantId,
            q => q.Term(t => t.Field("docType.keyword").Value(docType)),
            d => d.DocType == docType,
            size);

    /// <summary>
    /// Across every partition: the UserProfile documents with this email (lowercased, as invitations carry it). Only the ids leave
    /// this method: it tells the invited person's own group that something waits for them, never the email.
    /// </summary>
    public IReadOnlyList<string> FindAccountsByEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return [];
        var response = MyElasticClient.Search<PlatformDoc>(s => s
            .Indices($"*-{IndexName}")
            .IgnoreUnavailable(true)
            .Size(10)
            .Query(q => q.Bool(b => b.Must(
                m => m.Term(t => t.Field("docType.keyword").Value(DocTypes.UserProfile)),
                // A profile keeps its email as the account gave it; an invitation's is lowercased: match whatever the casing.
                m => m.Term(t => t.Field("email.keyword").Value(email.Trim().ToLowerInvariant()).CaseInsensitive(true))))));
        if (!response.IsValidResponse) return [];
        return response.Documents.Where(d => d.ClosedAt is null && !string.IsNullOrWhiteSpace(d.TenantId)).Select(d => d.TenantId!).Distinct().ToList();
    }

    public IReadOnlyList<PlatformDoc> GetAssetsByProject(string projectId, string tenantId) =>
        Find(tenantId,
            q => q.Bool(b => b.Must(
                m => m.Term(t => t.Field("docType.keyword").Value(DocTypes.Asset)),
                m => m.Term(t => t.Field("projectId.keyword").Value(projectId)))),
            d => d.DocType == DocTypes.Asset && d.ProjectId == projectId,
            1000);
}

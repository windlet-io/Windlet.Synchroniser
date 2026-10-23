using Elastic.Clients.Elasticsearch;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Hubs;

/// <summary>Whether a person owns an organisation: the hub lets its owner listen to the organisation's group.</summary>
public interface IOrganisationOwners
{
    /// <summary>True when <paramref name="organisationId"/> is an open organisation whose owner is <paramref name="personId"/>. Fails closed.</summary>
    Task<bool> OwnsAsync(string personId, string organisationId);
}

/// <summary>
/// One GET by id of the organisation's Account document in the one index (`{organisation}:{organisation}`), the document this
/// projector writes from OrganisationOnboardedV1: an organisation, not closed, naming the person its owner.
/// </summary>
public sealed class ElasticOrganisationOwners(Settings settings, ILogger<ElasticOrganisationOwners> logger) : IOrganisationOwners
{
    private readonly ElasticsearchClient _client = WorkerGrpc.CreateElasticClient(settings);

    public async Task<bool> OwnsAsync(string personId, string organisationId)
    {
        try
        {
            var response = await _client.GetAsync<PlatformDoc>($"{organisationId}:{organisationId}", g => g.Index(settings.PlatformElasticSearchIndex));
            return Owns(response.Found ? response.Source : null, personId, organisationId);
        }
        catch (Exception ex)
        {
            logger.LogError("Hub ownership read failed for an organisation's group: {Error}", ex.GetBaseException().Message);
            return false;
        }
    }

    /// <summary>Whether the document is that organisation's account, open, owned by the person.</summary>
    public static bool Owns(PlatformDoc? account, string personId, string organisationId) =>
        account is { DocType: DocTypes.Account, Kind: "organisation", ClosedAt: null }
        && string.Equals(account.Id, organisationId, StringComparison.Ordinal)
        && string.Equals(account.OwnerId, personId, StringComparison.Ordinal);
}

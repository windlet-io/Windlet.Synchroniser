using Elastic.Clients.Elasticsearch;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Hubs;

/// <summary>Whether a person is in a workspace: the hub lets a member listen to the workspace's group.</summary>
public interface IWorkspaceMembers
{
    /// <summary>True when <paramref name="workspaceId"/>'s partition holds the Member document of <paramref name="personId"/>. Fails closed.</summary>
    Task<bool> IsMemberAsync(string personId, string workspaceId);
}

/// <summary>
/// One GET by id of the Member document in the one index (`{workspace}:member:{person}`), which the projector writes on a join and
/// deletes on a removal, a departure or a close: the same read the API's gates make, so the hub and the API agree on who is in.
/// </summary>
public sealed class ElasticWorkspaceMembers(Settings settings, ILogger<ElasticWorkspaceMembers> logger) : IWorkspaceMembers
{
    private readonly ElasticsearchClient _client = WorkerGrpc.CreateElasticClient(settings);

    public async Task<bool> IsMemberAsync(string personId, string workspaceId)
    {
        try
        {
            var response = await _client.GetAsync<PlatformDoc>($"{workspaceId}:member:{personId}", g => g.Index(settings.PlatformElasticSearchIndex));
            return Holds(response.Found ? response.Source : null, personId, workspaceId);
        }
        catch (Exception ex)
        {
            logger.LogError("Hub membership read failed for a workspace's group: {Error}", ex.GetBaseException().Message);
            return false;
        }
    }

    /// <summary>Whether the document is that person's membership of that workspace.</summary>
    public static bool Holds(PlatformDoc? member, string personId, string workspaceId) =>
        member is { DocType: DocTypes.Member }
        && string.Equals(member.WorkspaceId, workspaceId, StringComparison.Ordinal)
        && string.Equals(member.MemberId, personId, StringComparison.Ordinal);
}

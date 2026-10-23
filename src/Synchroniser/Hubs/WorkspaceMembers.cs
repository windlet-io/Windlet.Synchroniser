using Contracts;
using Elastic.Clients.Elasticsearch;
using Synchroniser.Platform.Model;

namespace Synchroniser.Hubs;

/// <summary>Whether a person is in a shared workspace (Synion.Docs#94): the hub lets a member listen to the workspace's group.</summary>
public interface IWorkspaceMembers
{
    /// <summary>True when <paramref name="workspaceId"/>'s partition holds the Member document of <paramref name="personId"/>. Fails closed.</summary>
    Task<bool> IsMemberAsync(string personId, string workspaceId);
}

/// <summary>
/// One GET by id on the workspace's partition (member:{personId}), the document the projector writes on a join and deletes on a
/// removal, a departure or a close — the same read the API's gates make, so the hub and the API agree on who is in.
/// </summary>
public sealed class ElasticWorkspaceMembers(Settings settings, ILogger<ElasticWorkspaceMembers> logger) : IWorkspaceMembers
{
    private readonly ElasticsearchClient _client = WorkerGrpc.CreateElasticClient(settings);

    public async Task<bool> IsMemberAsync(string personId, string workspaceId)
    {
        try
        {
            var response = await _client.GetAsync<PlatformDoc>($"member:{personId}", g => g.Index($"{workspaceId}-{settings.PlatformElasticSearchIndex}"));
            return response.Found && response.Source is { DocType: DocTypes.Member } doc
                   && string.Equals(doc.WorkspaceId, workspaceId, StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Hub membership read failed for a workspace group: {Error}", ex.GetBaseException().Message);
            return false;
        }
    }
}

using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;

namespace Windlet.Synchroniser.Hubs;

/// <summary>
/// The live channel for the Windlet UI's pages: /synchub, JoinTenantGroup, LeaveTenantGroup; the projection pushes one named message per change
/// to the account's group (the lowercase account id), right after the document landed. A connection joins ONLY the group of an
/// account its person may see: their own (the Hanko session's subject IS the account id), or a workspace they are a member of (the
/// workspace's Member document names them). Anyone else joins nothing, whatever id they send.
/// </summary>
public class WindletHub(ILogger<WindletHub> logger, IWorkspaceMembers members, HubConnections connections) : Hub
{
    public override async Task OnConnectedAsync()
    {
        connections.Opened(Context.ConnectionId, Person(Context.User));
        logger.LogInformation("Hub connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Closed(Context.ConnectionId);
        logger.LogInformation("Hub disconnected: {ConnectionId}{Reason}", Context.ConnectionId, exception is null ? "" : $" ({exception.Message})");
        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinTenantGroup(string tenantId)
    {
        if (OwnGroup(Context.User, tenantId) is { } own)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, own);
            logger.LogInformation("Hub join: {ConnectionId} -> its own account's group", Context.ConnectionId);
            return;
        }
        if (await WorkspaceGroupAsync(Context.User, tenantId, members) is { } workspace)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, workspace);
            logger.LogInformation("Hub join: {ConnectionId} -> a workspace's group its person is a member of", Context.ConnectionId);
            return;
        }
        logger.LogError("Hub join refused: {ConnectionId} is neither signed in as that account nor a member of it", Context.ConnectionId);
    }

    public async Task LeaveTenantGroup(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, tenantId.Trim().ToLowerInvariant());
    }

    /// <summary>The group a connection may join for <paramref name="tenantId"/>: that account's, when the session belongs to it.</summary>
    public static string? OwnGroup(ClaimsPrincipal? user, string? tenantId)
    {
        var asked = Id(tenantId);
        var own = Person(user);
        return asked is null || own is null || !string.Equals(asked, own, StringComparison.Ordinal) ? null : asked;
    }

    /// <summary>The group a connection may join for a workspace: the workspace's, when the session's person is a member of it.</summary>
    public static async Task<string?> WorkspaceGroupAsync(ClaimsPrincipal? user, string? tenantId, IWorkspaceMembers members)
    {
        var asked = Id(tenantId);
        var person = Person(user);
        if (asked is null || person is null) return null;
        return await members.IsMemberAsync(person, asked) ? asked : null;
    }

    private static string? Person(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true ? Id(user.FindFirst("sub")?.Value) : null;

    // An account id is letters, digits and dashes (a Hanko user id, a workspace's UUID): anything else names no group.
    private static string? Id(string? value)
    {
        var id = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? null : id;
    }
}

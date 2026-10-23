using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;

namespace Synchroniser.Hubs;

/// <summary>
/// The Synion UI's live channel (synionHub.ts): /synchub, JoinTenantGroup, LeaveTenantGroup; the projections push one
/// named message per change to the tenant's group. Group = the lowercase tenant id.
/// A connection joins ONLY its own account's group (2026-09-25): until then anyone who knew a tenant id (every share link
/// carries one) could listen to that account's activity, unauthenticated. The session is the person's Hanko JWT, read at
/// the handshake (HankoSession); its subject IS the tenant id.
/// Since 2026-10-14 (Synion.Docs#94) a person also joins the group of a shared workspace they are a MEMBER of: the same Member
/// document the API's gates read; a removal takes their open connections out of the group at once (HubConnections).
/// </summary>
public class SynionHub(ILogger<SynionHub> logger, IWorkspaceMembers members, HubConnections connections, PresenceLeases presence, Services.IChangeStream? changes = null) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var user = Context.User;
        var person = user?.Identity?.IsAuthenticated == true ? user.FindFirst("sub")?.Value : null;
        connections.Opened(Context, person, agent: user?.FindFirst("AuthType")?.Value == AgentKeyHandler.SchemeName);
        logger.LogInformation("Hub connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Closed(Context.ConnectionId);
        if (presence.Hide(Context.ConnectionId) is { } left) await PresenceLeases.TellAsync(Clients, left, changes);
        logger.LogInformation("Hub disconnected: {ConnectionId}{Reason}", Context.ConnectionId, exception is null ? "" : $" ({exception.Message})");
        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinTenantGroup(string tenantId)
    {
        if (OwnGroup(Context.User, tenantId) is { } own)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, own);
            logger.LogInformation("Hub join: {ConnectionId} -> its own tenant group", Context.ConnectionId);
            return;
        }
        if (await WorkspaceGroupAsync(Context.User, tenantId, members) is { } workspace)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, workspace);
            logger.LogInformation("Hub join: {ConnectionId} -> a workspace group it is a member of", Context.ConnectionId);
            return;
        }
        logger.LogWarning("Hub join refused: {ConnectionId} is neither signed in as that account nor a member of it", Context.ConnectionId);
    }

    /// <summary>The group a connection may join for a shared workspace: the workspace's, when the session's person is a member of it.</summary>
    public static async Task<string?> WorkspaceGroupAsync(ClaimsPrincipal? user, string? tenantId, IWorkspaceMembers members)
    {
        var asked = tenantId?.Trim().ToLowerInvariant();
        var person = user?.Identity?.IsAuthenticated == true ? user.FindFirst("sub")?.Value?.Trim().ToLowerInvariant() : null;
        if (string.IsNullOrEmpty(asked) || asked.Length > 64 || string.IsNullOrEmpty(person)) return null;
        if (!asked.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return null;
        return await members.IsMemberAsync(person, asked) ? asked : null;
    }

    /// <summary>The group a connection may join for <paramref name="tenantId"/>: that tenant's, when the session belongs to it.</summary>
    public static string? OwnGroup(ClaimsPrincipal? user, string? tenantId)
    {
        var asked = tenantId?.Trim().ToLowerInvariant();
        var own = user?.Identity?.IsAuthenticated == true ? user.FindFirst("sub")?.Value?.Trim().ToLowerInvariant() : null;
        return string.IsNullOrEmpty(asked) || asked.Length > 64 || string.IsNullOrEmpty(own) || !string.Equals(asked, own, StringComparison.Ordinal) ? null : asked;
    }

    /// <summary>
    /// The page shows this view of the account (Synion.Docs#99) — again every 20 seconds as its heartbeat. Only on an account the
    /// connection may join (its own, or a workspace its person is in); the account's people are told when someone arrives or moves.
    /// </summary>
    public async Task ShowView(string tenantId, string? projectId, string? productionId, string? tab)
    {
        var person = Context.User?.Identity?.IsAuthenticated == true ? Context.User.FindFirst("sub")?.Value?.Trim().ToLowerInvariant() : null;
        if (string.IsNullOrEmpty(person)) return;
        var (project, production, view, wrong) = PresenceLeases.View(projectId, productionId, tab);
        if (wrong is not null) throw new HubException($"ShowView: {wrong} is not one: {PresenceLeases.Accepts(wrong)}.");
        var account = OwnGroup(Context.User, tenantId) ?? await WorkspaceGroupAsync(Context.User, tenantId, members);
        if (account is null) return;
        var kind = Context.User?.FindFirst("AuthType")?.Value == AgentKeyHandler.SchemeName ? PresenceLeases.Agent : PresenceLeases.Page;
        var (changed, before) = presence.Show(Context.ConnectionId, person, kind, account, project, production, view);
        if (!changed) return;
        if (before is not null && PresenceLeases.Elsewhere(before, account, project, production)) await PresenceLeases.TellAsync(Clients, before, changes);
        await PresenceLeases.TellAsync(Clients, new PresenceLease(Context.ConnectionId, person, kind, account, project, production, null, default, default), changes);
    }

    /// <summary>The page left its view (it moved off the account, or closes).</summary>
    public async Task HideView()
    {
        if (presence.Hide(Context.ConnectionId) is { } left) await PresenceLeases.TellAsync(Clients, left, changes);
    }

    public async Task LeaveTenantGroup(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, tenantId.Trim().ToLowerInvariant());
    }
}

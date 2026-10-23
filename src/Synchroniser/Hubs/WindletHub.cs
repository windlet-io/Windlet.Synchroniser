using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;

namespace Windlet.Synchroniser.Hubs;

/// <summary>
/// The live channel for the Windlet UI's pages: /synchub, JoinTenantGroup, LeaveTenantGroup; the projection pushes one named message per change
/// to the account's group (the lowercase account id), right after the document landed. A connection joins ONLY the group of an
/// account its person may see: their own (the Hanko session's subject IS the account id), or an organisation they own (the
/// organisation's Account document names them its owner). Anyone else joins nothing, whatever id they send.
/// </summary>
public class WindletHub(ILogger<WindletHub> logger, IOrganisationOwners owners) : Hub
{
    public override async Task OnConnectedAsync()
    {
        logger.LogInformation("Hub connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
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
        if (await OrganisationGroupAsync(Context.User, tenantId, owners) is { } organisation)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, organisation);
            logger.LogInformation("Hub join: {ConnectionId} -> an organisation's group its person owns", Context.ConnectionId);
            return;
        }
        logger.LogError("Hub join refused: {ConnectionId} is neither signed in as that account nor its organisation's owner", Context.ConnectionId);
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

    /// <summary>The group a connection may join for an organisation: the organisation's, when the session's person owns it.</summary>
    public static async Task<string?> OrganisationGroupAsync(ClaimsPrincipal? user, string? tenantId, IOrganisationOwners owners)
    {
        var asked = Id(tenantId);
        var person = Person(user);
        if (asked is null || person is null) return null;
        return await owners.OwnsAsync(person, asked) ? asked : null;
    }

    private static string? Person(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true ? Id(user.FindFirst("sub")?.Value) : null;

    // An account id is letters, digits and dashes (a Hanko user id, an organisation's UUID): anything else names no group.
    private static string? Id(string? value)
    {
        var id = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? null : id;
    }
}

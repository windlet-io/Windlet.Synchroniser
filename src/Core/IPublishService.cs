namespace Core;

public interface IPublishService : IConnectionStatus
{
    void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted);
    void PublishToAll(object msg, bool liveProcessingStarted);
    /// <summary>The person's open connections leave a group (a member removed, departed, or the workspace closed): a group is joined once, so the right to listen ends here.
    /// Their places on its views end with it; <paramref name="tellPresence"/> false when the whole group goes (a close), where telling
    /// those still in it, one person at a time, is noise.</summary>
    void RemoveFromGroup(string personId, string group, bool liveProcessingStarted, bool tellPresence = true);
    /// <summary>The connections an agent's key opened for this account end (the key revoked or replaced, the account closed).</summary>
    void EndAgentConnections(string accountId, bool liveProcessingStarted);
}

// ── What the Synion UI is told, on the tenant's SignalR group, right after a projection landed ──
// The class name is the SignalR method (SignalR camelCases the properties on the wire: tenantId, projectId, event,
// applies). Every message is ids + the event name + when: never the event's data — the page re-reads the API, under
// the API's access rules. Never a registration id (the device code is a secret).

public abstract class ChangeMessage
{
    public string TenantId { get; set; } = string.Empty;
    /// <summary>The stream the change is of (Synion.Docs#100): the correlationId a BEST command was answered with, so an agent
    /// listening on the events stream knows its own command's outcome. Taken when the message is made, inside the event's handler,
    /// from <see cref="TellContext"/>, which the dispatch leaves empty on a stream keyed by a secret. Pages ignore it.</summary>
    public string? CorrelationId { get; }

    protected ChangeMessage() => CorrelationId = TellContext.CorrelationId;
    public string Event { get; set; } = string.Empty;
    public DateTime Applies { get; set; }
}

/// <summary>The project itself changed: started, archived, a composition element chosen, an upload declared or landed.</summary>
public class ProjectChanged : ChangeMessage
{
    public string ProjectId { get; set; } = string.Empty;
    public string? AssetId { get; set; }
}

/// <summary>A production changed: started, a composition element chosen; the render made of it moved.</summary>
public class ProductionChanged : ChangeMessage
{
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    public string? AssetId { get; set; }
}

/// <summary>An asset moved: a capture recorded, a render finished, a scene voiced, an upload accepted.</summary>
public class AssetChanged : ChangeMessage
{
    public string? ProjectId { get; set; }
    /// <summary>Renders: the production the render is of.</summary>
    public string? ProductionId { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? NarrationId { get; set; }
}

public class ScriptChanged : ChangeMessage
{
    public string? ProjectId { get; set; }
    public string ScriptId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

/// <summary>A look of a platform's own moved: asked for, written and proved, or refused (design-look, 2026-09-12).</summary>
public class LookChanged : ChangeMessage
{
    public string? ProjectId { get; set; }
    public string LookId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

public class SessionChanged : ChangeMessage
{
    public string? ProjectId { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

/// <summary>The account read model changed (onboarded, a key issued or revoked).</summary>
public class TenantProfileChanged : ChangeMessage
{
}

/// <summary>
/// A shared workspace's people moved (2026-10-14, Synion.Docs#94): told to the workspace's group (its members page re-reads) and to the
/// person it concerns (their list of workspaces re-reads). Never the invited email: the page re-reads under the API's rules.
/// </summary>
public class WorkspaceChanged : ChangeMessage
{
    public string WorkspaceId { get; set; } = string.Empty;
}

/// <summary>A change a person made was written to the account's history (Synion.Docs#98): its History re-reads.</summary>
public class ChangeRecorded : ChangeMessage
{
    public string? ProjectId { get; set; }
    public string? ProductionId { get; set; }
}

/// <summary>A publication of a render to a video host moved (requested, published, failed). The render's row and the publication list re-read.</summary>
public class PublicationChanged : ChangeMessage
{
    public string? ProjectId { get; set; }
    public string? ProductionId { get; set; }
    public string? AssetId { get; set; }
    public string PublicationId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

/// <summary>
/// A share link of a project was opened or cut (2026-09-15). Ids and a status: the share id is not the secret (the guest
/// token is, and it is minted by the Api at read time); the owner's label stays behind the Api. The project page re-reads
/// its share list; a guest page that hears "revoked" for its share can stop trying.
/// </summary>
public class ShareChanged : ChangeMessage
{
    public string ProjectId { get; set; } = string.Empty;
    public string ShareId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

/// <summary>An agent's registration on this account moved (approved, denied, claimed). Carries no registration id, not even as its
/// correlation id: a registration's stream IS its device code (<see cref="TellContext.SecretKeyed"/>).</summary>
public class RegistrationChanged : ChangeMessage
{
    public string Status { get; set; } = string.Empty;
}

/// <summary>
/// A message landed on this account's support thread — theirs or ours (2026-09-11). Ids and the author only:
/// the words are DATA and stay behind the API, which serves them to the account itself and to the platform.
/// The drawer re-reads the thread when this arrives; the header's unread dot lights on author "support".
/// </summary>
public class SupportMessageChanged : ChangeMessage
{
    public string MessageId { get; set; } = string.Empty;
    /// <summary>"user" (they wrote) or "support" (we answered).</summary>
    public string Author { get; set; } = string.Empty;
}

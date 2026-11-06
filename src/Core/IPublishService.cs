namespace Windlet.Synchroniser.Core;

/// <summary>Tells an account's open pages that something they show changed, right after the projection landed. Nothing is told while catching up.</summary>
public interface IPublishService
{
    void PublishToTenant(string tenantId, object msg, bool liveProcessingStarted);

    /// <summary>Takes a person's open connections out of a group: what ended their right to listen reaches the connections already open.</summary>
    void RemoveFromGroup(string personId, string group, bool liveProcessingStarted);
}

// ── What the Windlet UI is told, on the account's SignalR group (/synchub), right after a projection landed ──
// The class name is the SignalR method (SignalR camelCases the properties on the wire: tenantId, event, applies). Every message
// is ids + the event name + when: never the event's data, the page re-reads the API under the API's rules. Never a
// registration's id (a device code), a user code, a key's hash, an email or a message's words.

public abstract class ChangeMessage
{
    public string TenantId { get; set; } = string.Empty;
    public string Event { get; set; } = string.Empty;
    public DateTime Applies { get; set; }
}

/// <summary>
/// The account changed: onboarded, its billing identity set, a key issued or revoked, a setting (never a <c>price.</c> one) or a
/// model provider key set or cleared, its cash moved, handed over, closed, forgotten. Told on its change stream too (spec#246),
/// but for its cash, whose own facts (CashGranted and the rest) are told there instead.
/// </summary>
public class AccountChanged : ChangeMessage
{
}

/// <summary>
/// A workspace's people moved: told to the workspace's group (its members page re-reads), to the person it concerns (their list of
/// workspaces re-reads) and to the accounts an invitation is for. Never the invited email: the page re-reads under the API's rules.
/// Told on their change streams too (spec#246).
/// </summary>
public class WorkspaceChanged : ChangeMessage
{
    public string WorkspaceId { get; set; } = string.Empty;
}

/// <summary>An agent's registration on this account moved (approved, denied, claimed). Carries no registration id: its id is its device code.</summary>
public class RegistrationChanged : ChangeMessage
{
    public string Status { get; set; } = string.Empty;
}

/// <summary>A message landed on the account's support thread: theirs ("user") or ours ("support"). Ids and the author only: the words stay behind the API.</summary>
public class SupportMessageChanged : ChangeMessage
{
    public string MessageId { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
}

/// <summary>One of the account's orders moved (queued, placed, a fact of its node, ended). The page re-reads get-orders or get-workloads; a node's operator, get-node.</summary>
public class OrderChanged : ChangeMessage
{
    public string OrderId { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
}

/// <summary>
/// One of the account's nodes changed (registered, its key replaced or revoked, onboarding started, onboarded, opened, closed,
/// retired, up or lost). The page re-reads get-nodes. By name:
/// the node's id is the platform's. Told on its change stream too (spec#246), as <c>NodeChanged</c> but for its state, which is
/// <c>NodeStateChanged</c> there.
/// </summary>
public class NodeChanged : ChangeMessage
{
    public string Node { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
}

/// <summary>An object of the account's storage was stored or deleted. The page re-reads get-storage.</summary>
public class StorageChanged : ChangeMessage
{
}

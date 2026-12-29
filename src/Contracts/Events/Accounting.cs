namespace Windlet.Synchroniser.Contracts.Events.Accounting;

// POCO copies of Windlet.Accounting's events (src/Domain/Events), as Evento writes them: PascalCase data, the stream's
// $correlationId, the command's $applies and the account's tenant-id in the metadata. A contract carries only what a
// projection reads; an event's time is its own when it has one, else $applies.

// ── ManagingAccount (stream <category>-ManagingAccount-{account id}; the category must start with Windlet to be read, README) ──

/// <summary>A person's account opened, keyed by their sign-in's subject.</summary>
public class IndividualOnboardedV1
{
    public string? Email { get; set; }
    public DateTime OnboardedAt { get; set; }
}

/// <summary>A workspace's account opened, keyed by the id the platform minted, with its name and its owner.</summary>
public class WorkspaceOnboardedV1
{
    public string Name { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>The legal entity the account's invoices name, set or changed, whole.</summary>
public class BillingIdentitySetV1
{
    public string LegalName { get; set; } = string.Empty;
    public string? RegistrationNumber { get; set; }
    public List<string> AddressLines { get; set; } = [];
    public string Country { get; set; } = string.Empty;
    public string BillingEmail { get; set; } = string.Empty;
    public string? PostalCode { get; set; }
    public string? State { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>History: the account's one key, its hash only, replacing the last. Nothing raises it since <see cref="ApiKeyGeneratedV2"/>; the key it left reads as the account's <c>default</c>.</summary>
public class ApiKeyGeneratedV1
{
    public string Hash { get; set; } = string.Empty;
    public string? KeyLabel { get; set; }
}

/// <summary>History: the account's one key revoked, the one the V1 left.</summary>
public class ApiKeyRevokedV1
{
    public DateTime RevokedAt { get; set; }
}

/// <summary>A key added beside those the account holds, its hash only: minted on the account page or claimed by an approved agent.</summary>
public class ApiKeyGeneratedV2
{
    public string KeyId { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
    public string? KeyLabel { get; set; }
}

/// <summary>One of the account's keys is revoked, <c>default</c> being the one a V1 left; the others stand.</summary>
public class ApiKeyRevokedV2
{
    public string KeyId { get; set; } = string.Empty;
    public DateTime RevokedAt { get; set; }
}

/// <summary>Closed for good: the key goes with it.</summary>
public class AccountClosedV1
{
    public string? Reason { get; set; }
    public DateTime ClosedAt { get; set; }
}

// ── Collaborating (stream <category>-Collaborating-{workspace id}): a workspace's people; every event's tenant-id is the workspace ──

/// <summary>A workspace's people begin: its owner is the person who created it.</summary>
public class WorkspaceCreatedV1
{
    public string Name { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string? OwnerEmail { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A member invited a person by email; the invitation waits until ExpiresAt, in the role they would join with.</summary>
public class MemberInvitedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string WorkspaceName { get; set; } = string.Empty;
    public string InvitedBy { get; set; } = string.Empty;
    public string? InvitedByEmail { get; set; }
    public string? Role { get; set; }
    public DateTime InvitedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>The invited person accepted and is a member.</summary>
public class MemberJoinedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string MemberId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Role { get; set; }
    public DateTime JoinedAt { get; set; }
}

/// <summary>The workspace is entered through this directory from then on (Windlet.Ui#41).</summary>
public class DirectoryConnectedV1
{
    public string Provider { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string ConnectedBy { get; set; } = string.Empty;
    public DateTime ConnectedAt { get; set; }
}

/// <summary>The workspace is entered through no directory any more.</summary>
public class DirectoryDisconnectedV1
{
    public string Provider { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string DisconnectedBy { get; set; } = string.Empty;
    public DateTime DisconnectedAt { get; set; }
}

/// <summary>This person of the workspace signs in as this identity of its directory.</summary>
public class MemberIdentityLinkedV1
{
    public string MemberId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public DateTime LinkedAt { get; set; }
}

/// <summary>Someone of the workspace's directory signed in and is a member, with no invitation.</summary>
public class MemberAdmittedV1
{
    public string MemberId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Role { get; set; }
    public DateTime AdmittedAt { get; set; }
}

/// <summary>The invited person said no.</summary>
public class InvitationDeclinedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public DateTime DeclinedAt { get; set; }
}

/// <summary>A member withdrew an invitation that was still waiting.</summary>
public class InvitationCancelledV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string CancelledBy { get; set; } = string.Empty;
    public DateTime CancelledAt { get; set; }
}

/// <summary>The owner took a member out.</summary>
public class MemberRemovedV1
{
    public string MemberId { get; set; } = string.Empty;
    public string RemovedBy { get; set; } = string.Empty;
    public DateTime RemovedAt { get; set; }
}

/// <summary>A member left on their own word.</summary>
public class MemberLeftV1
{
    public string MemberId { get; set; } = string.Empty;
    public DateTime LeftAt { get; set; }
}

/// <summary>The workspace closed for good; nobody works in it any more.</summary>
public class WorkspaceClosedV1
{
    public string ClosedBy { get; set; } = string.Empty;
    public DateTime ClosedAt { get; set; }
}

/// <summary>The owner handed the workspace to a member.</summary>
public class WorkspaceHandedOverV1
{
    public string FromOwnerId { get; set; } = string.Empty;
    public string ToOwnerId { get; set; } = string.Empty;
    public DateTime HandedOverAt { get; set; }
}

/// <summary>The owner set a member's role.</summary>
public class MemberRoleSetV1
{
    public string MemberId { get; set; } = string.Empty;
    public string RoleId { get; set; } = string.Empty;
    public string PreviousRoleId { get; set; } = string.Empty;
    public string SetBy { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>The mail provider accepted the invitation's email for delivery.</summary>
public class InvitationEmailedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public DateTime EmailedAt { get; set; }
}

/// <summary>The mail provider refused the invitation's email for good; Reason is its status only, never its text.</summary>
public class InvitationEmailRejectedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime RejectedAt { get; set; }
}

/// <summary>The person wrote to support: one message on the account's thread.</summary>
public class FeedbackSubmittedV1
{
    public string FeedbackId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Page { get; set; }
    public string? Email { get; set; }
}

/// <summary>The person wrote to support, with what their client could see of that moment. Who sent it is the metadata's sender.</summary>
public class FeedbackSubmittedV2
{
    public string FeedbackId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Page { get; set; }
    public Dictionary<string, string>? Context { get; set; }
    public List<string>? Trail { get; set; }
}

/// <summary>An administrator answered on the thread, who is the metadata's sender.</summary>
public class SupportReplyPostedV3
{
    public string ReplyId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

/// <summary>The mail provider accepted an answer's email.</summary>
public class SupportReplyEmailedV1
{
    public string ReplyId { get; set; } = string.Empty;
}

/// <summary>An answer's email cannot go, for good.</summary>
public class SupportReplyEmailRejectedV1
{
    public string ReplyId { get; set; } = string.Empty;
}

/// <summary>The platform answered on the thread.</summary>
public class SupportReplyPostedV1
{
    public string ReplyId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? AuthorEmail { get; set; }
    public string? Email { get; set; }
}

/// <summary>An administrator answered on the thread, by name.</summary>
public class SupportReplyPostedV2
{
    public string ReplyId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? AuthorId { get; set; }
    public string? AuthorEmail { get; set; }
    public string? Email { get; set; }
}

// ── Registering (stream <category>-Registering-{registration id}: the device code, a secret) ──

/// <summary>An agent's self-onboarding started: pending, with the code the person will type. Never a key.</summary>
public class RegistrationRequestedV1
{
    public string AgentLabel { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string UserCode { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public string? Connection { get; set; }
    public string? CredentialLifetime { get; set; }
}

public class RegistrationApprovedV1
{
    public string TenantId { get; set; } = string.Empty;
    public DateTime ApprovedAt { get; set; }
}

public class RegistrationDeniedV1
{
    public string TenantId { get; set; } = string.Empty;
    public DateTime DeniedAt { get; set; }
}

/// <summary>Exchanged for a key, once. The hash is on the account's stream (ApiKeyGeneratedV1), never here.</summary>
public class RegistrationClaimedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string? KeyLabel { get; set; }
    public DateTime ClaimedAt { get; set; }
}

// ── AdminRegistering (the registration id) and Administering (the administrator's id) ──

public class AdminRegistrationRequestedV1
{
    public string AgentLabel { get; set; } = string.Empty;
    public string UserCode { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public class AdminRegistrationApprovedV1
{
    public string AdminId { get; set; } = string.Empty;
    public string? AdminEmail { get; set; }
    public DateTime ApprovedAt { get; set; }
}

public class AdminRegistrationDeniedV1
{
    public string AdminId { get; set; } = string.Empty;
    public DateTime DeniedAt { get; set; }
}

public class AdminRegistrationClaimedV1
{
    public string AdminId { get; set; } = string.Empty;
    public string? KeyLabel { get; set; }
    public DateTime ClaimedAt { get; set; }
}

/// <summary>An administrator holds a key: its hash, never the key. One key per administrator.</summary>
public class AdminKeyIssuedV1
{
    public string Hash { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string? Email { get; set; }
    public DateTime IssuedAt { get; set; }
}

public class AdminKeyRevokedV1
{
    public DateTime RevokedAt { get; set; }
}

/// <summary>A platform setting holds a new value (ConfiguringPlatform, the platform's stream; Windlet.Ui#47); who set it is the metadata's sender (Windlet.Ui#48).</summary>
public class PlatformSettingSetV1
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>An administrator gave an account cash (Funding, the tenant's stream; Windlet.Ui#96), in whole millionths of the menu's currency; who gave it is the metadata's sender (Windlet.Ui#48).</summary>
public class CashGrantedV1
{
    public string GrantId { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string? Reason { get; set; }
    public DateTime At { get; set; }
}

/// <summary>An account bought cash and the provider confirmed the payment (Funding; Windlet.Ui#96): its amount before tax in whole millionths, and the provider's references.</summary>
public class CashBoughtV1
{
    public string PaymentRef { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string CustomerRef { get; set; } = string.Empty;
    public string? InvoiceRef { get; set; }
    public string BoughtBy { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>Cash the provider says left an account (Funding; Windlet.Ui#96), a refund or a dispute's withdrawal, under its own Ref, in whole millionths before tax.</summary>
public class CashTakenBackV1
{
    public string Ref { get; set; } = string.Empty;
    public string PaymentRef { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string? Reason { get; set; }
    public DateTime At { get; set; }
}

/// <summary>Cash taken back that came back (Funding; Windlet.Ui#96), a dispute won or a refund that failed, under the Ref it was taken back by.</summary>
public class CashRestoredV1
{
    public string Ref { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string? Reason { get; set; }
    public DateTime At { get; set; }
}

/// <summary>
/// Cash the platform drew from an account for what it used (Funding; Windlet.Ui#96), raised by the funding process manager: Ref is what it
/// was drawn for (the order's id when Kind is "compute", the only kind for now), Amount positive in whole millionths of the currency,
/// which it takes away and can leave below zero.
/// </summary>
public class CashDrawnV1
{
    public string Ref { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>One of the account's own settings holds a new value (ManagingAccount, the account's stream; Windlet.Ui#47 decision 9); who set it is the metadata's sender (Windlet.Ui#48).</summary>
public class TenantSettingSetV1
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>The account holds its own key for a model provider from here (ManagingAccount, the account's stream): encrypted, with its last four characters.</summary>
public class ModelProviderKeySetV1
{
    public string Provider { get; set; } = string.Empty;
    public string KeyCiphertext { get; set; } = string.Empty;
    public string KeyHint { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>The account's own key for a model provider is dropped.</summary>
public class ModelProviderKeyClearedV1
{
    public string Provider { get; set; } = string.Empty;
    public DateTime ClearedAt { get; set; }
}

/// <summary>The account holds a training template of its own under this name from here (ManagingAccount, the account's stream; windlet-io/Windlet.Ui#24): the template as one JSON object, replacing one saved under the name before.</summary>
public class TemplateSavedV1
{
    public string Name { get; set; } = string.Empty;
    public string Template { get; set; } = string.Empty;
    public DateTime SavedAt { get; set; }
}

/// <summary>The account holds no training template of its own under this name from here.</summary>
public class TemplateRemovedV1
{
    public string Name { get; set; } = string.Empty;
    public DateTime RemovedAt { get; set; }
}

/// <summary>An object of the account's storage is stored: its key, its size, and what it replaced.</summary>
public class ObjectStoredV1
{
    public string Key { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public long ReplacedBytes { get; set; }
    public string Upload { get; set; } = string.Empty;
    public DateTime StoredAt { get; set; }
}

/// <summary>One object's own value of how long it is kept (Windlet.Ui#248): Days from its store (0 until deleted) or Until a moment; neither gives it back to the account's.</summary>
public class ObjectKeepSetV1
{
    public string Key { get; set; } = string.Empty;
    public int? Days { get; set; }
    public DateTime? Until { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>One tag added to a model, a folder of the account's storage (Windlet.Ui#276), for the order or upload its Anchor names.</summary>
public class ModelTagAddedV1
{
    public string Model { get; set; } = string.Empty;
    public string Anchor { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public DateTime AddedAt { get; set; }
}

/// <summary>One tag taken off a model (Windlet.Ui#276).</summary>
public class ModelTagRemovedV1
{
    public string Model { get; set; } = string.Empty;
    public string Anchor { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public DateTime RemovedAt { get; set; }
}

/// <summary>A person's name for a model (Windlet.Ui#276); Name null gives it back the name made for it.</summary>
public class ModelNameSetV1
{
    public string Model { get; set; } = string.Empty;
    public string Anchor { get; set; } = string.Empty;
    public string? Name { get; set; }
    public DateTime SetAt { get; set; }
}

public class ObjectDeletedV1
{
    public string Key { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public DateTime DeletedAt { get; set; }
}

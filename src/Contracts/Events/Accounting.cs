// Synion.Accounting's events: aggregate ManagingIndividual (stream key = the tenant id) and Registering (stream key =
// the registration id = the device code, which never leaves the read model's own index).
namespace Contracts.Events.Accounting;

public class IndividualOnboardedV1
{
    public string Email { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    public DateTime LicenseExpiration { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string BillingInterval { get; set; } = string.Empty;
    public List<string> Features { get; set; } = [];
    public DateTime BillingStart { get; set; }
}

public class ApiKeyGeneratedV1
{
    public string Hash { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public DateTime GeneratedAt { get; set; }
}

/// <summary>The account is closed: the projector drops it from the admin list, closes its projects and makes every file it holds due for removal at once.</summary>
public class AccountClosedV1
{
    public string? Reason { get; set; }
    public DateTime ClosedAt { get; set; }
}

public class ApiKeyRevokedV1
{
    public DateTime RevokedAt { get; set; }
}

/// <summary>The tenant's YouTube channel, connected by the Api after the human's consent; the refresh token AES-256-GCM encrypted under ENCRYPTION_KEY (2026-09-10).</summary>
public class YouTubeConnectedV1
{
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelTitle { get; set; } = string.Empty;
    public string TokenCiphertext { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public DateTime ConnectedAt { get; set; }
}

public class YouTubeDisconnectedV1
{
    public DateTime DisconnectedAt { get; set; }
}

public class YouTubeDefaultsSetV1
{
    public string Privacy { get; set; } = "private";
    public string CategoryId { get; set; } = "28";
    public DateTime SetAt { get; set; }
}

/// <summary>The account's own key for one model provider (2026-09-13), AES-256-GCM under ENCRYPTION_KEY; the hint is its last four characters.</summary>
public class ModelProviderKeySetV1
{
    public string Provider { get; set; } = string.Empty;
    public string KeyCiphertext { get; set; } = string.Empty;
    public string KeyHint { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

public class ModelProviderKeyClearedV1
{
    public string Provider { get; set; } = string.Empty;
    public DateTime ClearedAt { get; set; }
}

/// <summary>
/// The account's OWN key refused for what it is (Sudio.Docs#1, 2026-10-15), raised by the component whose call it was (the ScreenWriter,
/// the Designer, the Generator's transcripts) beside that work's failure: invalid, out of credit, or unreadable there. One fact, one name,
/// in each of their streams; folded onto the key's state on the account, as a refused voice or drawing is.
/// </summary>
public class ModelProviderKeyRefusedV1
{
    public string Provider { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime RefusedAt { get; set; }
}

/// <summary>The account's own value for one setting of a feature (2026-10-04), as text (`storyboards` `maxPanels` → `60`). The catalogue and the bounds are the edge's.</summary>
public class FeatureSettingSetV1
{
    public string Feature { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>The setting goes back to the feature's default.</summary>
public class FeatureSettingClearedV1
{
    public string Feature { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime ClearedAt { get; set; }
}

public class RegistrationRequestedV1
{
    public string AgentLabel { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string UserCode { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public class RegistrationApprovedV1
{
    public string TenantId { get; set; } = string.Empty;
    public DateTime ApprovedAt { get; set; }
}

public class RegistrationDeniedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTime DeniedAt { get; set; }
}

public class RegistrationClaimedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string KeyLabel { get; set; } = string.Empty;
    public DateTime ClaimedAt { get; set; }
}

// An administrator's agent (Synion.Docs#93, slice 3): aggregate AdminRegistering (stream key = the registration id) and
// Administering (stream key = the administrator's id, the admin Hanko project's). Both live in the platform partition.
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
    public string? Reason { get; set; }
    public DateTime DeniedAt { get; set; }
}

public class AdminRegistrationClaimedV1
{
    public string AdminId { get; set; } = string.Empty;
    public string KeyLabel { get; set; } = string.Empty;
    public DateTime ClaimedAt { get; set; }
}

public class AdminKeyIssuedV1
{
    public string Hash { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Email { get; set; }
    public DateTime IssuedAt { get; set; }
}

public class AdminKeyRevokedV1
{
    public DateTime RevokedAt { get; set; }
}

/// <summary>
/// A project opened read-only to whoever holds a link (Sharing aggregate, stream key = the share id, 2026-09-15). The
/// projector writes one Share document in the TENANT's partition; the link itself is never here — the Api mints the guest
/// token from the document at read time. The label is the owner's own note, never the guest's to see.
/// </summary>
public class ProjectSharedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? Label { get; set; }
    public DateTime SharedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// A production's video opened to whoever holds a link (Sharing aggregate, stream key = the share id, 2026-10-01): the link
/// always plays the production's newest ready render, and has no expiry. LinkId is the lookup half of the link's key — a hash
/// of the production and the share — and opens nothing alone: the Api adds the signature at read time.
/// </summary>
public class ProductionSharedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    public string LinkId { get; set; } = string.Empty;
    public DateTime SharedAt { get; set; }
}

/// <summary>
/// A production's STORYBOARD opened to whoever holds a link (Sharing aggregate, stream key = the share id, 2026-10-04): the video
/// link's twin — no expiry, LinkId the lookup half of the key — but the page shows the production's newest ready storyboard.
/// </summary>
public class StoryboardSharedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    public string LinkId { get; set; } = string.Empty;
    public DateTime SharedAt { get; set; }
}

/// <summary>The owner cut the link: the next guest read through it is refused as soon as this lands.</summary>
public class ShareRevokedV1
{
    public string TenantId { get; set; } = string.Empty;
    public DateTime RevokedAt { get; set; }
}

/// <summary>The share's link was emailed to an address and the mail provider took it (Sudio.Docs#8). The address is the owner's own data: served to their reads only.</summary>
public class ShareSentV1
{
    public string TenantId { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public string SendId { get; set; } = string.Empty;
    public DateTime SentAt { get; set; }
}

/// <summary>The mail provider refused a send of the share's link for good (Sudio.Docs#8): Reason is the provider's status only.</summary>
public class ShareSendRejectedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public string SendId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime RejectedAt { get; set; }
}

/// <summary>
/// A person wrote to us from the support drawer (2026-09-11). The context and the trail travel ON the event —
/// the projector never looks anything up — and they are what makes the admin's inbox worth reading: the page,
/// the entity in view, the build, the look, the live connection, and what they did just before.
/// </summary>
public class FeedbackSubmittedV1
{
    public string FeedbackId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Page { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public Dictionary<string, string> Context { get; set; } = [];
    public List<string> Trail { get; set; } = [];
    public DateTime SubmittedAt { get; set; }
}

/// <summary>Our answer, on the same stream: one thread, two voices.</summary>
public class SupportReplyPostedV1
{
    public string ReplyId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string AuthorEmail { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTime PostedAt { get; set; }
}

/// <summary>An administrator's own answer (Synion.Docs#93): V1 with the administrator's id beside their email.</summary>
public class SupportReplyPostedV2
{
    public string ReplyId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorEmail { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTime PostedAt { get; set; }
}

// ── Voice profiles (2026-09-22): the organisation's voices, provider-agnostic, draft until a person approves ──
public class VoiceProfileSetV1
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string VoiceId { get; set; } = string.Empty;
    public string? ModelId { get; set; }
    public string? OutputFormat { get; set; }
    /// <summary>The provider's own knobs by their own names, each one token (`stability` → `0.82`).</summary>
    public Dictionary<string, string> Settings { get; set; } = new();
    public List<string> Languages { get; set; } = [];
    public string? Purpose { get; set; }
    public DateTime SetAt { get; set; }
}

public class VoiceProfileApprovedV1
{
    public string Key { get; set; } = string.Empty;
    public DateTime ApprovedAt { get; set; }
}

public class VoiceProfileRemovedV1
{
    public string Key { get; set; } = string.Empty;
    public DateTime RemovedAt { get; set; }
}

/// <summary>The account's default project (2026-10-15, Sudio.Docs#66): the guided start's project when the person named none; null = cleared.</summary>
public class DefaultProjectSetV1
{
    public string? ProjectId { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>The account's default voice (2026-09-22, the voice hierarchy): a profile's key, or a Synion voice name, or neither (cleared).</summary>
public class DefaultVoiceSetV1
{
    public string? Profile { get; set; }
    public string? Voice { get; set; }
    public DateTime SetAt { get; set; }
}

// ── Shared workspaces (2026-10-14, Synion.Docs#94): the workspace's own account and its people (Collaborating) ──

/// <summary>A workspace's ACCOUNT opened, keyed by the workspace id: a profile like a person's, with no email and no key.</summary>
public class WorkspaceOnboardedV1
{
    public string Name { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    public DateTime LicenseExpiration { get; set; }
    public List<string> Features { get; set; } = [];
    public DateTime BillingStart { get; set; }
}

public class WorkspaceCreatedV1
{
    public string Name { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string? OwnerEmail { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class MemberInvitedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string WorkspaceName { get; set; } = string.Empty;
    public string InvitedBy { get; set; } = string.Empty;
    public string? InvitedByEmail { get; set; }
    public DateTime InvitedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public class MemberJoinedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string MemberId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTime JoinedAt { get; set; }
}

public class InvitationDeclinedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public DateTime DeclinedAt { get; set; }
}

public class InvitationCancelledV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string CancelledBy { get; set; } = string.Empty;
    public DateTime CancelledAt { get; set; }
}

public class MemberRemovedV1
{
    public string MemberId { get; set; } = string.Empty;
    public string RemovedBy { get; set; } = string.Empty;
    public DateTime RemovedAt { get; set; }
}

public class MemberLeftV1
{
    public string MemberId { get; set; } = string.Empty;
    public DateTime LeftAt { get; set; }
}

public class WorkspaceClosedV1
{
    public string ClosedBy { get; set; } = string.Empty;
    public DateTime ClosedAt { get; set; }
}

/// <summary>The owner handed the workspace to a member (Synion.Docs#97); the former owner stays a member.</summary>
public class WorkspaceHandedOverV1
{
    public string FromOwnerId { get; set; } = string.Empty;
    public string ToOwnerId { get; set; } = string.Empty;
    public DateTime HandedOverAt { get; set; }
}

/// <summary>The invitation's email was accepted by the mail provider (Synion.Docs#96).</summary>
public class InvitationEmailedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public DateTime EmailedAt { get; set; }
}

/// <summary>The invitation's email was refused for good: Reason is the provider's status only.</summary>
public class InvitationEmailRejectedV1
{
    public string InvitationId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime RejectedAt { get; set; }
}

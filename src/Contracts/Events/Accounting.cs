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

/// <summary>An organisation's account opened, keyed by the id the platform minted, with its owner and the legal entity its invoices name.</summary>
public class OrganisationOnboardedV1
{
    public string Name { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string LegalName { get; set; } = string.Empty;
    public string? RegistrationNumber { get; set; }
    public List<string> AddressLines { get; set; } = [];
    public string Country { get; set; } = string.Empty;
    public string BillingEmail { get; set; } = string.Empty;
}

/// <summary>The legal entity the account's invoices name, set or changed, whole.</summary>
public class BillingIdentitySetV1
{
    public string LegalName { get; set; } = string.Empty;
    public string? RegistrationNumber { get; set; }
    public List<string> AddressLines { get; set; } = [];
    public string Country { get; set; } = string.Empty;
    public string BillingEmail { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>The account's one agent key, its hash only: minted on the account page (no label) or claimed by an approved agent (its label). Replaces the last.</summary>
public class ApiKeyGeneratedV1
{
    public string Hash { get; set; } = string.Empty;
    public string? KeyLabel { get; set; }
}

/// <summary>The account's agent key is revoked: the account holds none until the next one.</summary>
public class ApiKeyRevokedV1
{
    public DateTime RevokedAt { get; set; }
}

/// <summary>Closed for good: the key goes with it.</summary>
public class AccountClosedV1
{
    public string? Reason { get; set; }
    public DateTime ClosedAt { get; set; }
}

/// <summary>The person wrote to support: one message on the account's thread.</summary>
public class FeedbackSubmittedV1
{
    public string FeedbackId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Page { get; set; }
    public string? Email { get; set; }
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

/// <summary>A platform setting holds a new value (ConfiguringPlatform, the platform's stream; spec#148); who set it is the metadata's sender (spec#149).</summary>
public class PlatformSettingSetV1
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
}

/// <summary>One of the account's own settings holds a new value (ManagingAccount, the account's stream; spec#148 decision 9); who set it is the metadata's sender (spec#149).</summary>
public class TenantSettingSetV1
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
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

public class ObjectDeletedV1
{
    public string Key { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public DateTime DeletedAt { get; set; }
}

using System.Text.Json;

namespace Core;

/// <summary>
/// THE LANES' THROWAWAY ACCOUNTS (2026-10-21, the owner: "you can't create throwaway test accounts you can't clean up fully"). A lane makes
/// an account, uses it and closes it; its streams are then deleted (.testbed/kurrent-test-accounts.py). Until they are, a catch-up would
/// fold them back into read models nobody reads, an index each: so while catching up, a test account's events recorded more than a day
/// before this start are skipped. A lane running now, or within the day, is folded as any account, whether its events arrive before the
/// catch-up ends or after. A test account is known from its own history, which comes first in a replay:
///   - an account whose id starts e2e, onboarded with an @example.com address (the lanes' only addresses);
///   - a workspace such an account opened (WorkspaceCreated names its owner);
///   - an administrator an admin lane approved (an e2e-admin- id: lanes mint it, a person's id is their sign-in's).
/// A real account is never one: its address is never @example.com. A registration is always folded whole: its request names no tenant
/// yet, so skipping the rest would leave it pending; it is one document of the platform's, never an index.
/// </summary>
public sealed class TestAccounts(DateTime startedAt)
{
    private readonly DateTime _before = startedAt.ToUniversalTime().AddDays(-1);
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Learns, from an event of any account, whether it makes a test account known.</summary>
    public void Learn(string eventType, JsonElement data, JsonElement metadata)
    {
        if (eventType.StartsWith("IndividualOnboarded", StringComparison.Ordinal))
        {
            if (Text(metadata, "tenant-id") is { } tenant && tenant.StartsWith("e2e", StringComparison.OrdinalIgnoreCase) && Lanes(Text(data, "Email"))) _ids.Add(tenant);
        }
        else if (eventType.StartsWith("WorkspaceCreated", StringComparison.Ordinal))
        {
            if (Text(data, "OwnerId") is { } owner && owner.StartsWith("e2e", StringComparison.OrdinalIgnoreCase) && Lanes(Text(data, "OwnerEmail"))
                && Text(metadata, "$correlationId") is { } workspace) _ids.Add(workspace);
        }
        else if (eventType.StartsWith("AdminRegistrationApproved", StringComparison.Ordinal))
        {
            if (Text(data, "AdminId") is { } admin && admin.StartsWith("e2e-admin-", StringComparison.OrdinalIgnoreCase)) _ids.Add(admin);
        }
    }

    /// <summary>Whether a catch-up skips the event: a test account's (its tenant or its stream's correlation), recorded before the day.</summary>
    public bool Skips(bool live, DateTime recorded, string eventType, JsonElement metadata) =>
        !eventType.StartsWith("Registration", StringComparison.Ordinal) && !eventType.StartsWith("AdminRegistration", StringComparison.Ordinal)
        && Skips(live, recorded, Text(metadata, "tenant-id"), Text(metadata, "$correlationId"));

    /// <summary>Whether a catch-up skips what it would write for these ids (a test person's own documents, from another account's event).</summary>
    public bool Skips(bool live, DateTime recorded, params string?[] ids) =>
        !live && _ids.Count > 0 && recorded.ToUniversalTime() < _before && ids.Any(id => id is not null && _ids.Contains(id));

    private static bool Lanes(string? address) => address?.Trim().EndsWith("@example.com", StringComparison.OrdinalIgnoreCase) == true;

    private static string? Text(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s.Trim() : null;
}

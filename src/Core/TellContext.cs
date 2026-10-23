using System.Text.Json;

namespace Core;

/// <summary>
/// The event being projected now (Synion.Docs#100): what it changes is told with the correlation id it carries, so every change
/// message names the stream it is of without each fold passing it on. Set around each handler by the dispatch; empty outside one.
/// </summary>
public static class TellContext
{
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>
    /// The aggregates whose stream id is a SECRET: a registration's stream is keyed by its device code, which redeems a key until it
    /// is claimed. Nothing told from an event on such a stream names it, whatever the message (a claim tells TenantProfileChanged,
    /// an approval ChangeRecorded). A new aggregate keyed by a secret is added here.
    /// </summary>
    public static readonly IReadOnlySet<string> SecretKeyed = new HashSet<string>(StringComparer.Ordinal) { "Registering", "AdminRegistering" };

    public static string? CorrelationId => Current.Value;

    /// <summary>
    /// What may be told as the correlation of an event on this stream (Category-Aggregate-Id): its $correlationId when that names
    /// the stream itself, and nothing otherwise. Nothing on a stream keyed by a secret; nothing for a fact a command addressed to
    /// ANOTHER stream left here (a claim records the key on the account's stream under the registration's correlation, which is
    /// the device code); nothing for a stream not named or not in that shape: fail closed.
    /// </summary>
    public static string? For(string? streamId, JsonElement metadata)
    {
        if (streamId?.Split('-', 3) is not [_, var aggregate, var id] || SecretKeyed.Contains(aggregate)) return null;
        var correlation = metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("$correlationId", out var c) ? c.ToString() : null;
        return string.Equals(correlation?.Trim(), id.Trim(), StringComparison.OrdinalIgnoreCase) ? correlation : null;
    }

    /// <summary>The correlation id of the event about to be handled, until the returned scope ends.</summary>
    public static IDisposable Of(string? correlationId)
    {
        var before = Current.Value;
        Current.Value = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim().ToLowerInvariant();
        return new Scope(before);
    }

    private sealed class Scope(string? before) : IDisposable
    {
        public void Dispose() => Current.Value = before;
    }
}

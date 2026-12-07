using System.Text.Json;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// What every Windlet projection needs from an event's metadata: the stream key, the tenant that owns it, when it applied, and
/// who sent the command that caused it (sender-id and sender-kind, person | agent | node | admin | system, as the edge read the
/// credential, Windlet.Ui#48; null when the command named none — one a component started itself, or one older than the sender), and for an
/// agent's the key it was sent with (sender-key and sender-key-label, the key's id and label, Windlet.Ui#184; null on one older than that).
/// </summary>
public readonly record struct EventContext(string CorrelationId, string? TenantId, DateTime Applies, string? SenderId = null, string? SenderKind = null,
    string? SenderKey = null, string? SenderKeyLabel = null)
{
    /// <summary>The tenant is the metadata's `tenant-id` (every Windlet component stamps it), never a default; a missing stamp is a projection gap to log, not to guess.</summary>
    public static EventContext From(JsonElement metadata, DateTime? fallbackApplies = null)
    {
        var correlationId = metadata.GetCorrelationId();
        metadata.TryGetTenantId(out var tenantId, useDefault: false);
        var applies = metadata.TryGetApplies(out var a) && a > DateTime.UnixEpoch ? a : fallbackApplies ?? DateTime.UtcNow;
        return new EventContext(correlationId, string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim().ToLowerInvariant(), applies,
            Text(metadata, "sender-id"), Text(metadata, "sender-kind")?.ToLowerInvariant(), Text(metadata, "sender-key"), Text(metadata, "sender-key-label"));
    }

    private static string? Text(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is string s && s.Trim().Length > 0 ? s.Trim() : null;
}

/// <summary>The flat-document rule: structured sub-data travels as one JSON string field (PascalCase, the platform's dialect).</summary>
public static class Flat
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    public static string Json<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Parse<T>(string? json) => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, Options);
}

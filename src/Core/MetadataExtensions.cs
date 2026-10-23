using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Contracts;

namespace Core;

public static class MetadataExtensions
{
    public static bool EnsureValues(this JsonElement metadata, out string correlationId, out string environment)
    {
        correlationId = null;
        environment = null;
        if (!metadata.TryGetProperty("$correlationId", out var corr))
            return false;
        correlationId = corr.ToString();
        environment = string.Empty;
        return true;
    }

    public static bool EnsureValues<T>(this JsonElement metadata, IMultiTenantDataReader<T> dataReader,
        out string correlationId, out string environment, out T doc) where T : class
    {
        if (!metadata.EnsureValues(out correlationId, out environment))
            throw new Exception("Cannot find values in metadata");
        if (!dataReader.TryGet(correlationId, out doc))
            return false;
        return true;
    }

    public static bool HasTenantId(this JsonElement metaData)
    {
        return metaData.TryGetProperty("tenant-id", out _);
    }

    public static bool TryGetTenantId(this JsonElement metaData, [NotNullWhen(true)] out string? tenantId, bool useDefault = true)
    {
        if (metaData.HasTenantId())
        {
            tenantId = metaData.GetProperty("tenant-id").ToString();
            return true;
        }
        if (useDefault)
        {
            tenantId = "test";
            // Cannot set property on JsonElement, so just return the default
            return true;
        }
        tenantId = null;
        return false;
    }

    public static bool TryGetApplies(this JsonElement metadata, out DateTime applies)
    {
        applies = default;
        if (metadata.ValueKind == JsonValueKind.Undefined || metadata.ValueKind == JsonValueKind.Null) return false;
        if (!metadata.TryGetProperty("$applies", out var value)) return false;
        if (value.ValueKind == JsonValueKind.Null) return false;

        // The 'Z' is a literal in this pattern, so without AssumeUniversal the time was read as LOCAL and moved by the machine's
        // offset (an hour early on a UTC+1 testbed; UTC pods never showed it).
        if (!DateTime.TryParseExact(value.ToString(), "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate))
        {
            //Fallback - try parsing with general support (e.g., "+00:00")
            if (!DateTime.TryParse(value.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsedDate))
                return false;
        }
        applies = parsedDate.ToUniversalTime();
        return true;
    }

    public static bool TryGetEventType(this JsonElement metadata, [NotNullWhen(true)] out string? eventType)
    {
        eventType = null;
        if (!metadata.TryGetProperty("EventClrTypeName", out var value) || string.IsNullOrWhiteSpace(value.ToString())) return false;

        var typePart = value.ToString().Split(',')[0].Trim();
        var lastDot = typePart.LastIndexOf('.');
        eventType = lastDot >=0 ? typePart[(lastDot +1)..] : typePart;
        return true;
    }

    public static string GetCorrelationId(this JsonElement metadata)
    {
        if (!metadata.TryGetProperty("$correlationId", out var value)) 
            throw new ArgumentException("All events must have a correlation id in the metadata");
        return value.ToString();
    }

    public static bool TryGetSource(this JsonElement metadata, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (!metadata.TryGetProperty("source", out var source))
            throw new ArgumentException("All events must have a source in the metadata");
        value = source.ToString();
        return true;
    }

    public static bool TryGetCloudRequestId(this JsonElement metadata, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (!metadata.TryGetProperty("cloudrequest-id", out var cloudRequestId))
            throw new ArgumentException("All events must have a cloudRequestId in the metadata");
        value = cloudRequestId.ToString();
        return true;
    }

    public static bool TryGetOrganisationId(this JsonElement metadata, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (metadata.TryGetProperty("organisationId", out var id))
        { value = id.ToString(); return true; }
        return false;
    }

    public static bool TryGetSenderId(this JsonElement metadata, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (metadata.TryGetProperty("sender-id", out var id))
        { value = id.ToString(); return true; }
        return false;
    }

    public static T ToEvent<T>(this JsonElement j)
        => JsonSerializer.Deserialize<T>(j.GetRawText()) ?? throw new InvalidDataException($"Could not deserialise to {typeof(T)}");

    public static bool TryGetError(this JsonElement metadata, out string? error)
    {
        if (metadata.TryGetProperty("remundo-error", out var value))
        {
            error = value.ToString();
            return true;
        }

        error = null;
        return false;
    }

    public static string GetEventType(this JsonElement metadata)
    {
        if (metadata.TryGetProperty("EventClrTypeName", out var eventType))
        {
            if (eventType.ToString() != "")
            {
                return eventType.ToString().Split(",").First().Split('.').Last();
            }
        }
        return "";
    }
}

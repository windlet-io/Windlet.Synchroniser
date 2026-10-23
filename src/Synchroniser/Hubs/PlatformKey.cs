using System.Security.Cryptography;
using System.Text;
using Contracts;

namespace Synchroniser.Hubs;

/// <summary>The platform's key, compared in fixed time; never a match while this host holds none.</summary>
public static class PlatformKey
{
    public static bool Matches(Settings settings, string? given)
    {
        if (string.IsNullOrWhiteSpace(settings.PlatformApiKey) || string.IsNullOrEmpty(given)) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(settings.PlatformApiKey)));
    }
}

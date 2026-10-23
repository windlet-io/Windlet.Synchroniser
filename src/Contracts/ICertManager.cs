using System.Security.Cryptography.X509Certificates;

namespace Windlet.Synchroniser.Contracts;

public interface ICertManager
{
    public bool TryGetCertificate(Settings settings, out X509Certificate2? certificate);
} 
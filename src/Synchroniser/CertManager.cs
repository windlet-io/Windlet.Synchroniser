using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Windlet.Synchroniser.Contracts;

namespace Windlet.Synchroniser;

public class CertManager : ICertManager
{
    public bool TryGetCertificate(Settings settings, out X509Certificate2? certificate)
    {
        certificate = default;
        try
        {
            var cert = LoadCertificate(settings.EventStore_Certificate);
            var privateKey = LoadPrivateKey(settings.EventStore_CertificatePrivateKey);
            certificate = ConvertToX509Certificate2(cert, privateKey);
            return true;
        }
        catch (Exception e)
        {
            return false;
        }
    }

    static Org.BouncyCastle.X509.X509Certificate LoadCertificate(string cert)
    {
        using (var reader = new StringReader(cert))
        {
            var pemReader = new PemReader(reader);
            return (Org.BouncyCastle.X509.X509Certificate)pemReader.ReadObject();
        }
    }

    static AsymmetricKeyParameter LoadPrivateKey(string key)
    {
        using (var reader = new StringReader(key))
        {
            var pemReader = new PemReader(reader);
            var keyObject = pemReader.ReadObject();
            if (keyObject is AsymmetricCipherKeyPair keyPair)
            {
                return keyPair.Private;
            }
            else
            {
                throw new InvalidDataException("Invalid private key format");
            }
        }
    }

    static X509Certificate2 ConvertToX509Certificate2(Org.BouncyCastle.X509.X509Certificate cert, AsymmetricKeyParameter privateKey)
    {
        // Create the PFX (PKCS#12) store with a MemoryStream
        using (var stream = new MemoryStream())
        {
            var store = new Pkcs12StoreBuilder().Build();

            var certificateEntry = new X509CertificateEntry(cert);
            store.SetCertificateEntry("cert", certificateEntry);
            store.SetKeyEntry("cert", new AsymmetricKeyEntry(privateKey), new[] { certificateEntry });

            // Save the PFX with no password
            store.Save(stream, null, new SecureRandom());

            return new X509Certificate2(stream.ToArray(), (string)null, X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
        }
    }
}
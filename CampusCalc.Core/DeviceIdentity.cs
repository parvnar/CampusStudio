using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CampusLink.Core;

public sealed class DeviceIdentity : IDisposable
{
    private const string StorageKey = "device-identity-pfx-v1";

    private DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }

    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }

    public static async Task<DeviceIdentity> LoadOrCreateAsync(ISecretStore secrets)
    {
        var saved = await secrets.GetAsync(StorageKey);
        if (!string.IsNullOrEmpty(saved))
        {
            var pfx = Convert.FromBase64String(saved);
            try
            {
                return new DeviceIdentity(X509CertificateLoader.LoadPkcs12(pfx, null));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = $"CN=CampusLink-{Guid.NewGuid():N}";
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var purposes = new OidCollection
        {
            new("1.3.6.1.5.5.7.3.1"), // TLS server
            new("1.3.6.1.5.5.7.3.2")  // TLS client
        };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
        var exported = created.Export(X509ContentType.Pkcs12);
        try
        {
            await secrets.SetAsync(StorageKey, Convert.ToBase64String(exported));
            return new DeviceIdentity(X509CertificateLoader.LoadPkcs12(exported, null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(exported);
        }
    }

    public void Dispose() => Certificate.Dispose();
}

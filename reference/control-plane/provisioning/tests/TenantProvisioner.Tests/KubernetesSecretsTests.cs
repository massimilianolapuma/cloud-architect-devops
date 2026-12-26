using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TenantProvisioner.Tests;

public class KubernetesSecretsTests
{
    [Fact]
    public void LoadCa_ReadsEveryCertificateOfAPemBundleWithoutAKey()
    {
        var dir = Directory.CreateTempSubdirectory("ca-test");
        try
        {
            var path = Path.Combine(dir.FullName, "ca.crt");
            File.WriteAllText(path, SelfSignedPem("CN=one") + SelfSignedPem("CN=two"));

            var cas = KubernetesSecrets.LoadCa(path);

            Assert.Equal(["CN=one", "CN=two"], cas.Select(c => c.Subject));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static string SelfSignedPem(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        return cert.ExportCertificatePem() + "\n";
    }
}

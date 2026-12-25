using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace TenantProvisioner;

/// <summary>
/// Reads one Secret through the Kubernetes API with the pod's service account, which the
/// tenant chart allows to get exactly that Secret (a Role per tenant). The API server's
/// certificate is checked against the cluster CA that Kubernetes mounts in the pod.
/// </summary>
public static class KubernetesSecrets
{
    private const string AccountDir = "/var/run/secrets/kubernetes.io/serviceaccount";

    public static string ServiceAccountToken() => File.ReadAllText(Path.Combine(AccountDir, "token")).Trim();

    /// <summary>The certificates of a PEM bundle (the cluster CA has no private key).</summary>
    public static X509Certificate2Collection LoadCa(string path)
    {
        var cas = new X509Certificate2Collection();
        cas.ImportFromPemFile(path);
        if (cas.Count == 0)
        {
            throw new InvalidOperationException($"no certificate in {path}");
        }
        return cas;
    }

    public static async Task<DbCredential> ReadCredentialAsync(string ns, string name, CancellationToken ct)
    {
        using var doc = await GetAsync($"api/v1/namespaces/{ns}/secrets/{name}", $"Secret {ns}/{name}", ct);
        var data = doc.RootElement.GetProperty("data");
        string Field(string key) => Encoding.UTF8.GetString(Convert.FromBase64String(
            data.TryGetProperty(key, out var v) ? v.GetString()! : throw new InvalidOperationException($"Secret {ns}/{name} has no {key}")));
        return new DbCredential(Field("username"), Field("password"));
    }

    /// <summary>One GET at the API server, with the Pod's account.</summary>
    internal static async Task<JsonDocument> GetAsync(string path, string what, CancellationToken ct)
    {
        var host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")
            ?? throw new InvalidOperationException("not running in a pod: KUBERNETES_SERVICE_HOST is not set");
        var port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT") ?? "443";
        var cas = LoadCa(Path.Combine(AccountDir, "ca.crt"));
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert is null)
                {
                    return false;
                }
                if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                {
                    return false;
                }
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(cas);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(cert);
            },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri($"https://{host}:{port}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceAccountToken());
        using var response = await http.GetAsync(path, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"reading {what}: {(int)response.StatusCode}");
        }
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }
}

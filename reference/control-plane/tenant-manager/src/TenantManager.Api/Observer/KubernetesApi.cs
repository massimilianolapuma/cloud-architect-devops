using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TenantManager.Api.Observer;

/// <summary>
/// The API of the cluster that runs the GitOps tool, with the pod's service account. The API server's
/// certificate is checked against the cluster CA.
/// </summary>
public sealed class KubernetesApi(HttpClient http, Func<CancellationToken, Task<string>> token) : IDisposable
{
    private const string AccountDir = "/var/run/secrets/kubernetes.io/serviceaccount";

    public static KubernetesApi InPod()
    {
        var host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")
            ?? throw new InvalidOperationException("Observer:Enabled needs to run in a pod: KUBERNETES_SERVICE_HOST is not set");
        var port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT") ?? "443";
        var cas = new X509Certificate2Collection();
        cas.ImportFromPemFile(Path.Combine(AccountDir, "ca.crt"));
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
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
        // The projected token rotates: read it at every request.
        return new KubernetesApi(
            new HttpClient(handler) { BaseAddress = new Uri($"https://{host}:{port}/"), Timeout = TimeSpan.FromSeconds(15) },
            async ct => (await File.ReadAllTextAsync(Path.Combine(AccountDir, "token"), ct)).Trim());
    }

    public void Dispose() => http.Dispose();

    /// <summary>Null when the object does not exist.</summary>
    public async Task<JsonDocument?> GetAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        return response.StatusCode == HttpStatusCode.NotFound ? null
            : response.IsSuccessStatusCode ? JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct))
            : throw new InvalidOperationException($"GET {path}: {(int)response.StatusCode}");
    }

    /// <summary>A merge patch; false on a conflict with the version that it names.</summary>
    public async Task<bool> PatchAsync(string path, JsonObject patch, CancellationToken ct)
    {
        using var content = new StringContent(patch.ToJsonString(), Encoding.UTF8, "application/merge-patch+json");
        using var response = await SendAsync(HttpMethod.Patch, path, content, ct);
        return response.StatusCode != HttpStatusCode.Conflict && (response.IsSuccessStatusCode
            ? true
            : throw new InvalidOperationException($"PATCH {path}: {(int)response.StatusCode}"));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct));
        return await http.SendAsync(request, ct);
    }
}

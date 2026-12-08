using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace TenantManager.Api.Observer;

/// <summary>
/// Reads the cluster through its API with the pod's service account. The tenant-manager
/// chart grants exactly these reads: get on Applications in Argo CD's namespace, list on
/// Jobs in the provisioning namespace, get on namespaces, list on PersistentVolumes.
/// Nothing is written. The API server's certificate is checked against the cluster CA.
/// </summary>
public sealed class KubernetesClusterReader : IClusterReader, IDisposable
{
    private const string AccountDir = "/var/run/secrets/kubernetes.io/serviceaccount";
    private readonly HttpClient _http;
    private readonly ObserverOptions _options;

    public KubernetesClusterReader(ObserverOptions options)
    {
        _options = options;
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
        _http = new HttpClient(handler) { BaseAddress = new Uri($"https://{host}:{port}/"), Timeout = TimeSpan.FromSeconds(15) };
    }

    public void Dispose() => _http.Dispose();

    public async Task<ApplicationState?> GetApplicationAsync(string name, CancellationToken ct) =>
        await GetAsync($"apis/argoproj.io/v1alpha1/namespaces/{_options.ArgoNamespace}/applications/{name}", ct) is { } doc
            ? ApplicationState.Parse(doc.RootElement)
            : null;

    public async Task<IReadOnlyList<JobState>> ProvisioningJobsAsync(string tenantId, CancellationToken ct) =>
        await GetAsync($"apis/batch/v1/namespaces/{_options.ProvisioningNamespace}/jobs"
                + $"?labelSelector={Uri.EscapeDataString($"tenant.cad/id={tenantId},app.kubernetes.io/component=provision")}", ct) is { } doc
            ? JobState.ParseList(doc.RootElement)
            : throw new InvalidOperationException("listing the provisioning Jobs answered 404");

    public async Task<bool> NamespaceExistsAsync(string name, CancellationToken ct) =>
        await GetAsync($"api/v1/namespaces/{name}", ct) is not null;

    public async Task<IReadOnlyList<string>> VolumesClaimedInAsync(string ns, CancellationToken ct) =>
        await GetAsync("api/v1/persistentvolumes", ct) is { } doc
            ? VolumesClaimedIn(doc.RootElement, ns)
            : throw new InvalidOperationException("listing PersistentVolumes answered 404");

    /// <summary>Names of the PersistentVolumes, in a list, whose claim was in <paramref name="ns"/>.</summary>
    public static IReadOnlyList<string> VolumesClaimedIn(JsonElement list, string ns) =>
        list.GetProperty("items").EnumerateArray()
            .Where(pv => ApplicationState.Str(ApplicationState.Child(ApplicationState.Child(pv, "spec"), "claimRef"), "namespace") == ns)
            .Select(pv => ApplicationState.Str(pv.GetProperty("metadata"), "name") ?? "")
            .ToList();

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        // The projected token rotates: read it at every request.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            (await File.ReadAllTextAsync(Path.Combine(AccountDir, "token"), ct)).Trim());
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GET {path}: {(int)response.StatusCode}");
        }
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }
}

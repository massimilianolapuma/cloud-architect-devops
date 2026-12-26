using System.Text.Json;
using TenantManager.Api.Moves;

namespace TenantManager.Api.Observer;

/// <summary>
/// Reads the cluster through its API. The tenant-manager chart grants exactly these reads: get and
/// list on Applications and get on the projects of the tenants and of the products in Argo CD's namespace, list on
/// Jobs in the provisioning namespace, get on namespaces, list on PersistentVolumes. The tenant chart grants
/// list on the Pods of each tenant's namespace. Nothing is written here.
/// </summary>
public sealed class KubernetesClusterReader(KubernetesApi api, ObserverOptions options) : IClusterReader
{
    private string Argo => $"apis/argoproj.io/v1alpha1/namespaces/{options.ArgoNamespace}";

    public async Task<ApplicationState?> GetApplicationAsync(string name, CancellationToken ct) =>
        await api.GetAsync($"{Argo}/applications/{name}", ct) is { } doc ? ApplicationState.Parse(doc.RootElement) : null;

    public Task<IReadOnlyList<ApplicationState>> TenantApplicationsAsync(CancellationToken ct) => ApplicationsAsync("tenant.cad/id", options.Project, ct);

    private async Task<IReadOnlyList<ApplicationState>> ApplicationsAsync(string label, string project, CancellationToken ct) =>
        await api.GetAsync($"{Argo}/applications?labelSelector={Uri.EscapeDataString(label)}", ct) is { } doc
            ? ApplicationState.ParseList(doc.RootElement).Where(a => a.Project == project).ToList()
            : throw new InvalidOperationException("listing the Applications answered 404");

    public Task<IReadOnlyList<ApplicationState>> ProductApplicationsAsync(CancellationToken ct) => ApplicationsAsync("tenant.cad/product-of", options.ProductsProject, ct);

    /// <summary>The right to list Pods is given in each tenant's namespace, by the tenant chart. Whatever keeps the list from being read whole is "nobody can tell".</summary>
    public async Task<IReadOnlyList<string>?> LivingPodsAsync(string ns, CancellationToken ct)
    {
        try
        {
            using var doc = await api.GetAsync($"api/v1/namespaces/{ns}/pods", ct);
            return doc is { RootElement: { ValueKind: JsonValueKind.Object } list } && ApplicationState.Child(list, "items") is { ValueKind: JsonValueKind.Array } items
                && ApplicationState.Str(ApplicationState.Child(list, "metadata"), "continue") is null or ""
                    ? items.EnumerateArray()
                        .Where(p => ApplicationState.Str(ApplicationState.Child(p, "status"), "phase") is not ("Succeeded" or "Failed"))
                        .Select(p => ApplicationState.Str(ApplicationState.Child(p, "metadata"), "name") ?? "a Pod without a name").ToList()
                    : null;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public async Task<SyncWindows> SyncWindowsAsync(string project, CancellationToken ct) =>
        await api.GetAsync($"{Argo}/appprojects/{project}", ct) is { } doc
            ? SyncWindows.Parse(doc.RootElement)
            : throw new InvalidOperationException($"AppProject {project} does not exist");

    public async Task<IReadOnlyList<JobState>> ProvisioningJobsAsync(string tenantId, CancellationToken ct) =>
        await api.GetAsync($"apis/batch/v1/namespaces/{options.ProvisioningNamespace}/jobs"
                + $"?labelSelector={Uri.EscapeDataString($"tenant.cad/id={tenantId},app.kubernetes.io/component=provision")}", ct) is { } doc
            // Labels are the chart's, and others can write them. A Job counts if Argo CD made it for this tenant's Application.
            ? doc.RootElement.GetProperty("items").EnumerateArray().Where(j => ArgoOwner.Made(ArgoOwner.ApplicationOf(tenantId), j, options.ProvisioningNamespace)).Select(JobState.Parse).ToList()
            : throw new InvalidOperationException("listing the provisioning Jobs answered 404");

    public async Task<bool> NamespaceExistsAsync(string name, CancellationToken ct) =>
        await api.GetAsync($"api/v1/namespaces/{name}", ct) is not null;

    public async Task<IReadOnlyList<string>> VolumesClaimedInAsync(string ns, CancellationToken ct) =>
        await api.GetAsync("api/v1/persistentvolumes", ct) is { } doc
            ? VolumesClaimedIn(doc.RootElement, ns)
            : throw new InvalidOperationException("listing PersistentVolumes answered 404");

    /// <summary>Names of the PersistentVolumes, in a list, whose claim was in <paramref name="ns"/>.</summary>
    public static IReadOnlyList<string> VolumesClaimedIn(JsonElement list, string ns) =>
        list.GetProperty("items").EnumerateArray()
            .Where(pv => ApplicationState.Str(ApplicationState.Child(ApplicationState.Child(pv, "spec"), "claimRef"), "namespace") == ns)
            .Select(pv => ApplicationState.Str(pv.GetProperty("metadata"), "name") ?? "")
            .ToList();
}

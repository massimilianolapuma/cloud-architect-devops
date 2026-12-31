namespace TenantManager.Api.Observer;

/// <summary>The one write of the service on the cluster: the operation of a <see cref="LimitedSync"/>.</summary>
public sealed class KubernetesSyncStarter(KubernetesApi api, ObserverOptions options) : IApplicationSyncer
{
    public Task<bool> StartAsync(LimitedSync sync, CancellationToken ct) =>
        api.PatchAsync($"apis/argoproj.io/v1alpha1/namespaces/{options.ArgoNamespace}/applications/{sync.Application}", sync.Patch, ct);
}

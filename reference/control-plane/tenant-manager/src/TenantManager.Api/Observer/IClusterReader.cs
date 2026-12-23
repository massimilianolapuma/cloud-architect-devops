namespace TenantManager.Api.Observer;

/// <summary>
/// The observer's read-only view of the cluster that runs the GitOps tool (design D7, D12):
/// the tenant's Application, its provisioning Jobs (one per state of the tenant file, found
/// by label), its namespace and the PersistentVolumes still claimed there. Null or false
/// when the object does not exist.
/// </summary>
public interface IClusterReader
{
    Task<ApplicationState?> GetApplicationAsync(string name, CancellationToken ct);

    /// <summary>The Applications of all tenants, in one call.</summary>
    Task<IReadOnlyList<ApplicationState>> TenantApplicationsAsync(CancellationToken ct);

    /// <summary>The sync windows of the project of the tenants.</summary>
    Task<SyncWindows> SyncWindowsAsync(CancellationToken ct);

    Task<IReadOnlyList<JobState>> ProvisioningJobsAsync(string tenantId, CancellationToken ct);

    Task<bool> NamespaceExistsAsync(string name, CancellationToken ct);

    Task<IReadOnlyList<string>> VolumesClaimedInAsync(string ns, CancellationToken ct);
}

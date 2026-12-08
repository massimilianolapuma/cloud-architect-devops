namespace TenantManager.Api.Observer;

/// <summary>Settings of the observer, section <c>Observer</c>.</summary>
public sealed class ObserverOptions
{
    /// <summary>Runs only where it can reach the cluster's API (in the proof: in the cluster).</summary>
    public bool Enabled { get; set; }

    public string ArgoNamespace { get; set; } = "argocd";

    public string ProvisioningNamespace { get; set; } = "provisioning";

    /// <summary>
    /// The failed deadline of design D7: 30 minutes for the standard tier (CP-D18); the proof
    /// uses the same figure for its premium tenant, as a setting of the proof (Q22).
    /// </summary>
    public int FailedAfterMinutes { get; set; } = 30;

    public int PollSeconds { get; set; } = 10;
}

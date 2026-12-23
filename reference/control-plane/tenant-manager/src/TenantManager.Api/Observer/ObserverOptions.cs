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

    /// <summary>The AppProject of the tenants' Applications, whose sync windows are read.</summary>
    public string Project { get; set; } = "tenants";

    /// <summary>Digest of the placeholder chart, the one that the ApplicationSet gives to a tenant without a release file.</summary>
    public string? PlaceholderChart { get; set; }

    /// <summary>After how long a ready tenant without a product is reported (ADR 0012 proposes 30 minutes).</summary>
    public int PlaceholderAfterMinutes { get; set; } = 30;
}

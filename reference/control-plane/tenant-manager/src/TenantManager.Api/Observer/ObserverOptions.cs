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

    /// <summary>
    /// The AppProject of the products' Applications (<c>tenant-&lt;id&gt;--product</c>). Empty: a tenant has one
    /// Application, with its product as one of its sources.
    /// </summary>
    public string ProductsProject { get; set; } = "";

    public bool ProductApart => Enabled && !string.IsNullOrEmpty(ProductsProject);

    /// <summary>After how long a purge that is not applied is reported, and then the Applications and the namespace of a removed tenant. Behind the retries of a failed sync a deletion takes 16 minutes (T3).</summary>
    public int DeletionLateMinutes { get; set; } = 30;

    /// <summary>After how long a purge that waits for the last Pod is reported.</summary>
    public int PurgePodsLateMinutes { get; set; } = 30;

    /// <summary>After how long a move between hubs is reported, counted from the signature of its <c>arrival</c>. A day.</summary>
    public int MoveLateMinutes { get; set; } = 24 * 60;

    /// <summary>
    /// How much later than the commit that shut the door a comparison has to be, to say that no release waits: more than
    /// Argo CD keeps what it read of a repository, and the time after which a release writer that has looked gives up.
    /// </summary>
    public int CloseSettleSeconds { get; set; } = 240;

    /// <summary>Digest of the placeholder chart, the one that the ApplicationSet gives to a tenant without a release file.</summary>
    public string? PlaceholderChart { get; set; }

    /// <summary>After how long a ready tenant without a product is reported (ADR 0012 proposes 30 minutes).</summary>
    public int PlaceholderAfterMinutes { get; set; } = 30;
}

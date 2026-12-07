namespace TenantManager.Api.GitOps;

/// <summary>The tenant's lifecycle as written in <c>tenants/&lt;id&gt;.yaml</c>.</summary>
public enum Lifecycle
{
    Active,
    Suspended,
    Purge,
}

/// <summary>
/// The content of <c>tenants/&lt;id&gt;.yaml</c> and nothing else (plan Task 9).
/// <paramref name="Move"/> is set only during a tier change.
/// </summary>
public sealed record TenantSpec(
    string Id,
    int Generation,
    string Tier,
    string Class,
    string Cluster,
    Lifecycle Lifecycle,
    string? Move = null);

/// <summary>
/// Proof that the purge of a tenant was verified: the id of the verification
/// event in <c>tenant_events</c>. <see cref="IGitOpsWriter.RemoveTenantAsync"/>
/// cannot be called without one, and the writer refuses when the event does not
/// exist.
/// </summary>
public sealed record PurgeVerified(long EventId);

/// <summary>
/// Writes the desired state of one tenant to the GitOps repository and returns
/// the commit SHA. Suspension and purge are commits of
/// <see cref="WriteTenantAsync"/> with <see cref="TenantSpec.Lifecycle"/> set;
/// removal of the file comes last, after the purge is verified. Implemented in
/// plan Task 9; called only by the outbox worker, never inside a request.
/// </summary>
public interface IGitOpsWriter
{
    Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct);

    Task<string> RemoveTenantAsync(string id, PurgeVerified proof, CancellationToken ct);
}

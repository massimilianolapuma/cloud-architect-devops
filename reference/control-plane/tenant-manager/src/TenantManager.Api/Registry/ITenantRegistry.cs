using System.Text.Json.Nodes;
using TenantManager.Api.Domain;

namespace TenantManager.Api.Registry;

public sealed record NewTenant(string Id, string DisplayName, string Env, string Tier, string Cluster, string Class, string Ring)
{
    /// <summary>What the onboarding event says of the choices that later requests cannot, or may, change.</summary>
    public JsonObject EventDetail => new() { ["class"] = Class, ["ring"] = Ring };
}

/// <summary>Who asked, and the request id written with the event.</summary>
public sealed record Audit(string Subject, string RequestId);

/// <summary>One row of the append-only table <c>tenant_events</c>.</summary>
public sealed record TenantEvent(
    long Id,
    string TenantId,
    int Generation,
    string Kind,
    string Subject,
    string RequestId,
    DateTimeOffset At,
    string? CommitSha,
    string Outcome,
    JsonObject? Detail = null);

public sealed record RegistryResult(ResultKind Kind, Tenant? Tenant = null, string? Reason = null)
{
    public static RegistryResult Accepted(Tenant tenant) => new(ResultKind.Accepted, tenant);

    public static RegistryResult Conflict(string reason) => new(ResultKind.Conflict, Reason: reason);
}

/// <summary>
/// The registry. Every accepted change writes, in one transaction, the tenant
/// row, an event in <c>tenant_events</c> and, when the GitOps repository must
/// change, one outbox entry; the commit is written later by a worker (Task 9).
/// </summary>
public interface ITenantRegistry
{
    Task<RegistryResult> OnboardAsync(NewTenant tenant, Audit audit, CancellationToken ct);

    Task<Tenant?> GetAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<Tenant>> ListAsync(CancellationToken ct);

    Task<RegistryResult> ChangeTierAsync(string id, string tier, string targetCluster, Audit audit, CancellationToken ct);

    Task<RegistryResult> ChangeRingAsync(string id, string ring, Audit audit, CancellationToken ct);

    Task<RegistryResult> RequestOffboardingAsync(string id, Audit audit, CancellationToken ct);

    Task<RegistryResult> ApproveOffboardingAsync(string id, Audit audit, int graceDays, CancellationToken ct);

    Task<RegistryResult> SuspendAsync(string id, Audit audit, CancellationToken ct);

    Task<RegistryResult> ResumeAsync(string id, Audit audit, CancellationToken ct);

    /// <summary>Confirms a purge that waits after a recovery, for this generation only.</summary>
    Task<RegistryResult> ConfirmPurgeAsync(string id, int generation, int graceDays, Audit audit, CancellationToken ct);

    Task<RegistryResult> RequestPurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct);

    /// <summary>A second person refuses the withdrawal; what was confirmed runs at its date again.</summary>
    Task<RegistryResult> RefusePurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct);

    Task<RegistryResult> ApprovePurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct);

    /// <summary>Every event of the tenant, all generations, oldest first.</summary>
    Task<IReadOnlyList<TenantEvent>> EventsAsync(string id, CancellationToken ct);
}

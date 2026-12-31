using System.Text.Json.Nodes;
using TenantManager.Api.Domain;

namespace TenantManager.Api.Registry;

/// <summary>
/// What the service itself writes to the registry: the observer's transitions (design D7,
/// D9, D10) and the reconciler's repairs (design D3). Every event it writes has the
/// subject <c>tenant-manager</c>.
/// </summary>
public interface ILifecycleStore
{
    /// <summary>
    /// Moves the tenant from the row as it was read (<paramref name="from"/>: the same
    /// <see cref="Tenant.Version"/>, so nobody wrote it since, whatever they changed) to <paramref name="toState"/> and
    /// <paramref name="toMovePhase"/>, with an event and, if named, an outbox entry, in one
    /// transaction. False, and nothing written, when the row changed in between: the caller reads the
    /// row again and decides again, and never repeats a decision made on the old one.
    /// </summary>
    Task<bool> TransitionAsync(Tenant from, string toState, string? toMovePhase, string eventKind, string? outboxKind,
        string? commitSha, JsonObject? detail, CancellationToken ct);

    /// <summary>
    /// Lets the product of a tenant that is being opened start: the platform's part of the row as it was read is
    /// applied. Same rule on the row as read.
    /// </summary>
    Task<bool> OpenProductAsync(Tenant asRead, JsonObject detail, CancellationToken ct);

    /// <summary>From the first phase of a tier change to the copy, with the new tier and ring. Same rule on the row as read.</summary>
    Task<bool> StartCopyAsync(Tenant asRead, string tier, string ring, JsonObject detail, CancellationToken ct);

    /// <summary>Ends a tier change in its first phase: the tenant opens again as it was. Same rule on the row as read.</summary>
    Task<bool> CallOffTierChangeAsync(Tenant asRead, string reason, CancellationToken ct);

    /// <summary>
    /// The file with the tenant's logins is seen applied (<see cref="TenantRules.LoginsSettled"/>): the second file is asked for, or the
    /// list is settled. The state stays. Same rule on the row as read.
    /// </summary>
    Task<bool> SettleLoginsAsync(Tenant asRead, JsonObject detail, CancellationToken ct);

    /// <summary>
    /// Records that the suspension of the row as it was read is applied. False, and nothing
    /// written, when the row changed in between: a tenant resumed and suspended again is another
    /// suspension.
    /// </summary>
    Task<bool> SuspensionAppliedAsync(Tenant asRead, JsonObject detail, CancellationToken ct);

    /// <summary>
    /// Marks the tenant as waiting for a closed window, or, with a null reason, as no longer
    /// waiting; then its deadline starts again. Same rule on the row as read.
    /// </summary>
    Task<bool> HoldAsync(Tenant asRead, string? reason, CancellationToken ct);

    /// <summary>Appends an event of the service; returns its id.</summary>
    Task<long> RecordEventAsync(string tenantId, int generation, string kind, string? commitSha, JsonObject? detail, CancellationToken ct);

    /// <summary>Tenants with an outbox entry not processed yet: their file is about to change.</summary>
    Task<IReadOnlySet<string>> TenantsWithPendingOutboxAsync(CancellationToken ct);

    Task<IReadOnlyList<TenantEvent>> EventsAsync(string id, CancellationToken ct);
}

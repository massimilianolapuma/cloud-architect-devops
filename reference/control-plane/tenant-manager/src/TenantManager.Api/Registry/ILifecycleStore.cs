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
    /// Moves the tenant from the row as it was read (<paramref name="from"/>: same
    /// generation, state and move phase) to <paramref name="toState"/> and
    /// <paramref name="toMovePhase"/>, with an event and, if named, an outbox entry, in one
    /// transaction. False, and nothing written, when the row changed in between.
    /// </summary>
    Task<bool> TransitionAsync(Tenant from, string toState, string? toMovePhase, string eventKind, string? outboxKind,
        string? commitSha, JsonObject? detail, CancellationToken ct);

    /// <summary>Appends an event of the service; returns its id.</summary>
    Task<long> RecordEventAsync(string tenantId, int generation, string kind, string? commitSha, JsonObject? detail, CancellationToken ct);

    /// <summary>Tenants with an outbox entry not processed yet: their file is about to change.</summary>
    Task<IReadOnlySet<string>> TenantsWithPendingOutboxAsync(CancellationToken ct);

    Task<IReadOnlyList<TenantEvent>> EventsAsync(string id, CancellationToken ct);
}

using System.Text.Json.Nodes;

namespace TenantManager.Api.Domain;

public enum ResultKind
{
    Accepted,
    NotFound,
    Conflict,
    SameSubject,
}

/// <summary>What a lifecycle request leads to: the new state, the event and the outbox entry to write.</summary>
public sealed record Decision(
    ResultKind Kind,
    string? NewState = null,
    string? EventKind = null,
    string? OutboxKind = null,
    string? Reason = null,
    string? NewMovePhase = null,
    DateTimeOffset? PurgeAfter = null,
    string? NewRing = null,
    JsonObject? Detail = null)
{
    public static Decision NotFound() => new(ResultKind.NotFound, Reason: "tenant not found");

    public static Decision Conflict(string reason) => new(ResultKind.Conflict, Reason: reason);
}

/// <summary>
/// The lifecycle rules, pure, shared by every registry so that the fake used by
/// the HTTP contract tests and the PostgreSQL registry decide alike. Onboarding
/// is not here: its conflict comes from the database constraint.
/// </summary>
public static class TenantRules
{
    /// <summary>
    /// <paramref name="targetCluster"/> is where the settings place a new tenant of the wanted
    /// tier. A tier change stays in the tenant's own cluster: when that is another one the
    /// request is refused, because a move between clusters is not designed (ADR 0006).
    /// </summary>
    public static Decision ChangeTier(Tenant? tenant, string tier, string targetCluster)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Ready)
        {
            return Decision.Conflict($"tier changes only from state ready, not {tenant.State}");
        }
        if (tenant.Tier == tier)
        {
            return Decision.Conflict($"tenant is already {tier}");
        }
        if (tier != Tiers.Premium)
        {
            // Only the move from standard to premium is built (design D10, CP-D9).
            return Decision.Conflict("the move from premium to standard is not built");
        }
        if (TenantClasses.Refusal(tenant.Class, tier) is { } refusal)
        {
            return Decision.Conflict(refusal);
        }
        if (tenant.Cluster != targetCluster)
        {
            return Decision.Conflict($"tier {tier} is placed on cluster {targetCluster} and the tenant is on {tenant.Cluster}: "
                + "a move between clusters is not designed");
        }
        return new Decision(ResultKind.Accepted, TenantStates.Migrating, EventKinds.ChangeTier, OutboxKinds.ChangeTier,
            NewMovePhase: MovePhases.Copy, NewRing: Rings.AfterTierChange(tenant.Class, tier, tenant.Ring));
    }

    /// <summary>
    /// The operator moves the tenant to another ring. The next release follows it; what the tenant runs
    /// does not change. Not while its tier changes, which moves the ring too, or while it is deleted.
    /// </summary>
    public static Decision ChangeRing(Tenant? tenant, string ring)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State is TenantStates.Migrating or TenantStates.Deleting or TenantStates.Deleted)
        {
            return Decision.Conflict($"no change of ring from state {tenant.State}");
        }
        if (tenant.Ring == ring)
        {
            return Decision.Conflict($"tenant is already in ring {ring}");
        }
        return Rings.Refusal(tenant.Class, tenant.Tier, ring) is { } reason
            ? Decision.Conflict(reason)
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.ChangeRing, OutboxKind: OutboxKinds.ChangeRing, NewRing: ring,
                Detail: new JsonObject { ["from"] = tenant.Ring, ["to"] = ring });
    }

    /// <summary>The cluster is chosen at creation; no request changes it (ADR 0006, ADR 0012).</summary>
    public static Decision ChangeCluster(Tenant? tenant) => tenant is null
        ? Decision.NotFound()
        : Decision.Conflict($"the tenant stays on cluster {tenant.Cluster}: a move between clusters is not designed");

    /// <summary>An id belongs to one environment of its registry (ADR 0006); it is set at creation.</summary>
    public static Decision ChangeEnvironment(Tenant? tenant) => tenant is null
        ? Decision.NotFound()
        : Decision.Conflict($"the environment of a tenant is set at creation and stays {tenant.Env}");

    /// <summary>
    /// One offboarder records the request; nothing else changes and no commit is
    /// written until a second offboarder approves (ADR 0006, CP-D12).
    /// </summary>
    public static Decision RequestOffboarding(Tenant? tenant, string? openRequestSubject, bool suspendedByOperator = false)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        var fromOperatorSuspension = tenant.State == TenantStates.Suspended && suspendedByOperator;
        if (tenant.State is not (TenantStates.Provisioning or TenantStates.Ready or TenantStates.Failed) && !fromOperatorSuspension)
        {
            return Decision.Conflict($"no offboarding from state {tenant.State}");
        }
        if (openRequestSubject is not null)
        {
            return Decision.Conflict("an offboarding request is already open");
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.OffboardingRequested);
    }

    /// <summary>
    /// A second offboarder, with a token subject different from the requester's,
    /// approves once; the approval covers the purge at the end of the grace period
    /// (CP-D24). The tenant is suspended first, also with a grace period of 0 (ADR 0006): the
    /// observer starts the purge once the suspension is applied and the period is over. The date
    /// is fixed here, so a later change of the setting does not move it.
    /// </summary>
    public static Decision ApproveOffboarding(Tenant? tenant, string? openRequestSubject, string approver, int graceDays, DateTimeOffset now)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (openRequestSubject is null)
        {
            return Decision.Conflict("no open offboarding request");
        }
        if (string.Equals(openRequestSubject, approver, StringComparison.Ordinal))
        {
            return new Decision(ResultKind.SameSubject, Reason: "the approver must not be the requester");
        }
        return new Decision(ResultKind.Accepted, TenantStates.Suspended, EventKinds.OffboardingApproved, OutboxKinds.Suspend,
            PurgeAfter: now.AddDays(graceDays));
    }

    /// <summary>
    /// One operator suspends a tenant alone, without a second approver, so that
    /// access can be cut in an incident (ADR 0006, CP-D24). Not during a tier
    /// change, whose data move must finish or fail first.
    /// </summary>
    public static Decision Suspend(Tenant? tenant)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State is not (TenantStates.Provisioning or TenantStates.Ready or TenantStates.Failed))
        {
            return Decision.Conflict($"no suspension from state {tenant.State}");
        }
        return new Decision(ResultKind.Accepted, TenantStates.Suspended, EventKinds.Suspended, OutboxKinds.Suspend);
    }

    /// <summary>
    /// Lifts a suspension made by an operator. A suspension that an approved
    /// offboarding made is not lifted here. The tenant returns to
    /// <c>provisioning</c>, and readiness is established again by whatever
    /// observes the cluster.
    /// </summary>
    public static Decision Resume(Tenant? tenant, bool suspendedByOperator)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Suspended)
        {
            return Decision.Conflict($"tenant is not suspended but {tenant.State}");
        }
        if (!suspendedByOperator)
        {
            return Decision.Conflict("suspended by an approved offboarding, not by an operator");
        }
        return new Decision(ResultKind.Accepted, TenantStates.Provisioning, EventKinds.Resumed, OutboxKinds.Resume);
    }

    /// <summary>The row after an accepted decision, for every registry.</summary>
    public static Tenant Apply(Tenant current, Decision decision, string? newTier, DateTimeOffset now)
    {
        var next = current.MoveTo(decision.NewState ?? current.State, decision.NewMovePhase ?? current.MovePhase, now);
        return next with { Tier = newTier ?? current.Tier, Ring = decision.NewRing ?? current.Ring, PurgeAfter = decision.PurgeAfter ?? next.PurgeAfter };
    }

    /// <summary>
    /// Whether the tenant's current suspension was made by an operator: the
    /// newest of the events that start or end a suspension is a <c>suspended</c>.
    /// </summary>
    public static bool SuspendedByOperator(IEnumerable<(string Kind, string Subject)> newestFirst)
    {
        foreach (var (kind, _) in newestFirst)
        {
            if (kind == EventKinds.Suspended)
            {
                return true;
            }
            if (kind is EventKinds.Resumed or EventKinds.OffboardingApproved)
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// The subject of the open offboarding request, read from the tenant's events
    /// of its current generation, newest first; null when none is open.
    /// </summary>
    public static string? OpenRequestSubject(IEnumerable<(string Kind, string Subject)> newestFirst)
    {
        foreach (var (kind, subject) in newestFirst)
        {
            if (kind == EventKinds.OffboardingRequested)
            {
                return subject;
            }
            if (kind == EventKinds.OffboardingApproved)
            {
                return null;
            }
        }
        return null;
    }
}

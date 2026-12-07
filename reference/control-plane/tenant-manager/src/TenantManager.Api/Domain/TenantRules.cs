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
    string? Reason = null)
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
    public static Decision ChangeTier(Tenant? tenant, string tier)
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
        return new Decision(ResultKind.Accepted, TenantStates.Migrating, EventKinds.ChangeTier, OutboxKinds.ChangeTier);
    }

    /// <summary>
    /// One offboarder records the request; nothing else changes and no commit is
    /// written until a second offboarder approves (ADR 0006, CP-D12).
    /// </summary>
    public static Decision RequestOffboarding(Tenant? tenant, string? openRequestSubject)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State is not (TenantStates.Provisioning or TenantStates.Ready or TenantStates.Failed))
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
    /// (CP-D24). With a grace period of 0, as in the proof, suspension is skipped.
    /// </summary>
    public static Decision ApproveOffboarding(Tenant? tenant, string? openRequestSubject, string approver, int graceDays)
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
        return graceDays == 0
            ? new Decision(ResultKind.Accepted, TenantStates.Deleting, EventKinds.OffboardingApproved, OutboxKinds.Purge)
            : new Decision(ResultKind.Accepted, TenantStates.Suspended, EventKinds.OffboardingApproved, OutboxKinds.Suspend);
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

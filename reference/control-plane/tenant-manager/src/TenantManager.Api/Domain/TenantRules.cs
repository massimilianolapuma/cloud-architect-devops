using System.Globalization;
using System.Text.Json.Nodes;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Domain;

public enum ResultKind
{
    Accepted,
    NotFound,
    Conflict,
    SameSubject,

    /// <summary>The caller's role may not do this to a tenant that is as this one is; another role may.</summary>
    Forbidden,

    /// <summary>
    /// Written down here, and not in force where the tenant is now: a hub that was left, or that gave the
    /// tenant back. The caller is told to give the order at the other one.
    /// </summary>
    NotInForce,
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
    JsonObject? Detail = null,
    Func<Tenant, Tenant>? OnRow = null,
    Tenant? NewRow = null)
{
    /// <summary>Whether the registry writes the row and the event.</summary>
    public bool Writes => Kind is ResultKind.Accepted or ResultKind.NotInForce;

    public static Decision NotFound() => new(ResultKind.NotFound, Reason: "tenant not found");

    public static Decision Forbidden(string reason) => new(ResultKind.Forbidden, Reason: reason);

    public static Decision Conflict(string reason) => new(ResultKind.Conflict, Reason: reason);
}

/// <summary>
/// The lifecycle rules, pure, shared by every registry so that the fake used by
/// the HTTP contract tests and the PostgreSQL registry decide alike. Onboarding
/// is not here: its conflict comes from the database constraint.
/// </summary>
public static partial class TenantRules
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
        if (tenant.Logins is not null)
        {
            return Decision.Conflict($"it has logins of its releases ({tenant.Logins}), so a release is there or on its way: a tier change with a product is not built");
        }
        if (tenant.Cluster != targetCluster)
        {
            return Decision.Conflict($"tier {tier} is placed on cluster {targetCluster} and the tenant is on {tenant.Cluster}: "
                + "a move between clusters is not designed");
        }
        // Only the door is shut now. The row gets the new tier and ring once it is known that no product is behind it.
        return new Decision(ResultKind.Accepted, TenantStates.Migrating, EventKinds.ChangeTier, OutboxKinds.ChangeTier,
            NewMovePhase: MovePhases.Close, Detail: new JsonObject { ["from"] = tenant.Tier, ["to"] = tier });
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
        if (tenant.State is TenantStates.Migrating or TenantStates.Deleting or TenantStates.Deleted || TenantStates.IsOfMove(tenant.State))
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
        var fromOperatorSuspension = tenant.State == TenantStates.Suspended && suspendedByOperator && tenant.PurgeAfter is null;
        if (tenant.State is not (TenantStates.Provisioning or TenantStates.Ready or TenantStates.Failed) && !fromOperatorSuspension && !TenantStates.IsOfMove(tenant.State) && !IsInClose(tenant))
        {
            return Decision.Conflict($"no offboarding from state {tenant.State}");
        }
        if (tenant.HeldPurge is { } held)
        {
            return Decision.Conflict(HeldText(held));
        }
        if (openRequestSubject is not null)
        {
            return Decision.Conflict("an offboarding request is already open");
        }
        if (tenant.HubMove?.PurgeAfter is { } date)
        {
            return Decision.Conflict($"an offboarding is approved already, for {Date(date)}");
        }
        if (TenantStates.IsOfMove(tenant.State) && IsAboutTheCopy(tenant))
        {
            return new Decision(ResultKind.Accepted, EventKind: EventKinds.OffboardingRequested, Reason: CopyText(tenant));
        }
        return WhereItIsNot(tenant) is { } elsewhere
            ? new Decision(ResultKind.NotInForce, EventKind: EventKinds.OffboardingRequestedNotInForce, Reason: elsewhere, Detail: new JsonObject { ["tenantIsAt"] = tenant.HubMove!.Hub })
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.OffboardingRequested, Reason: OnlyFromTheOpening(tenant));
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
        if (tenant.HeldPurge is { } held)
        {
            return Decision.Conflict(HeldText(held));
        }
        if (openRequestSubject is null)
        {
            return Decision.Conflict("no open offboarding request");
        }
        if (string.Equals(openRequestSubject, approver, StringComparison.Ordinal))
        {
            return new Decision(ResultKind.SameSubject, Reason: "the approver must not be the requester");
        }
        if (TenantStates.IsOfMove(tenant.State) && tenant.State != TenantStates.Departing)
        {
            return ApproveOffboardingInAMove(tenant, now.AddDays(graceDays));
        }
        // From `departing` too: before the signature an offboarding ends the move here (ADR 0018).
        return new Decision(ResultKind.Accepted, TenantStates.Suspended, EventKinds.OffboardingApproved, OutboxKinds.Suspend,
            PurgeAfter: now.AddDays(graceDays));
    }

    /// <summary>
    /// One operator suspends a tenant alone, without a second approver, so that
    /// access can be cut in an incident (ADR 0006, CP-D24). Not during a tier
    /// change, whose data move must finish or fail first; its first phase moves no data, and ends here.
    /// </summary>
    public static Decision Suspend(Tenant? tenant)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (TenantStates.IsOfMove(tenant.State))
        {
            return SuspendInAMove(tenant);
        }
        if (tenant.State is not (TenantStates.Provisioning or TenantStates.Ready or TenantStates.Failed) && !IsInClose(tenant))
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
    public static Decision Resume(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst, string subject)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (TenantStates.IsOfMove(tenant.State))
        {
            return Decision.Conflict(WhyNoResumeInAMove(tenant));
        }
        if (tenant.State != TenantStates.Suspended)
        {
            return Decision.Conflict($"tenant is not suspended but {tenant.State}");
        }
        if (tenant.HeldPurge is { } held)
        {
            return Decision.Conflict(HeldText(held));
        }
        if (tenant.HubMove?.Doubt is { } doubt)
        {
            return Decision.Conflict($"nobody can tell whether this tenant is at another hub ({doubt}): only a comparison ends that");
        }
        if (tenant.DataGone is { } data)
        {
            return Decision.Conflict($"{DataText(data, tenant.Generation)}: restore it first (ADR 0016), and record the restore");
        }
        if (RestoredBy(newestFirst).Contains(subject))
        {
            return Decision.Conflict($"{subject} recorded the restore of generation {tenant.Generation}: another person resumes the tenant");
        }
        if (!SuspendedByOperator(newestFirst) || tenant.PurgeAfter is not null)
        {
            return Decision.Conflict("suspended by an approved offboarding, not by an operator");
        }
        return new Decision(ResultKind.Accepted, TenantStates.Provisioning, EventKinds.Resumed, OutboxKinds.Resume);
    }

    private static string HeldText(HeldPurge held) =>
        $"a purge of generation {held.Generation} is held: it is confirmed, or withdrawn by two people";

    /// <summary>
    /// Why there is no purge of this generation that waits for a person; null when there is one: the
    /// mark in the row, or an approved offboarding without a date.
    /// </summary>
    private static Decision? NoPurgeWaits(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State == TenantStates.Suspended && tenant.PurgeAfter is { } date)
        {
            return Decision.Conflict($"the purge of generation {tenant.Generation} is confirmed for {date.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}: it no longer waits for an answer");
        }
        return tenant.State != TenantStates.Suspended || (tenant.HeldPurge is null && !ApprovedPurge(newestFirst))
                ? Decision.Conflict("no purge of this tenant waits for a person")
            : tenant.Generation != generation ? Decision.Conflict($"the purge that waits is of generation {tenant.Generation}, not {generation}")
            : null;
    }

    /// <summary>The same for a withdrawal, which also reaches a purge that a person confirmed and that has not started.</summary>
    private static Decision? NothingToWithdraw(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst) =>
        tenant is { State: TenantStates.Suspended, PurgeAfter: not null } && tenant.Generation == generation && SuspensionEvent(newestFirst) == EventKinds.PurgeConfirmed
            ? null
            : NoPurgeWaits(tenant, generation, newestFirst);

    /// <summary>
    /// One offboarder confirms the purge of one tenant and one generation (platform recovery). It starts
    /// once the suspension is seen applied again: what the row said of that is as old as its backup.
    /// <para>
    /// A confirmation never brings a purge forward: the date is the one that the original approval fixed, or
    /// now if that has passed. When no copy knew the date, a whole grace period counts from now. While
    /// somebody asks to withdraw the purge, it is not confirmed.
    /// </para>
    /// </summary>
    public static Decision ConfirmPurge(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst, int graceDays, DateTimeOffset now)
    {
        if (NoPurgeWaits(tenant, generation, newestFirst) is { } refused)
        {
            return refused;
        }
        if (tenant!.PurgeWithdrawalBy is { } asked)
        {
            return Decision.Conflict($"{asked} asked to withdraw the purge of generation {generation}: a second person approves or refuses that first");
        }
        var notBefore = tenant.PurgeNotBefore ?? now.AddDays(graceDays);
        var from = notBefore > now ? notBefore : now;
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.PurgeConfirmed,
            Detail: new JsonObject { ["purgeAfter"] = from.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
            OnRow: t => t with { HeldPurge = null, PurgeNotBefore = null, PurgeAfter = from, SuspensionAppliedAt = null });
    }

    /// <summary>The first of the two people who withdraw a purge. From now on it does not start, also if it was confirmed.</summary>
    public static Decision RequestPurgeWithdrawal(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst, string subject) =>
        NothingToWithdraw(tenant, generation, newestFirst)
            ?? (tenant!.PurgeWithdrawalBy is { } asked
                ? Decision.Conflict($"{asked} already asked to withdraw the purge")
                : new Decision(ResultKind.Accepted, EventKind: EventKinds.PurgeWithdrawalRequested, OnRow: t => t with { PurgeWithdrawalBy = subject }));

    /// <summary>The second one, another subject. An ordinary suspension is left, which an operator may lift.</summary>
    public static Decision ApprovePurgeWithdrawal(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst, string approver) =>
        AnswerWithdrawal(tenant, generation, newestFirst, approver, EventKinds.PurgeWithdrawn,
            t => t with { HeldPurge = null, PurgeNotBefore = null, PurgeAfter = null, PurgeWithdrawalBy = null });

    /// <summary>The second one refuses: the purge waits for its confirmation, or for its date, as before.</summary>
    public static Decision RefusePurgeWithdrawal(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst, string refuser) =>
        AnswerWithdrawal(tenant, generation, newestFirst, refuser, EventKinds.PurgeWithdrawalRefused, t => t with { PurgeWithdrawalBy = null });

    private static Decision AnswerWithdrawal(Tenant? tenant, int generation, IReadOnlyList<(string Kind, string Subject)> newestFirst, string second, string eventKind, Func<Tenant, Tenant> onRow) =>
        NothingToWithdraw(tenant, generation, newestFirst)
            ?? (tenant!.PurgeWithdrawalBy is not { } requester ? Decision.Conflict("no open request to withdraw the purge")
                : string.Equals(requester, second, StringComparison.Ordinal) ? new Decision(ResultKind.SameSubject, Reason: "the one who answers must not be the one who asked")
                : new Decision(ResultKind.Accepted, EventKind: eventKind, OnRow: onRow));

    private static string DataText(string data, int generation) => data == TenantData.Gone
        ? $"the data of generation {generation} is gone"
        : $"nobody knows whether the data of generation {generation} is there";

    /// <summary>
    /// One offboarder records that the data of one tenant and one generation was restored. It is not the
    /// operator's: whoever may open the tenant does not also declare that its data is back.
    /// </summary>
    public static Decision RecordDataRestore(Tenant? tenant, int generation) =>
        tenant is null ? Decision.NotFound()
            : tenant.DataGone is null ? Decision.Conflict("no data of this tenant is missing")
            : tenant.Generation != generation ? Decision.Conflict($"the data that is missing is of generation {tenant.Generation}, not {generation}")
            : tenant.State != TenantStates.Suspended ? Decision.Conflict($"no restore is recorded in state {tenant.State}")
            : tenant.PurgeAfter is not null ? Decision.Conflict("a purge of this tenant is approved: it is withdrawn first")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.DataRestored, Detail: new JsonObject { ["dataWas"] = tenant.DataGone }, OnRow: t => t with { DataGone = null });

    /// <summary>
    /// Who recorded a restore of this generation since the tenant was last seen active, by the subject of their
    /// token: the same person has the same one in every token and with every role. None of them opens it.
    /// </summary>
    public static IReadOnlySet<string> RestoredBy(IEnumerable<(string Kind, string Subject)> newestFirst) =>
        newestFirst.TakeWhile(e => e.Kind != EventKinds.Ready).Where(e => e.Kind == EventKinds.DataRestored).Select(e => e.Subject).ToHashSet(StringComparer.Ordinal);

    /// <summary>The row after an accepted decision, for every registry. <paramref name="productApart"/>: <see cref="ProductLayout"/>.</summary>
    public static Tenant Apply(Tenant current, Decision decision, DateTimeOffset now, bool productApart = false)
    {
        var next = current.MoveTo(decision.NewState ?? current.State, decision.NewMovePhase ?? current.MovePhase, now);
        next = next with { Ring = decision.NewRing ?? current.Ring, PurgeAfter = decision.PurgeAfter ?? next.PurgeAfter };
        return WithProductBehind(current, decision.OnRow?.Invoke(next) ?? next, productApart);
    }

    /// <summary>
    /// Whether the tenant's current suspension was made by an operator: the
    /// newest of the events that start or end a suspension is a <c>suspended</c>, or the withdrawal of a purge,
    /// or the end of a move that left the tenant closed. A purge that waits is told by the row, not here.
    /// </summary>
    public static bool SuspendedByOperator(IEnumerable<(string Kind, string Subject)> newestFirst) =>
        SuspensionEvent(newestFirst) is EventKinds.Suspended or EventKinds.PurgeWithdrawn or EventKinds.MoveCalledOff or EventKinds.ArrivalOpened or EventKinds.TakenBack;

    /// <summary>Whether the current suspension comes from an offboarding that was approved, held or confirmed.</summary>
    public static bool ApprovedPurge(IEnumerable<(string Kind, string Subject)> newestFirst) =>
        SuspensionEvent(newestFirst) is { } kind && IsPurge(kind);

    /// <summary>The newest event that starts, ends or explains a suspension.</summary>
    private static string? SuspensionEvent(IEnumerable<(string Kind, string Subject)> newestFirst) =>
        newestFirst.Select(e => e.Kind).FirstOrDefault(k => k is EventKinds.Suspended or EventKinds.PurgeWithdrawn or EventKinds.Resumed
            or EventKinds.MoveCalledOff or EventKinds.ArrivalOpened or EventKinds.TakenBack || IsPurge(k));

    public static SuspensionOrigin OriginOf(Tenant tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst) =>
        tenant.State != TenantStates.Suspended ? SuspensionOrigin.None
        : SuspendedByOperator(newestFirst) ? SuspensionOrigin.Operator
        : ApprovedPurge(newestFirst) ? SuspensionOrigin.Purge
        : SuspensionOrigin.None;

    private static bool IsPurge(string kind) =>
        kind is EventKinds.OffboardingApproved or EventKinds.PurgeHeld or EventKinds.PurgeConfirmed;

    /// <summary>
    /// Takes back a request that nobody has approved, by any offboarder: nothing is deleted by it, and a tenant with
    /// an open request does not move.
    /// </summary>
    public static Decision WithdrawOffboardingRequest(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst) =>
        tenant is null ? Decision.NotFound()
            : OpenRequestSubject(tenant, newestFirst) is not { } requester ? Decision.Conflict("no open offboarding request")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.OffboardingRequestWithdrawn, Detail: new JsonObject { ["requestedBy"] = requester });

    /// <summary>
    /// The subject of the open offboarding request, read from the tenant's events
    /// of its current generation, newest first; null when none is open.
    /// <para>
    /// Once a tenant has left, the word means something else at this hub: before <c>taken</c> an order that is only
    /// written down, afterwards the copy that is left. Nobody approves a request that was made for another thing.
    /// </para>
    /// </summary>
    public static string? OpenRequestSubject(Tenant? tenant, IEnumerable<(string Kind, string Subject)> newestFirst)
    {
        var writtenDown = tenant?.State == TenantStates.Refused || (tenant?.State == TenantStates.Departed && tenant.HubMove is not { Taken: true });
        foreach (var (kind, subject) in newestFirst)
        {
            if (kind == (writtenDown ? EventKinds.OffboardingRequestedNotInForce : EventKinds.OffboardingRequested))
            {
                return subject;
            }
            if (kind is EventKinds.PurgeWithdrawn or EventKinds.OffboardingRequestWithdrawn or EventKinds.OffboardingApprovedNotInForce || IsPurge(kind)
                || (tenant?.State == TenantStates.Departed && kind is EventKinds.Departed or EventKinds.TakenReceived or EventKinds.TakenWithLowerMark)
                || (tenant?.State == TenantStates.Refused && kind == EventKinds.ArrivalRefused))
            {
                return null;
            }
        }
        return null;
    }
}

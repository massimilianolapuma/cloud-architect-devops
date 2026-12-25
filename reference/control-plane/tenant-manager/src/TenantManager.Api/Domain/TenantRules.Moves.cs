using System.Globalization;
using System.Text.Json.Nodes;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Domain;

/// <summary>What the target is told of a tenant before it comes. Nothing has a default: the source knows every value.</summary>
public sealed record ArrivalPlan(string Id, string DisplayName, string Env, string Tier, string Class, string Ring, string Cluster,
    string From, int SourceGeneration, string Build);

/// <summary>
/// The rules of a move between two hubs that never talk (ADR 0018), pure like the others. They hold for whoever
/// calls the API, in any order: a step that was killed is a step whose follower did not come. What is missing
/// or cannot be read refuses the step; it is never taken for equal, for absent, or for "no".
/// <para>
/// The row changes first and names the record to be said (<see cref="HubMove.Paper"/>); the record is stored;
/// then <see cref="RecordStored"/> goes on. So a kill in between leaves the tenant closed, and the same call
/// takes the step up again.
/// </para>
/// </summary>
public static partial class TenantRules
{
    // ---- at the source

    /// <summary>
    /// Stops the tenant for a move. The number of the stop goes up, so the lists of an earlier stop are worth
    /// nothing from here on.
    /// <para>
    /// What a rule of this hub reads in the row or in the events, and no record carries, would be forgotten at the
    /// target. So a tenant for which there is such a thing does not move until it is settled here.
    /// </para>
    /// <para>
    /// <paramref name="atLeast"/>: the service gives the seconds since a fixed day. A registry that was brought back
    /// has forgotten its last stops, and a number that was used before would make the lists of that stop count again.
    /// </para>
    /// </summary>
    public static Decision StopForMove(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst, int atLeast = 1)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.DataGone is { } data)
        {
            return Decision.Conflict($"{DataText(data, tenant.Generation)}: its empty database would look equal at both hubs. Restore it first (ADR 0016), and record the restore");
        }
        if (RestoredBy(newestFirst) is { Count: > 0 } restorers)
        {
            return Decision.Conflict($"{string.Join(", ", restorers.Order(StringComparer.Ordinal))} recorded a restore of this tenant, and the target would not know who may not open it: "
                + "another person resumes it here first, and it moves once it was ready again");
        }
        if (OpenRequestSubject(tenant, newestFirst) is { } requester)
        {
            return Decision.Conflict(OpenRequestText(requester));
        }
        if (tenant.State is not (TenantStates.Ready or TenantStates.Suspended))
        {
            return Decision.Conflict($"a tenant is stopped for a move from ready or suspended, not from {tenant.State}");
        }
        if (tenant.MovePhase is not null)
        {
            return Decision.Conflict("a change of tier of this tenant has not ended");
        }
        if (tenant.State == TenantStates.Suspended && (IsBeingOffboarded(tenant) || !SuspendedByOperator(newestFirst)))
        {
            return Decision.Conflict("the tenant is being offboarded: it does not move");
        }
        var stop = Math.Max((tenant.HubMove?.Stop ?? 0) + 1, atLeast);
        if (stop > MoveText.MadeInLimit)
        {
            return Decision.Conflict(NoNumberLeft);
        }
        var mark = tenant.State == TenantStates.Suspended ? ClosedMarks.Suspended : ClosedMarks.None;
        return new Decision(ResultKind.Accepted, TenantStates.Departing, EventKinds.MoveStopped, OutboxKinds.Move,
            Detail: new JsonObject { ["stop"] = stop, ["closed"] = mark }, OnRow: t => t with { HubMove = new HubMove { Stop = stop, Rehearsal = t.HubMove?.Rehearsal ?? 0, Mark = mark } });
    }

    /// <summary>Calls the move off, before the departure. An order that came meanwhile keeps the tenant closed.</summary>
    public static Decision CallOffMove(Tenant? tenant)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Departing)
        {
            return Decision.Conflict(tenant.State == TenantStates.Departed
                ? WhyNoResumeInAMove(tenant)
                : $"no stop for a move to call off: the tenant is {tenant.State}");
        }
        var closed = tenant.DataGone is not null ? ClosedMarks.Highest(MoveOf(tenant).Mark, ClosedMarks.Suspended) : MoveOf(tenant).Mark;
        return Opened(tenant, closed, EventKinds.MoveCalledOff, hasDeparted: false, purgeAfter: null, why: "called off");
    }

    /// <summary>
    /// Asks for a rehearsal: a Job makes lists and files from one snapshot while the tenant works. It changes no
    /// state and stops nothing. Rehearsals have a counter of their own, which never goes back either.
    /// </summary>
    public static Decision StartRehearsal(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst, int atLeast = 1)
    {
        if (WhyNoRehearsal(tenant, newestFirst) is { } refused)
        {
            return refused;
        }
        var number = Math.Max((tenant!.HubMove?.Rehearsal ?? 0) + 1, atLeast);
        if (number > MoveText.MadeInLimit)
        {
            return Decision.Conflict(NoNumberLeft);
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.RehearsalAsked, OutboxKind: OutboxKinds.Move, Detail: new JsonObject { ["rehearsal"] = number },
            OnRow: t => t with { HubMove = (t.HubMove ?? new HubMove()) with { Rehearsal = number, Rehearsing = true } });
    }

    /// <summary>Only a clock that was wrong by decades comes here. A record could not hold the next number, so the tenant is not stopped for nothing.</summary>
    private const string NoNumberLeft = "no number is left for a stop or a rehearsal of this generation: the clock of this service was far ahead once";

    /// <summary>The Job of the rehearsal, and its account, go away.</summary>
    public static Decision EndRehearsal(Tenant? tenant) => tenant is null ? Decision.NotFound()
        : tenant.HubMove is not { Rehearsing: true } move ? Decision.Conflict("no rehearsal of this tenant runs")
        : new Decision(ResultKind.Accepted, EventKind: EventKinds.RehearsalEnded, OutboxKind: OutboxKinds.Move, Detail: new JsonObject { ["rehearsal"] = move.Rehearsal },
            OnRow: t => t with { HubMove = move with { Rehearsing = false } });

    private static Decision? WhyNoRehearsal(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst) =>
        tenant is null ? Decision.NotFound()
            : tenant.DataGone is { } data ? Decision.Conflict($"{DataText(data, tenant.Generation)}: there is nothing to rehearse with")
            : tenant.State == TenantStates.Ready || (tenant.State == TenantStates.Suspended && !IsBeingOffboarded(tenant) && SuspendedByOperator(newestFirst)) ? null
            : Decision.Conflict($"a move is rehearsed with a tenant that is ready, or suspended by an operator, not {tenant.State}");

    /// <summary>
    /// Whether the source takes an <c>arrival</c> into its store: only one with a generation above every one that this
    /// store has for the id, whoever gave it. So a name in the store is of one move, and the moves follow each other
    /// there. The answer names the highest one, so that the target can prepare another above it.
    /// <para>
    /// And not far above it: a number is stored once and for good, and every later one has to be higher. One that a
    /// target signs by mistake, or on purpose, must not use them all, or the tenant could never move again.
    /// </para>
    /// </summary>
    public static string? WhyNotThisNumber(int generation, int highest) => generation > highest + MaxStep + 1
        ? $"generation {generation} is more than {MaxStep + 1} above {highest}, the highest that this hub has used or seen for this id: nothing is stored. Two people look at both hubs' numbers first"
        : generation > highest ? null
        : $"generation {generation} is not above {highest}, the highest that this hub has used or seen for this id: the target refuses that arrival, and prepares another with sourceGeneration {highest}";

    /// <summary>
    /// The record <c>copied</c> of this very stop, or of the rehearsal that runs. It is made of the result of the Job
    /// with that number and of nothing else, changes no state and gives no right.
    /// </summary>
    public static (MoveRecord? Record, Decision? Refused) CopiedOf(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst, MadeIn madeIn,
        MoveRecord? arrival, IReadOnlyList<MoveJob> jobs, string hub)
    {
        if (tenant is null)
        {
            return (null, Decision.NotFound());
        }
        var move = tenant.HubMove;
        if (madeIn.Rehearsal)
        {
            if (WhyNoRehearsal(tenant, newestFirst) is { } refused)
            {
                return (null, refused);
            }
            if (move is not { Rehearsing: true } || move.Rehearsal != madeIn.Number)
            {
                return (null, Decision.Conflict($"rehearsal {madeIn.Number} does not run"));
            }
        }
        else if (tenant.State != TenantStates.Departing || move!.Stop != madeIn.Number)
        {
            return (null, Decision.Conflict($"the tenant is not in stop {madeIn.Number}: what was made in a stop that is over is worth nothing"));
        }
        if (tenant.DataGone is { } data)
        {
            return (null, Decision.Conflict($"{DataText(data, tenant.Generation)}: there is nothing to move"));
        }
        if (WhyNotThisArrival(arrival, tenant, hub) is { } other)
        {
            return (null, Decision.Conflict(other));
        }
        var (line, why) = LineOf(jobs, tenant, madeIn);
        if (line is null)
        {
            return (null, Decision.Conflict(why!));
        }
        var closed = tenant.State == TenantStates.Suspended ? ClosedMarks.Suspended : tenant.State == TenantStates.Departing ? move!.Mark : ClosedMarks.None;
        return (new MoveRecord(RecordKinds.Copied, hub, arrival!.Target, tenant.Env, tenant.Id, arrival.Generation, closed)
        {
            Left = tenant.Generation, MadeIn = madeIn, Result = line.Hash,
        }, null);
    }

    /// <summary>
    /// The tenant leaves: only with the lists that a Job made in this stop with everything closed, whose files a
    /// stored <c>copied</c> of this stop names, and only to the hub and generation of an <c>arrival</c> that this hub
    /// has stored.
    /// </summary>
    public static Decision Depart(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst, MoveRecord? arrival, MoveRecord? copied,
        IReadOnlyList<MoveJob> jobs, string? build, string hub)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Departing)
        {
            return Decision.Conflict($"a tenant departs once it is stopped for a move, not from {tenant.State}");
        }
        if (tenant.DataGone is { } data)
        {
            return Decision.Conflict($"{DataText(data, tenant.Generation)}: it does not depart");
        }
        var move = MoveOf(tenant);
        if (move.Mark == ClosedMarks.Offboarding || IsBeingOffboarded(tenant))
        {
            return Decision.Conflict("the tenant is being offboarded: it does not depart");
        }
        if (OpenRequestSubject(tenant, newestFirst) is { } requester)
        {
            return Decision.Conflict(OpenRequestText(requester));
        }
        if (WhyNotThisArrival(arrival, tenant, hub) is { } other)
        {
            return Decision.Conflict(other);
        }
        if (!MoveText.IsHash(build))
        {
            return Decision.Conflict("nobody can tell which build the tenant ran: the departure has to name it");
        }
        var stop = MadeIn.Stop(move.Stop);
        var (line, why) = LineOf(jobs, tenant, stop);
        if (line is null)
        {
            return Decision.Conflict(why!);
        }
        if (copied is null)
        {
            return Decision.Conflict($"no `copied` of {stop} is in the store: the target could open no file of it");
        }
        if (NotThisMove(copied, RecordKinds.Copied, tenant, hub, arrival!.Target, arrival.Generation) is { } foreign)
        {
            return Decision.Conflict(foreign);
        }
        if (copied.MadeIn != stop || copied.Left != tenant.Generation || copied.Result != line.Hash)
        {
            return Decision.Conflict($"the `copied` is of {copied.MadeIn}, or names another result than the Job of {stop} gives now: a new stop makes both again");
        }
        var paper = new MoveRecord(RecordKinds.Departure, hub, arrival.Target, tenant.Env, tenant.Id, arrival.Generation, move.Mark)
        {
            Left = tenant.Generation, Tier = tenant.Tier, Class = tenant.Class, Ring = tenant.Ring, Build = build, Lists = line.Lists, Result = line.Hash,
        };
        return new Decision(ResultKind.Accepted, TenantStates.Departed, EventKinds.Departed, OutboxKinds.Move,
            Detail: DetailOf(paper), OnRow: t => t with
            {
                HubMove = new HubMove
                {
                    Stop = move.Stop, Rehearsal = move.Rehearsal, Mark = move.Mark, Hub = arrival.Target, HubGeneration = arrival.Generation, Paper = paper.Render(), HasDeparted = true,
                },
            });
    }

    private static string? WhyNotThisArrival(MoveRecord? arrival, Tenant tenant, string hub) =>
        arrival is null ? "no `arrival` of the target is in the store: it has to be there first"
        : NotThisMove(arrival, RecordKinds.Arrival, tenant, source: hub, target: arrival.Target, arrival.Generation)
            ?? (arrival.Generation <= tenant.Generation
                ? $"the target gave generation {arrival.Generation}, which is not above {tenant.Generation}, the one here: it refuses that arrival and prepares another"
                : null);

    private static string OpenRequestText(string requester) =>
        $"{requester} asked to offboard this tenant, and the target would not know: another offboarder approves that, or one of them withdraws the request";

    /// <summary>
    /// The source takes a departed tenant back, with a refusal of this very move and with nothing else. The tenant
    /// is suspended, whatever it was: a person resumes it, and sees which orders were given meanwhile.
    /// </summary>
    public static Decision TakeBack(Tenant? tenant, MoveRecord? refusal, MoveRecord? taken, string hub, DateTimeOffset now)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Departed)
        {
            return Decision.Conflict($"only a departed tenant is taken back, not one in state {tenant.State}");
        }
        var move = MoveOf(tenant);
        if (refusal is null)
        {
            return Decision.Conflict($"no `refused` for generation {move.HubGeneration} at {move.Hub} is in the store: without it the tenant is not taken back");
        }
        if (NotThisMove(refusal, RecordKinds.Refused, tenant, hub, move.Hub, move.HubGeneration) is { } other)
        {
            return Decision.Conflict(other);
        }
        if (taken is not null || move.Taken)
        {
            return Decision.Conflict($"`taken` for generation {move.HubGeneration} is there too: one move has one answer. The tenant stays closed here, and somebody asks at {move.Hub}");
        }
        if (refusal.Departure != MoveRecord.NoDeparture && refusal.Departure != MoveText.Digest(move.Paper ?? ""))
        {
            return Decision.Conflict("the refusal answers another departure");
        }
        var mark = ClosedMarks.Highest(ClosedMarks.Highest(move.Mark, refusal.Closed), ClosedMarks.Suspended);
        var ordered = ClosedMarks.Highest(move.Mark, refusal.Closed);
        return Opened(tenant, mark, EventKinds.TakenBack, hasDeparted: false, purgeAfter: null, why: $"offboarding ordered during the move to {move.Hub}", now: now, ordered: ordered);
    }

    /// <summary>The target has the tenant for good: the copy here may be purged, when two people ask for it.</summary>
    public static Decision TakenArrived(Tenant? tenant, MoveRecord taken, MoveRecord? refusal, string hub)
    {
        if (WhyNotForThisDeparture(tenant, taken, hub) is { } refused)
        {
            return refused;
        }
        var move = MoveOf(tenant!);
        if (refusal is not null)
        {
            return Decision.Conflict($"`refused` for generation {move.HubGeneration} is there too: one move has one answer. The tenant stays closed here");
        }
        if (taken.Departure != MoveText.Digest(move.Paper ?? ""))
        {
            return Decision.Conflict("this `taken` answers another departure");
        }
        var late = ClosedMarks.Rank(taken.Closed) < ClosedMarks.Rank(move.Mark);
        return new Decision(ResultKind.Accepted, EventKind: late ? EventKinds.TakenWithLowerMark : EventKinds.TakenReceived,
            Detail: new JsonObject { ["hub"] = move.Hub, ["generation"] = move.HubGeneration, ["closedThere"] = taken.Closed, ["closedHere"] = move.Mark },
            OnRow: t => t with { HubMove = move with { Taken = true } });
    }

    /// <summary>Whether an answer of a target is one to the departure in the row; also asked before it is stored, because a name in the store is given once.</summary>
    public static Decision? WhyNotForThisDeparture(Tenant? tenant, MoveRecord answer, string hub) =>
        tenant is null ? Decision.NotFound()
            : tenant.State != TenantStates.Departed ? Decision.Conflict($"no departure waits for an answer: the tenant is {tenant.State}")
            : NotThisMove(answer, answer.Kind, tenant, hub, MoveOf(tenant).Hub, MoveOf(tenant).HubGeneration) is { } other ? Decision.Conflict(other)
            : null;

    /// <summary>
    /// The purge of the copy that a taken tenant left at the source, once the date that two offboarders fixed has
    /// come. The mark `departed` alone deletes nothing.
    /// </summary>
    public static Decision StartPurgeAfterMove(Tenant? tenant, DateTimeOffset now)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Departed)
        {
            return Decision.Conflict($"no copy of a departed tenant to purge: the tenant is {tenant.State}");
        }
        var move = MoveOf(tenant);
        return !move.Taken ? Decision.Conflict($"no `taken` of {move.Hub}: the copy here may be the only one")
            : move.PurgeAfter is not { } date ? Decision.Conflict("no approved offboarding of the copy that is left here: two offboarders ask for it")
            : now < date ? Decision.Conflict($"the purge of the copy starts on {Date(date)}")
            : new Decision(ResultKind.Accepted, TenantStates.Deleting, EventKinds.PurgeStarted, OutboxKinds.Purge,
                Detail: new JsonObject { ["purgeAfter"] = date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), ["movedTo"] = move.Hub });
    }

    /// <summary>
    /// The first of two offboarders who end the grace period of the copy that a taken tenant left here, so that a
    /// return does not wait for it. The tenant lives at the other hub: this copy is no way back. For no other tenant.
    /// </summary>
    public static Decision AskCopyGraceEnd(Tenant? tenant, int generation, string subject, string reason) =>
        WhyNoCopyGrace(tenant, generation) ?? (MoveOf(tenant!).GraceEndAskedBy is { } asked
            ? Decision.Conflict($"{asked} asked for it already: another offboarder approves it")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.CopyGraceEndAsked, Reason: CopyText(tenant!), Detail: new JsonObject { ["reason"] = reason, ["tenantIsAt"] = MoveOf(tenant!).Hub },
                OnRow: t => t with { HubMove = MoveOf(t) with { GraceEndAskedBy = subject, GraceEndReason = reason } }));

    /// <summary>The second one, another person: the copy may be purged from now on.</summary>
    public static Decision EndCopyGrace(Tenant? tenant, int generation, string approver, DateTimeOffset now) =>
        WhyNoCopyGrace(tenant, generation) ?? (MoveOf(tenant!).GraceEndAskedBy is not { } asked ? Decision.Conflict("nobody asked to end the grace period of the copy")
            : string.Equals(asked, approver, StringComparison.Ordinal) ? new Decision(ResultKind.SameSubject, Reason: "the approver must not be the one who asked")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.CopyGraceEnded, Reason: CopyText(tenant!),
                Detail: new JsonObject { ["askedBy"] = asked, ["reason"] = MoveOf(tenant!).GraceEndReason, ["tenantIsAt"] = MoveOf(tenant!).Hub },
                OnRow: t => t with { HubMove = MoveOf(t) with { PurgeAfter = now } }));

    private static Decision? WhyNoCopyGrace(Tenant? tenant, int generation) =>
        tenant is null ? Decision.NotFound()
            : tenant.State != TenantStates.Departed ? Decision.Conflict($"only the copy of a departed tenant is purged without its grace period, and the tenant is {tenant.State}")
            : !MoveOf(tenant).Taken ? Decision.Conflict($"no `taken` of {MoveOf(tenant).Hub}: the copy here may be the only one")
            : tenant.Generation != generation ? Decision.Conflict($"the copy here is of generation {tenant.Generation}, not {generation}")
            : null;

    private static string CopyText(Tenant tenant) => $"this is about the copy that is left here, not about the tenant, which is at {MoveOf(tenant).Hub}";

    // ---- at the target

    /// <summary>
    /// Prepares a tenant that comes from another hub, under a generation above both hubs' numbers. Until its
    /// <c>arrival</c> is stored only the key pair of the move is made, which opens nothing by itself. Never over a
    /// tenant that lives here, nor over a copy: that of a tenant that departed is purged and seen gone first, and so
    /// is that of an arrival that ended. An old database has the name that the new one needs.
    /// </summary>
    public static Decision Arrive(Tenant? current, ArrivalPlan plan, string hub, DateTimeOffset now, int highestStored = 0)
    {
        var own = Math.Max(current?.Generation ?? 0, highestStored);
        var why = plan.From == hub ? "a tenant does not arrive from its own hub"
            : plan.SourceGeneration is < 1 or >= HubMove.MaxGeneration ? "not a generation that the source can have"
            // A number is used for good, here and at every hub that the tenant goes to. A slip must not use them all.
            : plan.SourceGeneration > own + MaxStep ? $"sourceGeneration {plan.SourceGeneration} is more than {MaxStep} above {own}, the highest here: look at it again"
            : !MoveText.IsHash(plan.Build) ? "build is not the digest of a product chart"
            : (TenantClasses.Refusal(plan.Class, plan.Tier) ?? Rings.Refusal(plan.Class, plan.Tier, plan.Ring)) is { } refusal ? refusal
            : current?.State switch
            {
                null or TenantStates.Deleted => null,
                TenantStates.Refused => !MoveOf(current).Stored ? "the `refused` of its last arrival is not in the store yet"
                    : !MoveOf(current).ArrivalGone ? "nobody has seen yet that the copy and the key pair of its last arrival are gone"
                    : null,
                TenantStates.Departed when !MoveOf(current).Taken => $"it departed to {MoveOf(current).Hub}, and that move has no answer yet",
                TenantStates.Departed => $"the copy that it left here is not purged: two offboarders end its grace period, and the tenant arrives once the copy is seen gone ({TenantStates.Deleted})",
                _ => $"a tenant with this id is {current.State} here",
            };
        var generation = Math.Max(own, Math.Max(plan.SourceGeneration, 0)) + 1;
        why ??= generation > HubMove.MaxGeneration ? "no generation is left for this id" : null;
        if (why is not null)
        {
            return Decision.Conflict(why);
        }
        var row = new Tenant(plan.Id, plan.DisplayName, plan.Env, plan.Tier, plan.Cluster, TenantStates.Arriving, generation, now)
        {
            Class = plan.Class,
            Ring = plan.Ring,
            HubMove = new HubMove { Hub = plan.From, HubGeneration = plan.SourceGeneration, Build = plan.Build, HasDeparted = current?.HubMove?.HasDeparted ?? false },
        };
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalPrepared, OutboxKind: OutboxKinds.Move,
            Detail: new JsonObject { ["from"] = plan.From, ["generationThere"] = plan.SourceGeneration, ["build"] = plan.Build }, NewRow: row);
    }

    /// <summary>How far a typed generation may be above every one that this hub knows for the id.</summary>
    public const int MaxStep = 1000;

    /// <summary>Whether the row is this very preparation, still without its record: then the same call goes on with it, with the same generation and the same pair.</summary>
    public static bool IsPrepared(Tenant? row, ArrivalPlan plan) =>
        row is { State: TenantStates.Arriving, HubMove: { Paper: null } move } && move.Hub == plan.From && move.HubGeneration == plan.SourceGeneration && move.Build == plan.Build
        && row.DisplayName == plan.DisplayName && row.Env == plan.Env && row.Tier == plan.Tier && row.Class == plan.Class && row.Ring == plan.Ring && row.Cluster == plan.Cluster;

    /// <summary>
    /// The public half of the pair of this move, which <c>arrival</c> carries to the source: the one that the Job
    /// here says it has made. What a caller names is only compared with it.
    /// </summary>
    public static Decision GiveArrivalKey(Tenant? tenant, IReadOnlyList<MoveJob> jobs, string? named, string hub)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Arriving)
        {
            return Decision.Conflict($"the tenant is not arriving but {tenant.State}");
        }
        var move = MoveOf(tenant);
        if (move.Paper is not null)
        {
            return Decision.Conflict("the `arrival` of this generation has its key already");
        }
        var keys = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == MoveJobModes.Pair && j.Succeeded).Select(j => j.Result?.PublicKey).Distinct().ToList();
        if (keys is not [var key] || !MoveRecord.IsPublicKey(key))
        {
            return Decision.Conflict(keys.Count == 0 ? $"no key pair yet: no Job of mode `{MoveJobModes.Pair}` has succeeded for generation {tenant.Generation}"
                : keys.Count > 1 ? "the Jobs name different keys: this arrival has more than one pair"
                : "what the Job says is not the public half of an RSA pair of 4096 bits");
        }
        if (named is not null && named != key)
        {
            return Decision.Conflict("the key in the call is not the one that OpenBao holds here");
        }
        var paper = new MoveRecord(RecordKinds.Arrival, move.Hub!, hub, tenant.Env, tenant.Id, tenant.Generation, move.Mark) { Build = move.Build, Key = key };
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalKeyGiven, Detail: DetailOf(paper),
            OnRow: t => t with { HubMove = move with { Paper = paper.Render() } });
    }

    /// <summary>
    /// The target may open the files that this record names, and does so in the Job that is rendered from its own
    /// tenant file. Nobody is opened by it. The highest stop counts, and never a lower one again; a rehearsal has a
    /// place of its own and counts for nothing else.
    /// </summary>
    public static Decision TakeCopied(Tenant? tenant, MoveRecord copied, string hub)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Arriving || MoveOf(tenant) is not { Stored: true, Accepted: false } move)
        {
            return Decision.Conflict($"no arrival waits for files: the tenant is {tenant.State}, or its `arrival` is not stored, or it is accepted");
        }
        if (NotThisMove(copied, RecordKinds.Copied, tenant, move.Hub, hub, tenant.Generation) is { } other)
        {
            return Decision.Conflict(other);
        }
        if (copied is not { MadeIn: { } madeIn, Left: { } left, Result: { } result })
        {
            return Decision.Conflict("the record does not say which files it names");
        }
        if (move.Left is { } before && before != left)
        {
            return Decision.Conflict($"an earlier `copied` was of generation {before} at the source, and this one is of {left}");
        }
        if ((madeIn.Rehearsal ? move.RehearsalRun : move.CopiedStop) >= madeIn.Number)
        {
            return Decision.Conflict($"{(madeIn.Rehearsal ? $"rehearsal {move.RehearsalRun}" : $"stop {move.CopiedStop}")} is in use already, and {madeIn} is not later");
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.CopiedTaken, OutboxKind: OutboxKinds.Move, Detail: DetailOf(copied),
            OnRow: t => t with
            {
                HubMove = madeIn.Rehearsal
                    ? move with { Left = left, RehearsalCopied = result, RehearsalRun = madeIn.Number }
                    : move with { Left = left, Copied = result, CopiedStop = madeIn.Number },
            });
    }

    /// <summary>
    /// The point of no return, first half: the departure is for this hub, generation and build, and the lists that
    /// the Job here made of the loaded data are its lists. The product starts only when <c>taken</c> is stored.
    /// </summary>
    public static Decision Accept(Tenant? tenant, MoveRecord? departure, MoveRecord? refusal, IReadOnlyList<MoveJob> jobs, string hub)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Arriving)
        {
            return Decision.Conflict($"the tenant is not arriving but {tenant.State}");
        }
        var move = MoveOf(tenant);
        if (move.Accepted)
        {
            return Decision.Conflict("accepted already");
        }
        if (!move.Stored)
        {
            return Decision.Conflict("the `arrival` of this generation is not in the store");
        }
        if (refusal is not null)
        {
            return Decision.Conflict($"a `refused` for generation {tenant.Generation} is in the store: this arrival has ended");
        }
        if (departure is null)
        {
            return Decision.Conflict($"no `departure` for generation {tenant.Generation} is in the store");
        }
        if (NotThisMove(departure, RecordKinds.Departure, tenant, move.Hub, hub, tenant.Generation) is { } other)
        {
            return Decision.Conflict(other);
        }
        if (departure.Build is null || move.Build is null || departure.Build != move.Build)
        {
            return Decision.Conflict($"the source ran build {departure.Build ?? "unknown"} and this arrival was prepared with {move.Build ?? "unknown"}: refuse it, and prepare another with the right one");
        }
        if (departure.Tier != tenant.Tier || departure.Class != tenant.Class)
        {
            return Decision.Conflict($"the tenant is {departure.Class} and {departure.Tier} at the source, and this arrival was prepared as {tenant.Class} and {tenant.Tier}: refuse it, and prepare another");
        }
        if (move.Copied is null)
        {
            return Decision.Conflict("no `copied` of a stop has come: nothing signed names the files that were loaded here");
        }
        if (departure.Result is null || departure.Result != move.Copied || departure.Left != move.Left)
        {
            return Decision.Conflict($"the departure names other files than the `copied` of stop {move.CopiedStop}, the last one that came here");
        }
        var (lists, why) = LoadedLists(jobs, tenant, move.Copied);
        if (lists is null)
        {
            return Decision.Conflict(why!);
        }
        if (departure.Lists is null || departure.Lists != lists)
        {
            return Decision.Conflict("the lists of the loaded data are not those of the departure");
        }
        var mark = ClosedMarks.Highest(move.Mark, departure.Closed);
        var paper = new MoveRecord(RecordKinds.Taken, move.Hub!, hub, tenant.Env, tenant.Id, tenant.Generation, mark) { Departure = departure.Digest };
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalAccepted, Detail: DetailOf(paper),
            OnRow: t => t with { Ring = departure.Ring!, HubMove = move with { Mark = mark, Accepted = true, Stored = false, Paper = paper.Render() } });
    }

    /// <summary>The target gives the tenant back, instead of accepting it. Its copy and its key pair are gone before the record is signed.</summary>
    public static Decision Refuse(Tenant? tenant, MoveRecord? departure, string hub)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Arriving)
        {
            return Decision.Conflict($"only an arrival is refused, and the tenant is {tenant.State}");
        }
        var move = MoveOf(tenant);
        if (move.Accepted)
        {
            return Decision.Conflict("the departure is accepted: from here only a second move brings the tenant back");
        }
        if (departure is not null && NotThisMove(departure, RecordKinds.Departure, tenant, move.Hub, hub, tenant.Generation) is { } other)
        {
            return Decision.Conflict(other);
        }
        var paper = new MoveRecord(RecordKinds.Refused, move.Hub!, hub, tenant.Env, tenant.Id, tenant.Generation, move.Mark)
        {
            Departure = departure?.Digest ?? MoveRecord.NoDeparture,
        };
        return new Decision(ResultKind.Accepted, TenantStates.Refused, EventKinds.ArrivalRefused, OutboxKinds.Move, Detail: DetailOf(paper),
            OnRow: t => t with { HubMove = move with { Paper = paper.Render(), Stored = false, ArrivalGone = false } });
    }

    /// <summary>Somebody looked, and nothing is left of an arrival that ended. Null is no answer.</summary>
    public static Decision ArrivalSeenGone(Tenant? tenant, bool? gone) =>
        tenant is null ? Decision.NotFound()
            : tenant.State != TenantStates.Refused || MoveOf(tenant).ArrivalGone ? Decision.Conflict($"no ended arrival to look for: the tenant is {tenant.State}")
            : gone != true ? Decision.Conflict($"the copy and the key pair of generation {tenant.Generation} are {(gone is null ? "not known to be" : "not")} gone. Ask again")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalGone, OnRow: t => t with { HubMove = MoveOf(t) with { ArrivalGone = true } });

    /// <summary>
    /// A refusal of this generation is in the hub's own store, whoever signed it: two people may have shut this hub
    /// out and given the tenant back. The arrival ends, also when it was accepted and <c>taken</c> is not stored.
    /// </summary>
    public static Decision EndArrival(Tenant? tenant, MoveRecord refusal, string hub)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        var move = tenant.HubMove;
        if (move is null || !(tenant.State == TenantStates.Arriving || (tenant.State == TenantStates.Refused && !move.Stored)))
        {
            return Decision.Conflict($"no arrival to end: the tenant is {tenant.State}");
        }
        if (NotThisMove(refusal, RecordKinds.Refused, tenant, move.Hub, hub, tenant.Generation) is { } other)
        {
            return Decision.Conflict(other);
        }
        return new Decision(ResultKind.Accepted, TenantStates.Refused, EventKinds.ArrivalRefused, OutboxKinds.Move, Detail: DetailOf(refusal),
            OnRow: t => t with { HubMove = move with { Accepted = false, Paper = refusal.Render(), Stored = true, ArrivalGone = tenant.State == TenantStates.Refused && move.ArrivalGone, Mark = ClosedMarks.Highest(move.Mark, refusal.Closed) } });
    }

    // ---- at both

    /// <summary>
    /// The record that the row has to say is in the hub's own store. For <c>arrival</c>: now a database is made for
    /// the tenant. For <c>taken</c>: now the tenant opens, or stays closed as its marks say.
    /// </summary>
    public static Decision RecordStored(Tenant? tenant, string paper, DateTimeOffset now)
    {
        if (tenant?.HubMove is not { Paper: not null, Stored: false } move || !TenantStates.IsOfMove(tenant.State) || move.Paper != paper)
        {
            return Decision.Conflict("the row waits for no such record");
        }
        var detail = DetailOf(MoveRecord.Parse(paper));
        if (tenant.State == TenantStates.Arriving && move.Accepted)
        {
            return Opened(tenant, move.Mark, EventKinds.ArrivalOpened, hasDeparted: false, move.PurgeAfter, $"offboarding ordered at {move.Hub} or during the move", now: now, detail: detail);
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.RecordStored, OutboxKind: tenant.State == TenantStates.Arriving ? OutboxKinds.Move : null,
            Detail: detail, OnRow: t => t with { HubMove = move with { Stored = true } });
    }

    /// <summary>What the tenant file calls the state. An arrival is `prepared` until its record is stored: then only the key pair is made.</summary>
    public static string FileWord(Tenant tenant) => tenant.State == TenantStates.Arriving && MoveOf(tenant) is { Stored: false, Accepted: false } ? Prepared : tenant.State;

    public const string Prepared = "prepared";

    /// <summary>Whether a tenant file may hold this word as its move between hubs.</summary>
    public static bool IsFileWord(string? move) => move == Prepared || (move is not null && TenantStates.IsOfMove(move));

    /// <summary>
    /// Why an id is not onboarded as new; null when it may be. The right to onboard is with one hub: the first one,
    /// then the hub to which the last list of ids was given. An id on a list that came from another hub is that
    /// hub's, unless it arrived here since and was deleted here.
    /// </summary>
    public static string? WhyNotOnboard(Tenant? existing, string id, IReadOnlyList<IdList> lists, string hub, string onboardsFirst)
    {
        var holder = onboardsFirst;
        for (var i = 0; i < lists.Count; i++)
        {
            if (lists[i].Number != i + 1 || lists[i].Source != holder)
            {
                return $"the lists of ids in the store do not follow each other at number {i + 1}: nobody can tell which hub onboards";
            }
            holder = lists[i].Target;
        }
        if (holder != hub)
        {
            return lists.Count == 0
                ? $"new customers are onboarded at {holder}: this hub has no list of its ids"
                : $"the list of ids {lists.Count} is signed: new customers are onboarded at {holder}";
        }
        if (existing?.HubMove?.HasDeparted == true)
        {
            return "this id has departed from this hub: it comes back only as an arrival";
        }
        return existing is null && lists.FirstOrDefault(l => l.Source != hub && l.Ids.Contains(id, StringComparer.Ordinal)) is { } its
            ? $"this id is on the list of {its.Source}: it is not a new one"
            : null;
    }

    /// <summary>
    /// What the registry asks again in its own transaction, where nothing can come in between; null when it may.
    /// </summary>
    public static string? WhyNotInsert(Tenant? existing, int idListsSeen, int idListsSigned) =>
        idListsSigned > idListsSeen ? "this hub has signed the list of its ids: it onboards nobody"
        : existing?.State == TenantStates.Deleted && existing.HubMove?.HasDeparted == true ? "this id has departed from this hub: it comes back only as an arrival"
        : null;

    /// <summary>
    /// An order to close is written down in every state. It is accepted only where it holds; where the tenant is at
    /// the other hub the answer says so, and so do the row, the event and the API.
    /// </summary>
    private static Decision SuspendInAMove(Tenant tenant)
    {
        var move = MoveOf(tenant);
        var elsewhere = WhereItIsNot(tenant);
        if (ClosedMarks.Rank(move.Mark) >= ClosedMarks.Rank(ClosedMarks.Suspended))
        {
            return Decision.Conflict(elsewhere ?? $"it is ordered closed already ({move.Mark}), and the move carries that");
        }
        return new Decision(elsewhere is null ? ResultKind.Accepted : ResultKind.NotInForce, EventKind: elsewhere is null ? EventKinds.Suspended : EventKinds.SuspensionNotInForce,
            Reason: elsewhere ?? OnlyFromTheOpening(tenant), Detail: elsewhere is null ? null : new JsonObject { ["tenantIsAt"] = move.Hub },
            OnRow: t => t with { HubMove = move with { Mark = ClosedMarks.Suspended } });
    }

    private static Decision ApproveOffboardingInAMove(Tenant tenant, DateTimeOffset purgeAfter)
    {
        var move = MoveOf(tenant);
        if (IsAboutTheCopy(tenant))
        {
            return new Decision(ResultKind.Accepted, EventKind: EventKinds.OffboardingApproved, Reason: CopyText(tenant), Detail: new JsonObject { ["copyOf"] = tenant.Generation, ["tenantIsAt"] = move.Hub },
                OnRow: t => t with { HubMove = move with { PurgeAfter = purgeAfter } });
        }
        var elsewhere = WhereItIsNot(tenant);
        return new Decision(elsewhere is null ? ResultKind.Accepted : ResultKind.NotInForce, EventKind: elsewhere is null ? EventKinds.OffboardingApproved : EventKinds.OffboardingApprovedNotInForce,
            Reason: elsewhere ?? OnlyFromTheOpening(tenant), Detail: elsewhere is null ? null : new JsonObject { ["tenantIsAt"] = move.Hub },
            OnRow: t => t with { HubMove = move with { Mark = ClosedMarks.Offboarding, PurgeAfter = elsewhere is null ? purgeAfter : null } });
    }

    /// <summary>The one order that a hub that was left still gives: the offboarding of the copy, once the target has the tenant.</summary>
    private static bool IsAboutTheCopy(Tenant tenant) => tenant.State == TenantStates.Departed && MoveOf(tenant).Taken;

    /// <summary>
    /// Why an order given here is only written down: the tenant is at the other hub, or may be, and the hubs do not
    /// talk. Null where the order holds.
    /// </summary>
    private static string? WhereItIsNot(Tenant tenant) => tenant.State switch
    {
        TenantStates.Departed => $"written down here, and not in force: the tenant {(MoveOf(tenant).Taken ? "is" : "has departed, and is or will be")} at {MoveOf(tenant).Hub}. Order it there",
        TenantStates.Refused => $"written down here, and not in force: this hub gave the tenant back to {MoveOf(tenant).Hub}. Order it there",
        _ => null,
    };

    /// <summary>At a target the order holds for the tenant that will open here. Until then the source has it, and may have it open.</summary>
    private static string? OnlyFromTheOpening(Tenant tenant) => tenant.State == TenantStates.Arriving
        ? $"it opens closed here, and until it has left {MoveOf(tenant).Hub} it may be open there: order it there too" : null;

    private static string WhyNoResumeInAMove(Tenant tenant) => tenant.State switch
    {
        TenantStates.Departing => "the tenant is stopped for a move: call the move off instead",
        TenantStates.Departed => $"the tenant has departed to {MoveOf(tenant).Hub} as generation {MoveOf(tenant).HubGeneration}: only a refusal of that hub brings it back",
        TenantStates.Arriving => $"the tenant is arriving from {MoveOf(tenant).Hub}, and may be open there: accept its departure, or refuse it",
        _ => $"this hub gave the tenant back to {MoveOf(tenant).Hub}",
    };

    private static bool IsBeingOffboarded(Tenant tenant) =>
        tenant.PurgeAfter is not null || tenant.HeldPurge is not null || tenant.PurgeNotBefore is not null || tenant.PurgeWithdrawalBy is not null;

    private static HubMove MoveOf(Tenant tenant) =>
        tenant.HubMove ?? throw new InvalidOperationException($"the row of {tenant.Id} is {tenant.State} and says nothing of a move");

    private static string Date(DateTimeOffset date) => date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static JsonObject DetailOf(MoveRecord paper) => new() { ["record"] = paper.Name, ["digest"] = paper.Digest, ["source"] = paper.Source, ["target"] = paper.Target, ["closed"] = paper.Closed };

    /// <summary>
    /// The end of a move at this hub, with the tenant here. An offboarding whose date is known here goes on by
    /// itself; one that another hub reports waits for a person, as after a recovery.
    /// </summary>
    private static Decision Opened(Tenant tenant, string mark, string eventKind, bool hasDeparted, DateTimeOffset? purgeAfter, string why,
        DateTimeOffset now = default, JsonObject? detail = null, string? ordered = null)
    {
        detail ??= new JsonObject();
        detail["closed"] = ordered ?? mark;
        var goesOn = mark == ClosedMarks.Offboarding ? purgeAfter : null;
        var held = mark == ClosedMarks.Offboarding && goesOn is null ? new HeldPurge(tenant.Generation, now, why) : null;
        return new Decision(ResultKind.Accepted, mark == ClosedMarks.None ? TenantStates.Provisioning : TenantStates.Suspended, eventKind, OutboxKinds.Move,
            PurgeAfter: goesOn, Detail: detail,
            OnRow: t => t with { HeldPurge = held, HubMove = Left(t.HubMove, hasDeparted, mark == ClosedMarks.None ? ClosedMarks.None : ordered ?? mark) });
    }

    /// <summary>The mark stays in the row while the tenant is closed, so that the person who resumes it sees whether somebody ordered that.</summary>
    private static HubMove? Left(HubMove? rest, bool hasDeparted, string mark)
    {
        var left = (rest ?? new HubMove()) with { HasDeparted = hasDeparted, Mark = mark };
        return left == new HubMove() ? null : left;
    }

    private static string? NotThisMove(MoveRecord record, string kind, Tenant tenant, string? source, string? target, int? generation) =>
        record.Kind != kind ? $"a record `{record.Kind}` is not a `{kind}`"
        : source is null || target is null || generation is null ? "the row does not say which move this is"
        : record.Source != source || record.Target != target ? $"the record is of a move from {record.Source} to {record.Target}, not from {source} to {target}"
        : record.Tenant != tenant.Id ? $"the record is of tenant {record.Tenant}"
        : record.Env != tenant.Env ? $"the record is of environment {record.Env}, not {tenant.Env}"
        : record.Generation != generation ? $"the record is of generation {record.Generation}, not {generation}"
        : null;

    /// <summary>
    /// The result line of the Job of this very stop or rehearsal, or why there is none. Two Jobs of one stop that
    /// give different lines saw something change, or made the files twice, so neither counts.
    /// </summary>
    private static (ResultLine? Line, string? Why) LineOf(IReadOnlyList<MoveJob> jobs, Tenant tenant, MadeIn madeIn)
    {
        var mode = madeIn.Rehearsal ? MoveJobModes.Rehearsal : MoveJobModes.Out;
        var ended = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == mode && j.Number == madeIn.Number && j.Succeeded).ToList();
        if (ended.Count == 0)
        {
            return (null, $"no lists: no Job of mode `{mode}` has succeeded for {madeIn} of generation {tenant.Generation}");
        }
        if (ended.Select(j => j.Result?.Line).Distinct().Count() > 1)
        {
            return (null, $"the Jobs of {madeIn} gave different results: a new one is needed");
        }
        if (ResultLine.Read(ended[0].Result?.Line) is not { } line)
        {
            return (null, $"no lists: what Job {ended[0].Name} says cannot be read");
        }
        return line.Tenant == tenant.Id && line.Generation == tenant.Generation && line.Stop == (madeIn.Rehearsal ? null : madeIn.Number)
            ? (line, null)
            : (null, $"what Job {ended[0].Name} says is of something else than {madeIn} of generation {tenant.Generation}");
    }

    /// <summary>The hash of the lists that the Job here made of the files with this signed hash, and of no others.</summary>
    private static (string? Lists, string? Why) LoadedLists(IReadOnlyList<MoveJob> jobs, Tenant tenant, string copied)
    {
        var ended = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == MoveJobModes.In && j.Succeeded && j.Result?.Source == copied).ToList();
        if (ended.Count == 0)
        {
            return (null, $"no lists: no Job of mode `{MoveJobModes.In}` for generation {tenant.Generation} says that it loaded the files of the last `copied`");
        }
        if (ended.FirstOrDefault(j => j.Result!.FieldsOpen != true) is { } closed)
        {
            return (null, $"Job {closed.Name} does not say that every encrypted field opens with the key of this hub");
        }
        var lists = ended.Select(j => j.Result!.Lists).Distinct().ToList();
        return lists is [var one] && MoveText.IsHash(one) ? (one, null) : (null, "the Jobs made different lists of the loaded data, or lists that cannot be read");
    }
}

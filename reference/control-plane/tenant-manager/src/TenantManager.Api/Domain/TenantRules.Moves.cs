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
    /// </summary>
    public static Decision StopForMove(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.DataGone is { } data)
        {
            return Decision.Conflict($"{DataText(data, tenant.Generation)}: its empty database would look equal at both hubs. Restore it first (ADR 0016), and record the restore");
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
        var stop = (tenant.HubMove?.Stop ?? 0) + 1;
        var mark = tenant.State == TenantStates.Suspended ? ClosedMarks.Suspended : ClosedMarks.None;
        return new Decision(ResultKind.Accepted, TenantStates.Departing, EventKinds.MoveStopped, OutboxKinds.Move,
            Detail: new JsonObject { ["stop"] = stop, ["closed"] = mark }, OnRow: t => t with { HubMove = new HubMove { Stop = stop, Mark = mark } });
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
    /// The tenant leaves: only with the lists that a Job made in this stop with everything closed, and only to
    /// the hub and generation of an <c>arrival</c> that this hub has stored.
    /// </summary>
    public static Decision Depart(Tenant? tenant, MoveRecord? arrival, IReadOnlyList<MoveJob> jobs, string? build, string hub)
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
        if (arrival is null)
        {
            return Decision.Conflict("no `arrival` of the target is in the store: it has to be there first");
        }
        if (NotThisMove(arrival, RecordKinds.Arrival, tenant, source: hub, target: arrival.Target, arrival.Generation) is { } other)
        {
            return Decision.Conflict(other);
        }
        if (arrival.Generation <= tenant.Generation)
        {
            return Decision.Conflict($"the target gave generation {arrival.Generation}, which is not above {tenant.Generation}, the one here: it refuses that arrival and prepares another");
        }
        if (!MoveText.IsHash(build))
        {
            return Decision.Conflict("nobody can tell which build the tenant ran: the departure has to name it");
        }
        var (lists, why) = ListsOf(jobs, MoveJobModes.Out, tenant, move.Stop);
        if (lists is null)
        {
            return Decision.Conflict(why!);
        }
        var paper = new MoveRecord(RecordKinds.Departure, hub, arrival.Target, tenant.Env, tenant.Id, arrival.Generation, move.Mark)
        {
            Left = tenant.Generation, Build = build, Lists = lists,
        };
        return new Decision(ResultKind.Accepted, TenantStates.Departed, EventKinds.Departed, OutboxKinds.Move,
            Detail: DetailOf(paper), OnRow: t => t with
            {
                HubMove = new HubMove
                {
                    Stop = move.Stop, Mark = move.Mark, Hub = arrival.Target, HubGeneration = arrival.Generation, Paper = paper.Render(), HasDeparted = true,
                },
            });
    }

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
            : move.PurgeAfter is not { } date ? Decision.Conflict("no approved offboarding: two offboarders ask for the purge")
            : now < date ? Decision.Conflict($"the purge starts on {Date(date)}")
            : new Decision(ResultKind.Accepted, TenantStates.Deleting, EventKinds.PurgeStarted, OutboxKinds.Purge,
                Detail: new JsonObject { ["purgeAfter"] = date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), ["movedTo"] = move.Hub });
    }

    // ---- at the target

    /// <summary>
    /// Prepares a tenant that comes from another hub, under a generation above both hubs' numbers. Nothing is
    /// made for it before its <c>arrival</c> is stored. Never over a tenant that lives here, or whose last move
    /// has no answer in the store yet.
    /// </summary>
    public static Decision Arrive(Tenant? current, ArrivalPlan plan, string hub, DateTimeOffset now)
    {
        var why = plan.From == hub ? "a tenant does not arrive from its own hub"
            : plan.SourceGeneration is < 1 or >= HubMove.MaxGeneration ? "not a generation that the source can have"
            : !MoveText.IsHash(plan.Build) ? "build is not the digest of a product chart"
            : (TenantClasses.Refusal(plan.Class, plan.Tier) ?? Rings.Refusal(plan.Class, plan.Tier, plan.Ring)) is { } refusal ? refusal
            : current?.State switch
            {
                null or TenantStates.Deleted => null,
                TenantStates.Refused => MoveOf(current).Stored ? null : "the `refused` of its last arrival is not in the store yet",
                TenantStates.Departed when !MoveOf(current).Taken => $"it departed to {MoveOf(current).Hub}, and that move has no answer yet",
                TenantStates.Departed => current.Env == plan.Env ? null : $"the environment of a tenant is set at creation and stays {current.Env}",
                _ => $"a tenant with this id is {current.State} here",
            };
        var generation = Math.Max(current?.Generation ?? 0, plan.SourceGeneration) + 1;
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
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalPrepared,
            Detail: new JsonObject { ["from"] = plan.From, ["generationThere"] = plan.SourceGeneration, ["build"] = plan.Build }, NewRow: row);
    }

    /// <summary>The public half of the pair of this move, which <c>arrival</c> carries to the source. Given once.</summary>
    public static Decision GiveArrivalKey(Tenant? tenant, string key, string hub)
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
        if (!MoveRecord.IsPublicKey(key))
        {
            return Decision.Conflict("not the public half of an RSA pair of 4096 bits");
        }
        var paper = new MoveRecord(RecordKinds.Arrival, move.Hub!, hub, tenant.Env, tenant.Id, tenant.Generation, move.Mark) { Build = move.Build, Key = key };
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalKeyGiven, Detail: DetailOf(paper),
            OnRow: t => t with { HubMove = move with { Paper = paper.Render() } });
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
        var (lists, why) = ListsOf(jobs, MoveJobModes.In, tenant, null);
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
            OnRow: t => t with { HubMove = move with { Mark = mark, Accepted = true, Stored = false, Paper = paper.Render() } });
    }

    /// <summary>The target gives the tenant back, instead of accepting it. Its copy is deleted before the record is signed.</summary>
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
            OnRow: t => t with { HubMove = move with { Paper = paper.Render(), Stored = false } });
    }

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
            OnRow: t => t with { HubMove = move with { Accepted = false, Paper = refusal.Render(), Stored = true, Mark = ClosedMarks.Highest(move.Mark, refusal.Closed) } });
    }

    // ---- at both

    /// <summary>
    /// The record that the row has to say is in the hub's own store. For <c>arrival</c>: now things are made for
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

    /// <summary>
    /// Whether the tenant has a file now. An arrival has none before its record is stored: a file is the first
    /// thing that is made for a tenant.
    /// </summary>
    public static bool HasFile(Tenant tenant) =>
        tenant.State != TenantStates.Deleted && !(tenant.State == TenantStates.Arriving && tenant.HubMove is not { Stored: true } and not { Accepted: true });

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

    private static Decision SuspendInAMove(Tenant tenant)
    {
        var move = MoveOf(tenant);
        var elsewhere = WhereItIsNot(tenant);
        if (ClosedMarks.Rank(move.Mark) >= ClosedMarks.Rank(ClosedMarks.Suspended))
        {
            return Decision.Conflict(elsewhere ?? $"it is ordered closed already ({move.Mark}), and the move carries that");
        }
        return new Decision(elsewhere is null ? ResultKind.Accepted : ResultKind.NotInForce, EventKind: EventKinds.Suspended, Reason: elsewhere,
            OnRow: t => t with { HubMove = move with { Mark = ClosedMarks.Suspended } });
    }

    private static Decision ApproveOffboardingInAMove(Tenant tenant, DateTimeOffset purgeAfter)
    {
        var move = MoveOf(tenant);
        if (tenant.State == TenantStates.Departed && move.Taken)
        {
            // The ordinary offboarding of the copy that is left here: the tenant itself is the target's.
            return new Decision(ResultKind.Accepted, EventKind: EventKinds.OffboardingApproved, OnRow: t => t with { HubMove = move with { PurgeAfter = purgeAfter } });
        }
        var elsewhere = WhereItIsNot(tenant);
        return new Decision(elsewhere is null ? ResultKind.Accepted : ResultKind.NotInForce, EventKind: EventKinds.OffboardingApproved, Reason: elsewhere,
            OnRow: t => t with { HubMove = move with { Mark = ClosedMarks.Offboarding, PurgeAfter = elsewhere is null ? purgeAfter : null } });
    }

    /// <summary>
    /// Why an order given here is only written down: the tenant is, or may be, at the other hub, and the hubs do not
    /// talk. Null where the order is in force, and for the copy that a taken tenant left.
    /// </summary>
    private static string? WhereItIsNot(Tenant tenant) => tenant.State switch
    {
        TenantStates.Departed when !MoveOf(tenant).Taken => $"written down here, and not in force at {MoveOf(tenant).Hub}: the departure is signed. Order it there",
        TenantStates.Refused => $"written down here, and not in force at {MoveOf(tenant).Hub}, which has the tenant: order it there",
        _ => null,
    };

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
    /// The hash of the two lists of the Jobs with these labels, or why there is none. Two Jobs of one stop that
    /// give different lists saw something change, so neither counts.
    /// </summary>
    private static (string? Lists, string? Why) ListsOf(IReadOnlyList<MoveJob> jobs, string mode, Tenant tenant, int? stop)
    {
        var where = mode == MoveJobModes.Out ? $"stop {stop} of generation {tenant.Generation}" : $"generation {tenant.Generation}";
        var ended = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == mode && (stop is null || j.Stop == stop) && j.Succeeded).ToList();
        if (ended.Count == 0)
        {
            return (null, $"no lists: no Job of mode `{mode}` has succeeded for {where}");
        }
        var lists = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in ended)
        {
            if (job.Result is not { } r || !MoveText.IsHash(r.DataList) || !MoveText.IsHash(r.KeysList))
            {
                return (null, $"no lists: what Job {job.Name} says cannot be read");
            }
            if (mode == MoveJobModes.Out && (r.Pods != 0 || r.Sessions != 0 || r.LoginsClosed != true))
            {
                return (null, $"Job {job.Name} does not say that all was closed: {Said(r.Pods)} Pods, {Said(r.Sessions)} sessions, logins {(r.LoginsClosed is null ? "unknown" : r.LoginsClosed.Value ? "closed" : "open")}");
            }
            if (mode == MoveJobModes.In && r.FieldsOpen != true)
            {
                return (null, $"Job {job.Name} does not say that every encrypted field opens with the key of this hub");
            }
            lists.Add(HashOfLists(r.DataList!, r.KeysList!));
        }
        return lists.Count == 1 ? (lists.Single(), null) : (null, $"the Jobs of {where} made different lists");

        static string Said(int? number) => number?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
    }

    /// <summary>The one hash that a departure carries, of the list of the data and of the list of the encrypted fields.</summary>
    public static string HashOfLists(string dataList, string keysList) => MoveText.Digest($"data: {dataList}\nkeys: {keysList}\n");
}

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Domain;

/// <summary>What the target is told of a tenant before it comes. Nothing has a default: the source knows every value.</summary>
public sealed record ArrivalPlan(string Id, string DisplayName, string Env, string Tier, string Class, string Ring, string Cluster,
    string From, int SourceGeneration, string Build, string EncryptedColumns)
{
    /// <summary>The logins as the tenant file of the source has them; null if it has none.</summary>
    public LoginList? Logins { get; init; }

    /// <summary>The value that the list gets here (<see cref="LoginsRequests"/>): always there with a list, and never that of the source.</summary>
    public string? LoginsRequest { get; init; }
}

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
    /// The Job of the stop seals the encrypted fields for the key in the <paramref name="arrival"/>, so that has to be
    /// here first, and the file names it.
    /// </para>
    /// <para>
    /// <paramref name="atLeast"/>: the service gives the seconds since a fixed day. A registry that was brought back
    /// has forgotten its last stops, and a number that was used before would make the lists of that stop count again.
    /// </para>
    /// </summary>
    public static Decision StopForMove(Tenant? tenant, IReadOnlyList<(string Kind, string Subject)> newestFirst, MoveRecord? arrival, string? encryptedColumns, string hub, int atLeast = 1)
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
        if (tenant.LoginsLeave is not null)
        {
            return Decision.Conflict(LoginsWaitText(tenant));
        }
        if (tenant.HubMove is { Accepting: true })
        {
            return Decision.Conflict("the Job of its acceptance here has not succeeded yet; for a tenant accepted while it was closed, its acceptance ends at its first resume: resume it once, then it moves");
        }
        if (WhyNotWith(arrival, encryptedColumns, tenant, hub) is { } unfit)
        {
            return Decision.Conflict(unfit);
        }
        var stop = Math.Max((tenant.HubMove?.Stop ?? 0) + 1, atLeast);
        if (stop > MoveText.MadeInLimit)
        {
            return Decision.Conflict(NoNumberLeft);
        }
        var mark = tenant.State == TenantStates.Suspended ? ClosedMarks.Suspended : ClosedMarks.None;
        return new Decision(ResultKind.Accepted, TenantStates.Departing, EventKinds.MoveStopped, OutboxKinds.Move,
            Detail: new JsonObject { ["stop"] = stop, ["closed"] = mark }, OnRow: t => t with { HubMove = new HubMove
            {
                Stop = stop, Rehearsal = t.HubMove?.Rehearsal ?? 0, Mark = mark,
                LivedHere = t.HubMove?.LivedHere ?? false, Unknown = t.HubMove?.Unknown, Build = t.HubMove?.Build, Copied = t.HubMove?.Copied, CopiedStop = t.HubMove?.CopiedStop, Left = t.HubMove?.Left,
                ArrivalGeneration = arrival!.Generation, ArrivalKey = arrival.Key, EncryptedColumns = encryptedColumns,
            } });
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
    public static Decision StartRehearsal(Tenant? tenant, MoveRecord? arrival, string? encryptedColumns, string hub, int atLeast = 1)
    {
        if (WhyNoRehearsal(tenant) is { } refused)
        {
            return refused;
        }
        if (tenant!.LoginsLeave is not null)
        {
            return Decision.Conflict(LoginsWaitText(tenant));
        }
        if (WhyNotWith(arrival, encryptedColumns, tenant, hub) is { } unfit)
        {
            return Decision.Conflict(unfit);
        }
        var number = Math.Max((tenant.HubMove?.Rehearsal ?? 0) + 1, atLeast);
        if (number > MoveText.MadeInLimit)
        {
            return Decision.Conflict(NoNumberLeft);
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.RehearsalAsked, OutboxKind: OutboxKinds.Move, Detail: new JsonObject { ["rehearsal"] = number },
            OnRow: t => t with { HubMove = (t.HubMove ?? new HubMove()) with
            {
                Rehearsal = number, Rehearsing = true, ArrivalGeneration = arrival!.Generation, ArrivalKey = arrival.Key, EncryptedColumns = encryptedColumns,
            } });
    }

    /// <summary>Only a clock that was wrong by decades comes here. A record could not hold the next number, so the tenant is not stopped for nothing.</summary>
    private const string NoNumberLeft = "no number is left for a stop or a rehearsal of this generation: the clock of this service was far ahead once";

    /// <summary>The Job of the rehearsal, and its account, go away.</summary>
    public static Decision EndRehearsal(Tenant? tenant) => tenant is null ? Decision.NotFound()
        : tenant.HubMove is not { } move || !(move.Rehearsing || move.RehearsalCopied is not null) ? Decision.Conflict("no rehearsal of this tenant runs")
        : new Decision(ResultKind.Accepted, EventKind: EventKinds.RehearsalEnded, OutboxKind: OutboxKinds.Move, Detail: new JsonObject { ["rehearsal"] = move.Rehearsing ? move.Rehearsal : move.RehearsalRun },
            // At the target the number stays, so that no lower one comes after it.
            OnRow: t => t with { HubMove = tenant.State == TenantStates.Arriving ? move with { RehearsalCopied = null } : move with { Rehearsing = false, ArrivalGeneration = null, ArrivalKey = null, EncryptedColumns = null } });

    /// <summary>Only a tenant that works is rehearsed.</summary>
    private static Decision? WhyNoRehearsal(Tenant? tenant) =>
        tenant is null ? Decision.NotFound()
            : tenant.DataGone is { } data ? Decision.Conflict($"{DataText(data, tenant.Generation)}: there is nothing to rehearse with")
            : tenant.State == TenantStates.Ready ? null
            : Decision.Conflict($"a move is rehearsed with a tenant that is ready, not {tenant.State}");

    /// <summary>What a Job at the source needs from the file besides its number.</summary>
    private static string? WhyNotWith(MoveRecord? arrival, string? encryptedColumns, Tenant tenant, string hub) =>
        tenant.Tier != Tiers.Standard ? "only a standard tenant moves to another hub: the move of a premium tenant is not built"
        : !IsColumns(encryptedColumns) ? "encryptedColumns is not a list of schema.table.column, or nobody said that there are none"
        : WhyNotThisArrival(arrival, tenant, hub);

    /// <summary>The declared columns as the tenant file has them; the empty text says that there are none.</summary>
    public static bool IsColumns(string? columns) => columns is not null && (columns.Length == 0 || (columns.Length <= 8000 && ColumnsPattern().IsMatch(columns)));

    [GeneratedRegex(@"^[a-z_][a-z0-9_]*(\.[a-z_][a-z0-9_]*){2}(,[a-z_][a-z0-9_]*(\.[a-z_][a-z0-9_]*){2})*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnsPattern();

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
    public static (MoveRecord? Record, Decision? Refused) CopiedOf(Tenant? tenant, MadeIn madeIn, MoveRecord? arrival, IReadOnlyList<MoveJob> jobs, string hub)
    {
        if (tenant is null)
        {
            return (null, Decision.NotFound());
        }
        var move = tenant.HubMove;
        if (madeIn.Rehearsal)
        {
            if (WhyNoRehearsal(tenant) is { } refused)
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
        if ((WhyNotThisArrival(arrival, tenant, hub) ?? NotTheOneOfTheFile(arrival!, move!)) is { } other)
        {
            return (null, Decision.Conflict(other));
        }
        var (line, why) = LineOf(jobs, tenant, madeIn);
        if (line is null)
        {
            return (null, Decision.Conflict(why!));
        }
        var closed = tenant.State == TenantStates.Departing ? move!.Mark : ClosedMarks.None;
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
        if ((WhyNotThisArrival(arrival, tenant, hub) ?? NotTheOneOfTheFile(arrival!, move)) is { } other)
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
                    LivedHere = move.LivedHere, Unknown = move.Unknown, Stop = move.Stop, Rehearsal = move.Rehearsal, Build = move.Build, Copied = move.Copied, CopiedStop = move.CopiedStop, Left = move.Left, Mark = move.Mark,
                    ArrivalGeneration = move.ArrivalGeneration, ArrivalKey = move.ArrivalKey, EncryptedColumns = move.EncryptedColumns, Hub = arrival.Target, HubGeneration = arrival.Generation, Paper = paper.Render(), HasDeparted = true,
                },
            });
    }

    /// <summary>The Job sealed the fields for the key in the file. Another arrival could not open them.</summary>
    private static string? NotTheOneOfTheFile(MoveRecord arrival, HubMove move) =>
        arrival.Generation == move.ArrivalGeneration && arrival.Key == move.ArrivalKey ? null
        : $"this stop or rehearsal was begun for the arrival of generation {move.ArrivalGeneration}, not {arrival.Generation}: its files are sealed for that one";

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
            // A refusal of two people, or of a target that the departure never reached, names none.
            : answer.Departure != MoveText.Digest(MoveOf(tenant).Paper ?? "") && !(answer.Kind == RecordKinds.Refused && answer.Departure == MoveRecord.NoDeparture)
                ? Decision.Conflict($"this `{answer.Kind}` answers another departure")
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
    /// Two different offboarders agree to one arrival of a tenant that departed from here: from this hub, at this
    /// generation. Its preparation removes the database and the credential of the copy that is still here. This hub's own
    /// key of the tenant stays, and so do the backups that it opens. Nothing else ends a grace period early.
    /// </summary>
    public static Decision AgreeToReturn(Tenant? tenant, string from, int sourceGeneration, string subject)
    {
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (tenant.State != TenantStates.Departed)
        {
            return Decision.Conflict($"only the return of a departed tenant is agreed to, and the tenant is {tenant.State}");
        }
        var move = MoveOf(tenant);
        if (!move.Taken)
        {
            return Decision.Conflict($"no `taken` of {move.Hub}: the copy here may be the only one");
        }
        if (move.CopyGone)
        {
            return Decision.Conflict("the old copy is gone already: there is nothing to agree about");
        }
        var asked = move.ReturnAskedBy is not null && (move.ReturnFrom, move.ReturnGeneration) == (from, sourceGeneration);
        if (asked && move.ReturnAgreedBy is not null)
        {
            return Decision.Conflict($"{move.ReturnAskedBy} and {move.ReturnAgreedBy} agreed to it already");
        }
        const string lost = "The arrival removes the database and the credential of the copy that is still here. They are lost also if the return is refused later.";
        var told = $"{CopyText(tenant)}. {lost}";
        var detail = new JsonObject { ["from"] = from, ["sourceGeneration"] = sourceGeneration, ["told"] = lost };
        if (!asked)
        {
            return new Decision(ResultKind.Accepted, EventKind: EventKinds.ReturnAsked, Reason: told, Detail: detail,
                OnRow: t => t with { HubMove = move with { ReturnFrom = from, ReturnGeneration = sourceGeneration, ReturnAskedBy = subject, ReturnAgreedBy = null } });
        }
        if (string.Equals(move.ReturnAskedBy, subject, StringComparison.Ordinal))
        {
            return new Decision(ResultKind.SameSubject, Reason: "the second one must be another person");
        }
        detail["askedBy"] = move.ReturnAskedBy;
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ReturnAgreed, Reason: told, Detail: detail, OnRow: t => t with { HubMove = move with { ReturnAgreedBy = subject } });
    }

    /// <summary>Somebody looked, and nothing is left of the database and the credential that the file removes: the old copy of a return, or what a refused arrival had. Null is no answer.</summary>
    public static Decision OldCopySeenGone(Tenant? tenant, bool? gone) =>
        tenant is null ? Decision.NotFound()
            : tenant.State is not (TenantStates.Arriving or TenantStates.Refused) || !MoveOf(tenant).OldCopy ? Decision.Conflict($"no old copy to look for: the tenant is {tenant.State}")
            : gone != true ? Decision.Conflict($"the database and the credential that are to go are {(gone is null ? "not known to be" : "not")} gone. Ask again")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.OldCopyGone, OutboxKind: OutboxKinds.Move, OnRow: t => t with { HubMove = MoveOf(t) with { OldCopy = false, Build = t.State == TenantStates.Refused ? null : MoveOf(t).Build } });

    /// <summary>
    /// A return that ended with a refusal, stored and with its own copy seen gone: the tenant is where it was, departed,
    /// with the date of its ordinary purge. Its old copy here is gone with the attempt.
    /// </summary>
    private static Decision DepartedAgain(Tenant tenant, DepartedBefore before, JsonObject detail)
    {
        detail["purgeAfter"] = before.PurgeAfter?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var copyGone = !MoveOf(tenant).OldCopy;
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ReturnRefused, OutboxKind: OutboxKinds.Move, Detail: detail, NewRow: tenant with
        {
            // Its logins went with the copy.
            Logins = copyGone ? null : before.Logins,
            LoginsLeave = copyGone ? null : before.LoginsLeave,
            LoginsRequest = copyGone ? null : before.LoginsRequest,
            State = TenantStates.Departed,
            Generation = before.Generation,
            HubMove = new HubMove
            {
                Stop = before.Stop, Mark = before.Mark, Hub = before.Hub, HubGeneration = before.HubGeneration, Paper = before.Paper, Stored = true, Taken = true, HasDeparted = true,
                PurgeAfter = before.PurgeAfter, CopyGone = copyGone,
            },
        });
    }

    private static string CopyText(Tenant tenant) => $"this is about the copy that is left here, not about the tenant, which is at {MoveOf(tenant).Hub}";

    // ---- at the target

    /// <summary>
    /// Prepares a tenant that comes from another hub, under a generation above both hubs' numbers. Until its
    /// <c>arrival</c> is stored only the key pair of the move is made, which opens nothing by itself. Never over a
    /// tenant that lives here. An old database has the name that the new one needs: that of an arrival that ended is
    /// seen gone first; that of a tenant that departed from here is removed by this preparation, if two offboarders
    /// agreed to this very arrival, and is seen gone before <c>arrival</c> is signed.
    /// </summary>
    public static Decision Arrive(Tenant? current, ArrivalPlan plan, string hub, DateTimeOffset now, int highestStored = 0)
    {
        if (plan.Logins is not null)
        {
            MustBeOne(plan.LoginsRequest);
        }
        // After a recovery the records say everything of an arrival but its columns and its logins. The Job compares the columns with the data.
        // The file of `arriving` may have made other logins meanwhile, the owner's without a list: those leave by the ordinary way.
        if (current is { State: TenantStates.Arriving, HubMove: { EncryptedColumns: null, Accepted: false } lost } && (lost.Hub, lost.Build) == (plan.From, plan.Build)
            && (lost.HubGeneration ?? plan.SourceGeneration) == plan.SourceGeneration && IsColumns(plan.EncryptedColumns))
        {
            var stays = plan.Logins is null || plan.Logins == current.Logins;
            var leave = stays ? current.LoginsLeave : LeavingFor(current, plan.Logins!);
            if (leave is not null && WhyTooManyLeave(leave) is { } tooMany)
            {
                return Decision.Conflict($"{tooMany}. Ask again without `logins`: the tenant then keeps {current.Logins ?? LoginList.OwnerAlone}, and an operator asks for the right list once it is ready here and those that leave are gone");
            }
            return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalPrepared, OutboxKind: OutboxKinds.Move, Detail: new JsonObject { ["encryptedColumns"] = plan.EncryptedColumns },
                OnRow: t => t with
                {
                    HubMove = lost with { EncryptedColumns = plan.EncryptedColumns },
                    Logins = plan.Logins ?? t.Logins, LoginsLeave = leave, LoginsRequest = stays ? t.LoginsRequest : plan.LoginsRequest,
                });
        }
        var own = Math.Max(current?.Generation ?? 0, highestStored);
        var why = plan.From == hub ? "a tenant does not arrive from its own hub"
            : plan.SourceGeneration is < 1 or >= HubMove.MaxGeneration ? "not a generation that the source can have"
            // A number is used for good, here and at every hub that the tenant goes to. A slip must not use them all.
            : plan.SourceGeneration > own + MaxStep ? $"sourceGeneration {plan.SourceGeneration} is more than {MaxStep} above {own}, the highest here: look at it again"
            : plan.Tier != Tiers.Standard ? "only a standard tenant moves to another hub: the move of a premium tenant is not built"
            : !IsColumns(plan.EncryptedColumns) ? "encryptedColumns is not a list of schema.table.column"
            : !MoveText.IsHash(plan.Build) ? "build is not the digest of a product chart"
            : (TenantClasses.Refusal(plan.Class, plan.Tier) ?? Rings.Refusal(plan.Class, plan.Tier, plan.Ring)) is { } refusal ? refusal
            : current?.State switch
            {
                null or TenantStates.Deleted => null,
                TenantStates.Refused => !MoveOf(current).Stored ? "the `refused` of its last arrival is not in the store yet"
                    : !MoveOf(current).ArrivalGone ? "nobody has seen yet that the copy and the key pair of its last arrival are gone"
                    : null,
                TenantStates.Departed when !MoveOf(current).Taken => $"it departed to {MoveOf(current).Hub}, and that move has no answer yet",
                TenantStates.Departed when !MoveOf(current).CopyGone
                    && (MoveOf(current).ReturnAgreedBy is null || (MoveOf(current).ReturnFrom, MoveOf(current).ReturnGeneration) != (plan.From, plan.SourceGeneration)) =>
                    $"the copy that it left here is still there, and this arrival removes it: two different offboarders agree to an arrival from {plan.From} at generation {plan.SourceGeneration} first",
                TenantStates.Departed => current.Env == plan.Env ? null : $"the environment of a tenant is set at creation and stays {current.Env}",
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
            Logins = plan.Logins,
            LoginsRequest = plan.Logins is null ? null : plan.LoginsRequest,
            HubMove = new HubMove
            {
                Hub = plan.From, HubGeneration = plan.SourceGeneration, Build = plan.Build, EncryptedColumns = plan.EncryptedColumns,
                HasDeparted = current?.HubMove?.HasDeparted ?? false,
                OldCopy = current is { State: TenantStates.Departed, HubMove.CopyGone: false },
                Before = current is { State: TenantStates.Departed, HubMove: { } left }
                    ? new DepartedBefore(current.Generation, left.Hub!, left.HubGeneration!.Value, left.Paper!, left.Stop, left.Mark, left.PurgeAfter) { Logins = current.Logins, LoginsLeave = current.LoginsLeave, LoginsRequest = current.LoginsRequest } : null,
            },
        };
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ArrivalPrepared, OutboxKind: OutboxKinds.Move,
            Detail: new JsonObject { ["from"] = plan.From, ["generationThere"] = plan.SourceGeneration, ["build"] = plan.Build, ["removesTheCopyOf"] = row.HubMove.OldCopy ? current!.Generation : null }, NewRow: row);
    }

    /// <summary>How far a typed generation may be above every one that this hub knows for the id.</summary>
    public const int MaxStep = 1000;

    /// <summary>Whether the row is this very preparation, still without its record: then the same call goes on with it, with the same generation and the same pair.</summary>
    public static bool IsPrepared(Tenant? row, ArrivalPlan plan) =>
        row is { State: TenantStates.Arriving, HubMove: { Paper: null } move } && move.Hub == plan.From && move.HubGeneration == plan.SourceGeneration && move.Build == plan.Build && move.EncryptedColumns == plan.EncryptedColumns
        && row.DisplayName == plan.DisplayName && row.Env == plan.Env && row.Tier == plan.Tier && row.Class == plan.Class && row.Ring == plan.Ring && row.Cluster == plan.Cluster && row.Logins == plan.Logins;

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
        if (move.OldCopy)
        {
            return Decision.Conflict("the old copy is not seen gone: a database is made once `arrival` is signed, and it needs that name");
        }
        var keys = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == MoveJobModes.Pair && j.Counts).Select(j => j.Result?.PublicKey).Distinct().ToList();
        if (keys is not [var key] || !MoveRecord.IsPublicKey(key))
        {
            return Decision.Conflict(keys.Count == 0 ? $"no key pair yet: no Job of mode `{MoveJobModes.Pair}` has succeeded for generation {tenant.Generation}{WhyJobsRefused(jobs, tenant, MoveJobModes.Pair)}"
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
        if (move.EncryptedColumns is null)
        {
            return Decision.Conflict("this hub does not know any more which columns are encrypted: call the same arrival again, with them");
        }
        if (move.Left is { } before && before != left)
        {
            return Decision.Conflict($"an earlier `copied` was of generation {before} at the source, and this one is of {left}");
        }
        if (madeIn.Rehearsal && move.CopiedStop is { } stopped)
        {
            return Decision.Conflict($"the files of stop {stopped} are in use, and there is one database for both: a rehearsal needs another arrival");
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
                    : move with { Left = left, Copied = result, CopiedStop = madeIn.Number, RehearsalCopied = null }, // one database for both: the rehearsal is over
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
        var (lists, why) = LoadedLists(jobs, tenant, move.Copied, move.CopiedStop);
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
            OnRow: t => t with { HubMove = move with { Paper = paper.Render(), Stored = false, ArrivalGone = false, RehearsalCopied = null, Build = BuildOnceEnded(tenant), OldCopy = move.OldCopy || BuildOnceEnded(tenant) is not null } });
    }

    /// <summary>Somebody looked, and nothing is left of an arrival that ended. Null is no answer.</summary>
    public static Decision ArrivalSeenGone(Tenant? tenant, bool? gone) =>
        tenant is null ? Decision.NotFound()
            : tenant.State != TenantStates.Refused || MoveOf(tenant).ArrivalGone ? Decision.Conflict($"no ended arrival to look for: the tenant is {tenant.State}")
            : MoveOf(tenant).OldCopy ? Decision.Conflict("the removal of the database goes on until it is seen gone, and only then the rest is looked for")
            : gone != true ? Decision.Conflict($"the copy and the key pair of generation {tenant.Generation} are {(gone is null ? "not known to be" : "not")} gone. Ask again")
            : MoveOf(tenant) is { Stored: true, Before: { } before } ? DepartedAgain(tenant, before, new JsonObject { ["refused"] = tenant.Generation })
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
        // Killed between the record and the row: a return that is over is departed again here too.
        if (tenant.State == TenantStates.Refused && move is { ArrivalGone: true, Before: { } before })
        {
            return DepartedAgain(tenant, before, DetailOf(refusal));
        }
        return new Decision(ResultKind.Accepted, TenantStates.Refused, EventKinds.ArrivalRefused, OutboxKinds.Move, Detail: DetailOf(refusal),
            OnRow: t => t with { HubMove = move with { Accepted = false, Paper = refusal.Render(), Stored = true, ArrivalGone = tenant.State == TenantStates.Refused && move.ArrivalGone, Mark = ClosedMarks.Highest(move.Mark, refusal.Closed), Build = BuildOnceEnded(tenant), OldCopy = move.OldCopy || BuildOnceEnded(tenant) is not null } });
    }

    /// <summary>
    /// An arrival that was only prepared made nothing but a key pair. Its file then names no chart, and the chart renders nothing
    /// of the tenant. Any other has a database: it is removed as the old copy of a return is, and once that is seen gone the row
    /// has no build any more, or the chart would make an empty one again.
    /// </summary>
    private static string? BuildOnceEnded(Tenant tenant) => FileWord(tenant) == Prepared ? null : MoveOf(tenant).Build;

    // ---- at both

    /// <summary>
    /// The generation of the arrival, which names a move at both hubs, while something of that move is at this hub; null for a tenant in no
    /// move. At the source: from the stop to the call-off or the target's answer, and while a rehearsal runs. At the target: from the
    /// preparation until the files are gone, after the acceptance or after a refusal.
    /// </summary>
    public static int? MoveUnderWay(Tenant tenant) => tenant.HubMove is not { } move ? null : tenant.State switch
    {
        TenantStates.Departing => move.ArrivalGeneration,
        TenantStates.Departed => move.Taken ? null : move.HubGeneration,
        TenantStates.Arriving => tenant.Generation,
        TenantStates.Refused => move is { ArrivalGone: true, OldCopy: false, Stored: true } ? null : tenant.Generation,
        TenantStates.Deleting or TenantStates.Deleted => null,
        _ => move.Rehearsing ? move.ArrivalGeneration : move.Accepting ? tenant.Generation : null,
    };

    /// <summary>
    /// What a refusal carries to a source that the tenant never left for that arrival. Only the refusal of the very arrival for
    /// which the tenant is stopped now marks the row, as closed as the target had it: called off, it stays closed. Any other, an
    /// old one that is shown again too, changes no row: it is written down as not in force here, and a person gives the order.
    /// Nothing when it carries no order, or answers the departure that waits for it: then <see cref="TakeBack"/> takes the mark.
    /// <para>
    /// The two effects are asked for apart. Whether it is written down, the events say (<paramref name="written"/>). Whether the
    /// tenant is marked, only its row says: the event can be from a time when the row could not take the mark.
    /// </para>
    /// </summary>
    /// <returns>What is left to do, null for nothing; and what the caller is told, each time.</returns>
    public static (Decision? Change, string? Says) OrderOfARefusal(Tenant? tenant, MoveRecord refusal, MoveRecord? arrival, bool written)
    {
        if (tenant is null || refusal.Kind != RecordKinds.Refused || refusal.Closed == ClosedMarks.None || (tenant.State == TenantStates.Departed && MoveOf(tenant).HubGeneration == refusal.Generation))
        {
            return (null, null);
        }
        var detail = DetailOf(refusal);
        var ordered = $"{refusal.Target} refused generation {refusal.Generation} with `closed: {refusal.Closed}`";
        var ofThisStop = tenant.State == TenantStates.Departing && arrival is { Kind: RecordKinds.Arrival }
            && NotThisMove(refusal, RecordKinds.Refused, tenant, arrival.Source, arrival.Target, MoveOf(tenant).ArrivalGeneration) is null
            && NotThisMove(arrival, RecordKinds.Arrival, tenant, refusal.Source, refusal.Target, refusal.Generation) is null && arrival.Key == MoveOf(tenant).ArrivalKey;
        var says = ofThisStop ? $"{ordered}: it stays closed when the move is called off" : $"{ordered}. The tenant is {tenant.State} here, and that order is not in force: give it here";
        var marks = ofThisStop && ClosedMarks.Rank(refusal.Closed) > ClosedMarks.Rank(MoveOf(tenant).Mark);
        if (written && !marks)
        {
            return (null, says);
        }
        detail["marked"] = marks;
        return (new Decision(ResultKind.Accepted, EventKind: EventKinds.RefusedWithOrder, OutboxKind: marks ? OutboxKinds.Move : null, Detail: detail, Reason: says,
            OnRow: t => marks ? t with { HubMove = MoveOf(t) with { Mark = refusal.Closed } } : t), says);
    }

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
        if (tenant.State == TenantStates.Refused && move is { ArrivalGone: true, Before: { } before })
        {
            return DepartedAgain(tenant, before, detail);
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.RecordStored, OutboxKind: tenant.State is TenantStates.Arriving or TenantStates.Departed ? OutboxKinds.Move : null,
            Detail: detail, OnRow: t => t with { HubMove = move with { Stored = true } });
    }

    /// <summary>
    /// What the tenant file calls the state. An arrival is `prepared` until its record is stored: then only the key pair is made. A
    /// tenant is `departing` until its departure is stored: a file that says `departed` shows that the record was there.
    /// </summary>
    public static string FileWord(Tenant tenant) => tenant.State == TenantStates.Arriving && MoveOf(tenant) is { Stored: false, Accepted: false } ? Prepared
        : tenant.State == TenantStates.Departed && !MoveOf(tenant).Stored ? TenantStates.Departing : tenant.State;

    public const string Prepared = "prepared";

    /// <summary>Whether a tenant file may hold this word as its move between hubs.</summary>
    public static bool IsFileWord(string? move) => move == Prepared || (move is not null && TenantStates.IsOfMove(move));

    /// <summary>
    /// A pair of hubs is closed when the full list of ids of the former one is here and with it the right to onboard.
    /// The next list that this hub signs has them all. Null when every former pair is closed.
    /// </summary>
    public static string? WhyPairIsOpen(IReadOnlyList<IdList> lists, string hub, IReadOnlyList<string> former) =>
        former.Select(f => (Name: f, Last: lists.LastOrDefault(l => l.Source == f || l.Target == f))).FirstOrDefault(p => p.Last?.Target != hub) is { Name: { } name } open
            ? open.Last is null ? $"the full list of the ids of {name} is not here: without it this hub could onboard one of them again"
                : $"{name} was given the right to onboard, with list {open.Last.Number}: it gives it back, with its list, before this hub begins with another one"
            : null;

    /// <summary>
    /// Why an id is not onboarded as new; null when it may be. The right to onboard is with one hub: the first one,
    /// then the hub to which the last list of ids was given. An id on a list that came from another hub is that
    /// hub's, unless it arrived here since and was deleted here.
    /// </summary>
    public static string? WhyNotOnboard(Tenant? existing, string id, IReadOnlyList<IdList> lists, string hub, string onboardsFirst, IReadOnlyList<string>? former = null)
    {
        if (WhyPairIsOpen(lists, hub, former ?? []) is { } open)
        {
            return open;
        }
        // The first list here is the first one of all, or the one with which another pair of hubs began: it has the ids of the pairs before.
        var holder = lists.Count > 0 && lists[0].Number == 1 && former?.Contains(lists[0].Source) == true ? lists[0].Source : onboardsFirst;
        for (var i = 0; i < lists.Count; i++)
        {
            if (lists[i].Number != lists[0].Number + i || lists[i].Source != holder)
            {
                return $"the lists of ids in the store do not follow each other at number {lists[i].Number}: nobody can tell which hub onboards";
            }
            holder = lists[i].Target;
        }
        if (holder != hub)
        {
            return lists.Count == 0
                ? $"new customers are onboarded at {holder}: this hub has no list of its ids"
                : $"the list of ids {lists[^1].Number} is signed: new customers are onboarded at {holder}";
        }
        if (existing?.HubMove?.HasDeparted == true)
        {
            return "this id has departed from this hub: it comes back only as an arrival";
        }
        // A row that is only deleted does not say whose the id is: a preparation that was given up leaves one too. Its first list
        // does. One that came here with files, lived and was offboarded here is this hub's.
        return existing is null or { State: TenantStates.Deleted, HubMove: null or { Copied: null, LivedHere: false } } && lists.FirstOrDefault(l => l.Ids.Contains(id, StringComparer.Ordinal)) is { } its && (existing is null || its.Source != hub)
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
            // Written down again: the order that travelled may have been lifted there since.
            return elsewhere is null ? Decision.Conflict($"it is ordered closed already ({move.Mark}), and the move carries that")
                : new Decision(ResultKind.NotInForce, EventKind: EventKinds.SuspensionNotInForce, Reason: elsewhere, Detail: new JsonObject { ["tenantIsAt"] = move.Hub });
        }
        return new Decision(elsewhere is null ? ResultKind.Accepted : ResultKind.NotInForce, EventKind: elsewhere is null ? EventKinds.Suspended : EventKinds.SuspensionNotInForce,
            OutboxKind: OutboxKinds.Move, // the file says `suspended`, and has no rehearsal any more
            Reason: elsewhere ?? OnlyFromTheOpening(tenant), Detail: elsewhere is null ? null : new JsonObject { ["tenantIsAt"] = move.Hub },
            OnRow: t => t with { HubMove = move with { Mark = ClosedMarks.Suspended, RehearsalCopied = null } });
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
            OutboxKind: OutboxKinds.Move,
            Reason: elsewhere ?? OnlyFromTheOpening(tenant), Detail: elsewhere is null ? null : new JsonObject { ["tenantIsAt"] = move.Hub },
            OnRow: t => t with { HubMove = move with { Mark = ClosedMarks.Offboarding, RehearsalCopied = null, PurgeAfter = elsewhere is null ? purgeAfter : null } });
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
            OnRow: t => t with { HeldPurge = held, HubMove = Left(t.HubMove, hasDeparted, mark == ClosedMarks.None ? ClosedMarks.None : ordered ?? mark, eventKind == EventKinds.ArrivalOpened) });
    }

    /// <summary>The mark stays in the row while the tenant is closed, so that the person who resumes it sees whether somebody ordered that.</summary>
    private static HubMove? Left(HubMove? rest, bool hasDeparted, string mark, bool accepting)
    {
        var left = (rest ?? new HubMove()) with { HasDeparted = hasDeparted, Mark = mark, Accepting = accepting };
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
        var ended = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == mode && j.Number == madeIn.Number && j.Counts).ToList();
        if (ended.Count == 0)
        {
            return (null, $"no lists: no Job of mode `{mode}` has succeeded for {madeIn} of generation {tenant.Generation}{WhyJobsRefused(jobs, tenant, mode, madeIn.Number)}");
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

    /// <summary>What the Jobs of that kind said that refused; the person who waits for one reads it in the answer.</summary>
    private static string WhyJobsRefused(IReadOnlyList<MoveJob> jobs, Tenant tenant, string mode, int? number = null) =>
        jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == mode && (number is null || j.Number == number) && j.Result?.Refused is not null)
            .Select(j => $"{j.Name}: {j.Result!.Refused}").ToList() is { Count: > 0 } said ? $". Refused by {string.Join("; ", said)}" : "";

    /// <summary>The hash of the lists that the Job here made of the files with this signed hash, and of no others.</summary>
    private static (string? Lists, string? Why) LoadedLists(IReadOnlyList<MoveJob> jobs, Tenant tenant, string copied, int? stop)
    {
        var ended = jobs.Where(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == MoveJobModes.In && j.Number == stop && j.Counts && j.Result?.Source == copied).ToList();
        if (ended.Count == 0)
        {
            return (null, $"no lists: no Job of mode `{MoveJobModes.In}` for generation {tenant.Generation} says that it loaded the files of the last `copied`{WhyJobsRefused(jobs, tenant, MoveJobModes.In)}");
        }
        // A run of its own, because the load does not wait for a person. It can be made again without another load.
        // `in` wrote the source's erasures out, and that run compared them: the hash shows that it was the same file.
        if (ended.FirstOrDefault(j => !MoveText.IsHash(j.Result!.Erasures)) is { } silent)
        {
            return (null, $"Job {silent.Name} does not say which erasures it wrote out");
        }
        if (!jobs.Any(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == MoveJobModes.Erasures && j.Number == stop && j.Counts && j.Result is { ErasuresAdded: true } said && said.Source == copied
            && ended.Any(e => e.Result!.Erasures == said.Erasures)))
        {
            return (null, $"no Job of mode `{MoveJobModes.Erasures}` says that the erasures that `in` wrote out, of this very stop, are on the list of this hub: a restore here would bring erased people back{WhyJobsRefused(jobs, tenant, MoveJobModes.Erasures)}");
        }
        if (ended.FirstOrDefault(j => j.Result!.FieldsOpen != true) is { } closed)
        {
            return (null, $"Job {closed.Name} does not say that every encrypted field opens with the key of this hub");
        }
        var lists = ended.Select(j => j.Result!.Lists).Distinct().ToList();
        return lists is [var one] && MoveText.IsHash(one) ? (one, null) : (null, "the Jobs made different lists of the loaded data, or lists that cannot be read");
    }
}

using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Moves;

/// <summary>
/// The steps of a move at this hub: row, record, store and cluster in the right order. The rules are
/// <see cref="TenantRules"/>; here is only what has to be read for them and when.
/// <para>
/// A step that has something to say writes the row first, with the text; then signs and stores it; then the row
/// learns that it is stored. Killed anywhere, the same call goes on where it stopped. What another hub signed is
/// stored first, and only then changes the row. The store is read again for every step.
/// </para>
/// </summary>
public sealed class MoveService(ITenantRegistry registry, IRecordStore store, MoveBook book, MoveOptions options, TimeProvider clock,
    ILogger<MoveService> logger, IMoveCluster? cluster = null, IMovePapers? papers = null)
{
    private static readonly DateTimeOffset NumbersFrom = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private string Hub => options.Hub;

    /// <summary>Every step of a move goes through here. Whoever calls it, a row that a comparison closed in doubt takes none.</summary>
    private Task<RegistryResult> ChangeAsync(string id, Audit audit, Func<Tenant?, IReadOnlyList<(string Kind, string Subject)>, Decision> decide, CancellationToken ct) =>
        registry.MoveAsync(id, audit, (t, h) => t?.HubMove?.Doubt is { } doubt ? Decision.Conflict($"{id} is in doubt ({doubt}): only a comparison ends that") : decide(t, h), ct);

    /// <summary>Nine digits last for 31 years. A clock that goes back is no danger while the registry is whole: a number is always above the last.</summary>
    private int SecondsNow() => (int)Math.Clamp((clock.GetUtcNow() - NumbersFrom).TotalSeconds, 1, MoveText.MadeInLimit);

    // ---- at the source

    /// <summary>Stops the tenant for the arrival of this generation, whose key the Job seals for.</summary>
    public async Task<RegistryResult> StopAsync(string id, int generation, string? encryptedColumns, Audit audit, CancellationToken ct)
    {
        var (arrival, why) = await FreeArrivalAsync(id, generation, ct);
        if (why is not null)
        {
            return RegistryResult.Conflict(why);
        }
        var stopped = await ChangeAsync(id, audit, (t, h) => TenantRules.StopForMove(t, h, arrival, encryptedColumns, Hub, SecondsNow()), ct);
        return stopped.Kind != ResultKind.Accepted || await RefusedMeanwhileAsync(id, audit, ct) is not { } refused ? stopped
            : refused with { Reason = $"the arrival was refused while the stop began: call it off. {refused.Reason}".TrimEnd() };
    }

    private async Task<(MoveRecord? Arrival, string? Why)> FreeArrivalAsync(string id, int generation, CancellationToken ct)
    {
        await OnePairAsync(ct);
        if (await EndedAsync(id, generation, ct) is { } ended)
        {
            return (null, ended);
        }
        var arrival = (await FindAsync(id, generation, RecordKinds.Arrival, ct))?.Record;
        return (arrival, arrival is null || arrival.Target == Hub ? null : NotThePeer(arrival.Target));
    }

    private IReadOnlyList<string> FormerNames => options.Former.Select(f => f.Name).ToList();

    private string? NotThePeer(string other) => options.Peers.Any(p => p.Name == other) ? null
        : options.Former.Any(p => p.Name == other) ? $"everything with {other} is closed: tenants move between {Hub} and {string.Join(", ", options.Peers.Select(p => p.Name))} now"
        : $"{other} is not a hub that {Hub} knows";

    /// <summary>
    /// Two hubs at a time. Two people have said in the settings that everything with a former hub is closed; here it is
    /// looked at. An arrival without an answer would leave a copy and a right there, and a list that was given to that hub
    /// would leave it the one that onboards.
    /// </summary>
    private async Task OnePairAsync(CancellationToken ct)
    {
        if (options.Former.Count == 0)
        {
            return;
        }
        var names = await store.ListAsync(ct);
        foreach (var move in names.Where(n => !n.StartsWith(IdList.Folder + "/", StringComparison.Ordinal)).GroupBy(n => n[..n.LastIndexOf('/')]))
        {
            if (move.Any(n => n.EndsWith("/" + RecordKinds.Taken, StringComparison.Ordinal) || n.EndsWith("/" + RecordKinds.Refused, StringComparison.Ordinal)))
            {
                continue;
            }
            var parts = move.First().Split('/');
            var record = (await FindAsync(parts[0], int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), parts[2], ct))!.Record;
            var other = record.Source == Hub ? record.Target : record.Source;
            if (options.Former.Any(f => f.Name == other))
            {
                throw new MoveRefusedException($"{move.Key} with {other} has no answer: `taken` or `refused` comes into this store before a move with another hub");
            }
        }
        if (TenantRules.WhyPairIsOpen((await ListsAsync(ct)).Select(l => l.List).ToList(), Hub, FormerNames) is { } open)
        {
            throw new MoveRefusedException(open);
        }
    }

    public async Task<RegistryResult> CallOffAsync(string id, Audit audit, CancellationToken ct)
    {
        // The last moment at which an order of the target can still keep the tenant closed.
        return await RefusedMeanwhileAsync(id, audit, ct) is { Kind: not ResultKind.Accepted } first ? first
            : await ChangeAsync(id, audit, (t, _) => TenantRules.CallOffMove(t), ct);
    }


    public async Task<RegistryResult> StartRehearsalAsync(string id, int generation, string? encryptedColumns, Audit audit, CancellationToken ct)
    {
        var (arrival, why) = await FreeArrivalAsync(id, generation, ct);
        return why is not null ? RegistryResult.Conflict(why)
            : await ChangeAsync(id, audit, (t, _) => TenantRules.StartRehearsal(t, arrival, encryptedColumns, Hub, SecondsNow()), ct);
    }

    public Task<RegistryResult> EndRehearsalAsync(string id, Audit audit, CancellationToken ct) => ChangeAsync(id, audit, (t, _) => TenantRules.EndRehearsal(t), ct);

    /// <summary>
    /// Signs which files a stop or a rehearsal made, once, and stores that. The row does not change: a <c>copied</c>
    /// gives no right, and one of a stop that has ended meanwhile is worth nothing.
    /// </summary>
    public async Task<RegistryResult> SayCopiedAsync(string id, string to, int generation, MadeIn madeIn, CancellationToken ct)
    {
        if (await EndedAsync(id, generation, ct) is { } ended)
        {
            return RegistryResult.Conflict(ended);
        }
        var arrival = await FindAsync(id, generation, RecordKinds.Arrival, ct);
        var jobs = await AskAsync(c => c.JobsAsync(id, ct));
        var row = await registry.GetAsync(id, ct);
        var (record, refused) = TenantRules.CopiedOf(row, madeIn, arrival?.Record, jobs, Hub);
        if (refused is not null)
        {
            return Refuse(refused);
        }
        if (record!.Target != to)
        {
            return RegistryResult.Conflict($"the `arrival` for generation {generation} in the store is of {record.Target}, not of {to}");
        }
        if (await FindAsync(id, generation, madeIn.Name, ct) is { } there)
        {
            // The mark may have risen since. What was signed stays, and the departure carries the mark of its own moment.
            if (there.Record with { Closed = record.Closed } != record)
            {
                return RegistryResult.Conflict($"{record.Name} is in the store and names another result: files that are made again need a new {(madeIn.Rehearsal ? "rehearsal" : "stop")}");
            }
            await KeepAsync(there, ct);
            return RegistryResult.Accepted(row!);
        }
        var signed = new SignedRecord(record, await book.SignAsync(record.Render(), ct));
        await store.PutAsync(record.Name, signed.File, ct);
        await KeepAsync(signed, ct);
        return RegistryResult.Accepted(row!);
    }

    public async Task<RegistryResult> DepartAsync(string id, string to, int generation, Audit audit, CancellationToken ct)
    {
        var row = await registry.GetAsync(id, ct);
        if (row is null)
        {
            return Refuse(Decision.NotFound());
        }
        if (row is { State: TenantStates.Departed, HubMove: { } left } && left.Hub == to && left.HubGeneration == generation)
        {
            return await SayAsync(id, audit, ct); // the row has departed already: the same record again
        }
        if (await EndedAsync(id, generation, ct) is { } ended)
        {
            return RegistryResult.Conflict(ended);
        }
        var arrival = await FindAsync(id, generation, RecordKinds.Arrival, ct);
        if (arrival is not null && arrival.Record.Target != to)
        {
            return RegistryResult.Conflict($"the `arrival` for generation {generation} in the store is of {arrival.Record.Target}, not of {to}");
        }
        var copied = row.HubMove is { Stop: > 0 and var stop } ? await FindAsync(id, generation, MadeIn.Stop(stop).Name, ct) : null;
        var jobs = await AskAsync(c => c.JobsAsync(id, ct));
        var build = await AskAsync(c => c.BuildAsync(id, ct));
        var departed = await ChangeAsync(id, audit, (t, h) => TenantRules.Depart(t, h, arrival?.Record, copied?.Record, jobs, build, Hub), ct);
        return departed.Kind == ResultKind.Accepted ? await SayAsync(id, audit, ct) : departed;
    }

    public async Task<RegistryResult> TakeBackAsync(string id, Audit audit, CancellationToken ct)
    {
        var (refusal, taken) = await registry.GetAsync(id, ct) is { State: TenantStates.Departed, HubMove.HubGeneration: { } generation }
            ? (await FindAsync(id, generation, RecordKinds.Refused, ct), await FindAsync(id, generation, RecordKinds.Taken, ct))
            : (null, null);
        return await ChangeAsync(id, audit, (t, _) => TenantRules.TakeBack(t, refusal?.Record, taken?.Record, Hub, clock.GetUtcNow()), ct);
    }

    /// <summary>Called by two offboarders, one after the other, with the same hub and generation: the arrival back removes the copy that is here.</summary>
    public Task<RegistryResult> AgreeToReturnAsync(string id, string from, int sourceGeneration, Audit audit, CancellationToken ct) =>
        ChangeAsync(id, audit, (t, _) => NotThePeer(from) is { } why ? Decision.Conflict(why) : TenantRules.AgreeToReturn(t, from, sourceGeneration, audit.Subject), ct);

    // ---- at the target

    /// <summary>
    /// Gives the arrival its generation. The Job that makes the key pair is rendered from the tenant file of this
    /// state. The same call again goes on with the same generation, and so with the same pair.
    /// </summary>
    public async Task<RegistryResult> ArriveAsync(ArrivalPlan plan, Audit audit, CancellationToken ct)
    {
        if (NotThePeer(plan.From) is { } stranger)
        {
            return RegistryResult.Conflict(stranger);
        }
        await OnePairAsync(ct);
        var row = await registry.GetAsync(plan.Id, ct);
        if (TenantRules.IsPrepared(row, plan))
        {
            return RegistryResult.Accepted(row!);
        }
        // The last arrival may have ended, and the row not know yet that its record is stored and its copy gone.
        if (row is { State: TenantStates.Refused, HubMove: { } last } && !(last.Stored && last.ArrivalGone)
            && await FinishRefusalAsync(row, audit, ct) is { Kind: not ResultKind.Accepted } unfinished)
        {
            return unfinished;
        }
        var highest = await HighestAsync(plan.Id, ct);
        return await ChangeAsync(plan.Id, audit, (t, _) => TenantRules.Arrive(t, plan, Hub, clock.GetUtcNow(), highest), ct);
    }

    /// <summary>
    /// Asked by the observer every round, for a return whose old copy is being removed. Once it is seen gone the file
    /// stops saying <c>oldCopy</c>, and only then the key pair is made.
    /// </summary>
    public async Task<RegistryResult> LookForOldCopyAsync(Tenant row, Audit audit, CancellationToken ct)
    {
        var gone = await AskAsync(c => c.OldCopyIsGoneAsync(row, ct));
        // What was seen is of this very row.
        return await ChangeAsync(row.Id, audit, (t, _) => t?.Version == row.Version && t.Generation == row.Generation ? TenantRules.OldCopySeenGone(t, gone) : Decision.Conflict("the row changed while the cluster was looked at"), ct);
    }

    /// <summary>With the key of this move the <c>arrival</c> is complete: it is signed and stored, and only then is a database made for the tenant.</summary>
    public async Task<RegistryResult> SayArrivalAsync(string id, string? key, Audit audit, CancellationToken ct)
    {
        var row = await registry.GetAsync(id, ct);
        var again = row is { State: TenantStates.Arriving, HubMove: { Paper: { } paper, Accepted: false } } && (key is null || MoveRecord.Parse(paper).Key == key);
        if (!again)
        {
            // The database of a tenant that had departed from here goes first: the new one needs its name.
            if (row is { State: TenantStates.Arriving, HubMove.OldCopy: true } && await LookForOldCopyAsync(row, audit, ct) is { Kind: not ResultKind.Accepted } still)
            {
                return still;
            }
            var jobs = await AskAsync(c => c.JobsAsync(id, ct));
            var given = await ChangeAsync(id, audit, (t, _) => TenantRules.GiveArrivalKey(t, jobs, key, Hub), ct);
            if (given.Kind != ResultKind.Accepted)
            {
                return given;
            }
        }
        return await SayAsync(id, audit, ct);
    }

    public async Task<RegistryResult> AcceptAsync(string id, Audit audit, CancellationToken ct)
    {
        if (await registry.GetAsync(id, ct) is not { State: TenantStates.Arriving, HubMove: { } move } row)
        {
            return await ChangeAsync(id, audit, (t, _) => TenantRules.Accept(t, null, null, [], Hub), ct);
        }
        // The store is read before anything else: two people may have given the tenant back while this hub was cut off.
        if (await FindAsync(id, row.Generation, RecordKinds.Refused, ct) is { } refusal)
        {
            return Ended(await EndAsync(id, refusal, audit, ct), refusal);
        }
        if (!move.Accepted)
        {
            var departure = await FindAsync(id, row.Generation, RecordKinds.Departure, ct);
            var jobs = await AskAsync(c => c.JobsAsync(id, ct));
            var accepted = await ChangeAsync(id, audit, (t, _) => TenantRules.Accept(t, departure?.Record, null, jobs, Hub), ct);
            if (accepted.Kind != ResultKind.Accepted)
            {
                return accepted;
            }
        }
        return await SayAsync(id, audit, ct);
    }

    public async Task<RegistryResult> RefuseAsync(string id, Audit audit, CancellationToken ct)
    {
        var row = await registry.GetAsync(id, ct);
        if (row is not { State: TenantStates.Refused, HubMove: { } last } || (last.Stored && last.ArrivalGone && last.Before is null))
        {
            var departure = row is { State: TenantStates.Arriving } ? await FindAsync(id, row.Generation, RecordKinds.Departure, ct) : null;
            var refused = await ChangeAsync(id, audit, (t, _) => TenantRules.Refuse(t, departure?.Record, Hub), ct);
            if (refused.Kind != ResultKind.Accepted)
            {
                return refused;
            }
            row = await registry.GetAsync(id, ct); // as it is now, with its new version
        }
        return await FinishRefusalAsync(row!, audit, ct);
    }

    /// <summary>Sees the copy and the key pair gone, and only then signs the refusal, if nobody else has.</summary>
    private async Task<RegistryResult> FinishRefusalAsync(Tenant row, Audit audit, CancellationToken ct)
    {
        // The database goes first: the old copy of a return, or the one of this arrival. The end of the pair has a Job of its own, after that.
        if (row.HubMove is { OldCopy: true })
        {
            var looked = await LookForOldCopyAsync(row, audit, ct);
            if (looked.Kind != ResultKind.Accepted)
            {
                return looked;
            }
            row = (await registry.GetAsync(row.Id, ct))!;
        }
        if (row.HubMove is { ArrivalGone: false })
        {
            var gone = await AskAsync(c => c.ArrivalIsGoneAsync(row, ct));
            var seen = await ChangeAsync(row.Id, audit, (t, _) => TenantRules.ArrivalSeenGone(t, gone), ct);
            if (seen.Kind != ResultKind.Accepted || seen.Tenant!.State != TenantStates.Refused)
            {
                return seen; // or a return that is over: the tenant is departed again
            }
        }
        return await SayAsync(row.Id, audit, ct);
    }

    // ---- at both

    /// <summary>
    /// Takes a record that a person brought from the other hub. It has to be one that this hub waits for: a name in
    /// the store is given once, and a record of another move would take the place of the right one.
    /// </summary>
    /// <param name="whyNot">Asked for the tenant of the record, once that is believed: nothing changes for one that is in doubt.</param>
    public async Task<RegistryResult> ReceiveAsync(string file, Audit audit, CancellationToken ct, Func<string, CancellationToken, Task<string?>>? whyNot = null)
    {
        var record = (await book.OpenAsync(file, ct)).Record;
        if (whyNot is not null && await whyNot(record.Tenant, ct) is { } doubt)
        {
            return RegistryResult.Conflict(doubt);
        }
        var row = await registry.GetAsync(record.Tenant, ct);
        var here = record.Target == Hub;
        if (NotThePeer(here ? record.Source : record.Target) is { } former && await store.ReadAsync(record.Name, ct) != file && !await AnswersAsync(record, ct))
        {
            return RegistryResult.Conflict(former);
        }
        var why = (record.Kind, here) switch
        {
            (RecordKinds.Arrival, false) => row is null ? Decision.NotFound()
                : row.Env != record.Env ? Decision.Conflict($"the record is of environment {record.Env}, not {row.Env}")
                : await store.ReadAsync(record.Name, ct) == file ? null // brought again
                : TenantRules.WhyNotThisNumber(record.Generation, Math.Max(row.Generation, await HighestAsync(record.Tenant, ct))) is { } used ? Decision.Conflict(used) : null,
            (RecordKinds.Copied, true) => IsInUse(row, record) ? null : Unless(TenantRules.TakeCopied(row, record, Hub)),
            (RecordKinds.Departure, true) => row is null ? Decision.NotFound()
                : row.State != TenantStates.Arriving || row.Generation != record.Generation || row.HubMove?.Hub != record.Source || TenantRules.FileWord(row) == TenantRules.Prepared
                    ? Decision.Conflict($"no arrival from {record.Source} waits for a departure to generation {record.Generation}") : null,
            // A target may refuse an arrival to which the tenant never left. It changes nothing here, and closes that move.
            (RecordKinds.Refused, false) when await AnswersAsync(record, ct) && await store.ReadAsync(MoveRecord.NameOf(record.Tenant, record.Generation, RecordKinds.Departure), ct) is null
                && row is not { State: TenantStates.Departed, HubMove.Stored: false } => null,
            (RecordKinds.Taken or RecordKinds.Refused, false) => TenantRules.WhyNotForThisDeparture(row, record, Hub),
            // Whatever state the row says: this hub may have been shut out, and its registry may be older than the refusal.
            // But only of an arrival that it knows: a number is stored for good, and the next one has to be above it.
            (RecordKinds.Refused, true) => (row?.Generation == record.Generation && row.HubMove?.Hub == record.Source && row.Env == record.Env) || await AnswersAsync(record, ct)
                ? null : Decision.Conflict($"this hub knows no arrival of {record.Tenant} as generation {record.Generation}"),
            _ => Decision.Conflict($"this hub says `{record.Kind}` itself"),
        };
        if (why is not null)
        {
            return Refuse(why);
        }
        await store.PutAsync(record.Name, file, ct);
        logger.LogInformation("moves: {Record} from {Source} to {Target} is in the store", record.Name, record.Source, record.Target);
        switch (record.Kind)
        {
            case RecordKinds.Copied when !IsInUse(row, record):
                return await ChangeAsync(record.Tenant, audit, (t, _) => TenantRules.TakeCopied(t, record, Hub), ct);
            case RecordKinds.Taken when row!.HubMove is not { Taken: true }:
                return await TakenAsync(record, audit, ct);
            case RecordKinds.Refused when !here:
                return await OrderOfARefusalAsync(record, audit, ct);
            case RecordKinds.Refused when here && row is not null && TenantRules.EndArrival(row, record, Hub).Kind == ResultKind.Accepted:
                return await ChangeAsync(record.Tenant, audit, (t, _) => TenantRules.EndArrival(t, record, Hub), ct);
            default:
                return row is null ? new RegistryResult(ResultKind.Accepted) : RegistryResult.Accepted(row);
        }
    }

    /// <summary>
    /// The order that a refusal carries: the event, if no event has this record, and the mark, if the row does not have it. Neither is
    /// taken from the other, nor from the store. The answer names the order each time that the record is brought.
    /// </summary>
    private async Task<RegistryResult> OrderOfARefusalAsync(MoveRecord record, Audit audit, CancellationToken ct)
    {
        var arrival = (await FindAsync(record.Tenant, record.Generation, RecordKinds.Arrival, ct))?.Record;
        var written = (await registry.EventsAsync(record.Tenant, ct)).Any(e => e.Kind == EventKinds.RefusedWithOrder && (string?)e.Detail?["digest"] == record.Digest);
        var row = await registry.GetAsync(record.Tenant, ct);
        var (change, says) = TenantRules.OrderOfARefusal(row, record, arrival, written);
        if (change is null)
        {
            return new RegistryResult(ResultKind.Accepted, row, says);
        }
        var done = await ChangeAsync(record.Tenant, audit, (t, _) => TenantRules.OrderOfARefusal(t, record, arrival, written).Change ?? Decision.Conflict("the row changed meanwhile: the same call again"), ct);
        if (done.Kind == ResultKind.Accepted)
        {
            logger.LogError("moves: ALERT: {Tenant}: {Reason}", record.Tenant, done.Reason);
        }
        return done;
    }

    /// <summary>The refusal of the arrival for which the tenant is stopped, when it is in the store: it may have come while the stop began.</summary>
    private async Task<RegistryResult?> RefusedMeanwhileAsync(string id, Audit audit, CancellationToken ct) =>
        await registry.GetAsync(id, ct) is { State: TenantStates.Departing, HubMove.ArrivalGeneration: { } generation } && await FindAsync(id, generation, RecordKinds.Refused, ct) is { } refusal
            ? await OrderOfARefusalAsync(refusal.Record, audit, ct) : null;

    /// <summary>An answer to an arrival that is in this store: it is taken from a former hub too, because it closes something.</summary>
    private async Task<bool> AnswersAsync(MoveRecord record, CancellationToken ct) => record.Kind is RecordKinds.Taken or RecordKinds.Refused
        // Two targets may have given one number: the arrival has to be of the hub that answers.
        && (await FindAsync(record.Tenant, record.Generation, RecordKinds.Arrival, ct))?.Record is { } arrival && (arrival.Source, arrival.Target, arrival.Env) == (record.Source, record.Target, record.Env);

    private async Task<RegistryResult> TakenAsync(MoveRecord record, Audit audit, CancellationToken ct)
    {
        var refusal = await FindAsync(record.Tenant, record.Generation, RecordKinds.Refused, ct);
        var taken = await ChangeAsync(record.Tenant, audit, (t, _) => TenantRules.TakenArrived(t, record, refusal?.Record, Hub), ct);
        if (taken.Kind == ResultKind.Accepted && ClosedMarks.Rank(taken.Tenant!.HubMove!.Mark) > ClosedMarks.Rank(record.Closed))
        {
            logger.LogError("moves: ALERT: {Tenant} is ordered closed here ({Here}), and {Target} took it as closed `{There}`: the order has to be given there",
                record.Tenant, taken.Tenant.HubMove.Mark, record.Target, record.Closed);
        }
        return taken;
    }

    /// <summary>
    /// The highest generation that this hub has used or seen for an id: its own row's, and every one in its store,
    /// whichever hub gave it. A target asks for it, so that the number that it gives is free at the source.
    /// </summary>
    public async Task<int> HighestUsedAsync(string id, CancellationToken ct) => Math.Max((await registry.GetAsync(id, ct))?.Generation ?? 0, await HighestAsync(id, ct));

    private async Task<int> HighestAsync(string id, CancellationToken ct) =>
        (await store.ListAsync(ct)).Where(n => n.StartsWith(id + "/", StringComparison.Ordinal))
            .Select(n => int.TryParse(n.Split('/')[1], System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : throw new RecordStoreException($"{n} in the store is not the name of a record"))
            .DefaultIfEmpty(0).Max();

    /// <summary>Whether something of this arrival has ended already: then a new departure to it could never be stored, and the tenant would stay departed.</summary>
    private async Task<string?> EndedAsync(string id, int generation, CancellationToken ct) =>
        (await store.ListAsync(ct)).FirstOrDefault(n => new[] { RecordKinds.Departure, RecordKinds.Refused, RecordKinds.Taken }.Any(k => n == MoveRecord.NameOf(id, generation, k))) is { } there
            ? $"the arrival for generation {generation} is used: {there} is in the store. The target prepares another" : null;

    /// <summary>The same record brought again: there is nothing to do.</summary>
    private static bool IsInUse(Tenant? row, MoveRecord copied) =>
        row is { State: TenantStates.Arriving, HubMove: { } move } && row.Generation == copied.Generation && move.Hub == copied.Source && move.Left == copied.Left
        && (copied.MadeIn!.Rehearsal ? (move.RehearsalRun, move.RehearsalCopied) : (move.CopiedStop, move.Copied)) == (copied.MadeIn.Number, copied.Result);

    private static Decision? Unless(Decision decision) => decision.Kind == ResultKind.Accepted ? null : decision;

    /// <summary>The signed file of a record, to hand to the other hub; null when it is not in the store.</summary>
    public async Task<string?> FileAsync(string id, int generation, string last, CancellationToken ct) => (await FindAsync(id, generation, last, ct))?.File;

    /// <summary>
    /// Signs and stores the record that the row has to say, if the store does not have it, and tells the row. An
    /// arrival that finds a refusal in the store ends, also after the row was accepted.
    /// </summary>
    private async Task<RegistryResult> SayAsync(string id, Audit audit, CancellationToken ct)
    {
        var row = await registry.GetAsync(id, ct);
        if (row is not { HubMove: { Paper: { } paper } move })
        {
            return RegistryResult.Conflict("the row has no record to say");
        }
        var record = MoveRecord.Parse(paper);
        if (move.Stored)
        {
            // The row remembers that it was stored. Whether it is there, the store says.
            return await FindAsync(id, record.Generation, record.Kind, ct) is { } stored && stored.Record == record ? RegistryResult.Accepted(row)
                : throw new RecordStoreException($"the row says that {record.Name} is stored, and the store does not have it: it came back from an older copy. {MoveWitness.WayOut}");
        }
        if (record.Target == Hub && await FindAsync(id, record.Generation, RecordKinds.Refused, ct) is { } refusal && refusal.Record != record)
        {
            // When a refusal is what the row had to say, it is said already, by the two people who signed this one.
            var ended = await EndAsync(id, refusal, audit, ct);
            return record.Kind == RecordKinds.Refused ? ended : Ended(ended, refusal);
        }
        if (await FindAsync(id, record.Generation, record.Kind, ct) is { } there)
        {
            if (there.Record != record)
            {
                return RegistryResult.Conflict($"the store has another {record.Name} than the row: the registry may be older than the store, and nothing is written (ADR 0017)");
            }
            await KeepAsync(there, ct);
        }
        else
        {
            try
            {
                var signed = new SignedRecord(record, await book.SignAsync(paper, ct));
                await store.PutAsync(record.Name, signed.File, ct);
                await KeepAsync(signed, ct);
            }
            catch (MoveRefusedException) when (record.Kind == RecordKinds.Taken)
            {
                // Between the look and the write two people gave the tenant back. The store decides.
                if (await FindAsync(id, record.Generation, RecordKinds.Refused, ct) is not { } came)
                {
                    throw;
                }
                return Ended(await EndAsync(id, came, audit, ct), came);
            }
        }
        return await ChangeAsync(id, audit, (t, _) => TenantRules.RecordStored(t, paper, clock.GetUtcNow()), ct);
    }

    /// <summary>Once the store has it, before the row says so: a record of this hub that nobody else has is in the registry too.</summary>
    private Task KeepAsync(SignedRecord record, CancellationToken ct) => papers is null ? Task.CompletedTask : papers.KeepAsync(record.Record.Name, record.File, ct);

    private Task<RegistryResult> EndAsync(string id, SignedRecord refusal, Audit audit, CancellationToken ct) =>
        ChangeAsync(id, audit, (t, _) => TenantRules.EndArrival(t, refusal.Record, Hub), ct);

    /// <summary>The answer to a caller who wanted something else than the end of the arrival.</summary>
    private static RegistryResult Ended(RegistryResult ended, SignedRecord refusal) => ended.Kind != ResultKind.Accepted ? ended
        : RegistryResult.Conflict($"a `refused` for generation {refusal.Record.Generation} is in the store{(refusal.Record.ShutOut is null ? "" : ", signed by two people in the place of this hub")}: the arrival has ended");

    /// <summary>A record of the store, believed only with its signature and under its own name. One that is there and cannot be believed stops the step.</summary>
    private async Task<SignedRecord?> FindAsync(string id, int generation, string last, CancellationToken ct)
    {
        var name = MoveRecord.NameOf(id, generation, last);
        if (await store.ReadAsync(name, ct) is not { } file)
        {
            return null;
        }
        try
        {
            return await book.OpenAsync(file, ct) is { } signed && signed.Record.Name == name ? signed : throw new MoveRefusedException("it is another record");
        }
        catch (MoveRefusedException e)
        {
            throw new RecordStoreException($"{name} in the store cannot be believed: {e.Message}");
        }
    }

    /// <summary>When the <c>arrival</c> of this generation was signed; null when the store has none.</summary>
    public async Task<DateTimeOffset?> ArrivalSignedAtAsync(string id, int generation, CancellationToken ct) => (await FindAsync(id, generation, RecordKinds.Arrival, ct))?.SignedAt;

    /// <summary>The Jobs of this tenant's moves as the cluster has them, with what each said. Only shown: nothing is tried again because of it.</summary>
    public Task<IReadOnlyList<MoveJob>> JobsAsync(string id, CancellationToken ct) => AskAsync(c => c.JobsAsync(id, ct));

    /// <summary>What the cluster says. No reader, or one that fails, stops the step.</summary>
    private async Task<T> AskAsync<T>(Func<IMoveCluster, Task<T>> ask)
    {
        if (cluster is null)
        {
            throw new RecordStoreException("this service has no reader for the Jobs of a move");
        }
        try
        {
            return await ask(cluster);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException)
        {
            throw new RecordStoreException($"the cluster cannot be read: {e.Message}");
        }
    }

    private static RegistryResult Refuse(Decision decision) => new(decision.Kind, Reason: decision.Reason);

    // ---- the lists of ids

    /// <summary>Why an id is not onboarded as new, and how many lists were seen when that was answered.</summary>
    public async Task<(string? Why, int ListsSeen)> WhyNotOnboardAsync(string id, CancellationToken ct)
    {
        var lists = await ListsAsync(ct);
        var row = await registry.GetAsync(id, ct);
        var why = TenantRules.WhyNotOnboard(row, id, lists.Select(l => l.List).ToList(), Hub, options.OnboardsFirst, FormerNames);
        // The row may be the thing that was lost. The hub's own records are the witness: whatever the registry says,
        // an id that left is not new here, nor is one that a record places here and no row knows.
        if (why is null && await LastMoveAsync(id, ct) is { } move)
        {
            why = move.IsNotHere ? $"the records of this hub say that this id is not new: {move.Said.Name}, with {move.Hub}. It comes back only as an arrival"
                : row is null ? $"the records of this hub say that the tenant is here ({move.Said.Name}), and the registry does not know it: the comparison comes first (ADR 0017)"
                : null;
        }
        return (why, lists.LastOrDefault()?.List.Number ?? 0);
    }

    private async Task<MoveState?> LastMoveAsync(string id, CancellationToken ct)
    {
        var records = new List<MoveRecord>();
        foreach (var name in (await store.ListAsync(ct)).Where(n => n.StartsWith(id + "/", StringComparison.Ordinal)))
        {
            var parts = name.Split('/');
            records.Add(int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var generation) && await FindAsync(id, generation, parts[^1], ct) is { } signed
                ? signed.Record : throw new RecordStoreException($"{name} in the store cannot be read"));
        }
        return MoveHistory.Of(id, records, Hub);
    }

    /// <summary>Signs the list of every id of this hub, which closes the onboarding here and opens it at the other hub once that has it.</summary>
    public async Task<SignedIdList> CloseOnboardingAsync(string to, Audit audit, CancellationToken ct)
    {
        if (NotThePeer(to) is { } stranger)
        {
            throw new MoveRefusedException(stranger);
        }
        await OnePairAsync(ct);
        var lists = await ListsAsync(ct);
        if (lists.LastOrDefault() is { } last && last.List.Source == Hub && last.List.Target == to)
        {
            return last; // signed and stored already
        }
        var holder = lists.LastOrDefault()?.List.Target ?? options.OnboardsFirst;
        if (holder != Hub)
        {
            throw new MoveRefusedException($"new customers are onboarded at {holder}: this hub has nothing to close");
        }
        var number = (lists.LastOrDefault()?.List.Number ?? 0) + 1;
        // With every id that this hub was told of: the next hub must not take one that is still at a hub before this one.
        var told = lists.SelectMany(l => l.List.Ids).ToList();
        // And every id of the store: a registry may have lost the row, and the records still know it.
        told.AddRange((await store.ListAsync(ct)).Where(n => !n.StartsWith(IdList.Folder + "/", StringComparison.Ordinal)).Select(n => n.Split('/')[0]));
        var closing = await registry.CloseOnboardingAsync(number, ids => new IdList(number, Hub, to, ids.Concat(told).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()).Render(), audit, ct);
        if (closing.Number != number || closing.Paper is null || IdList.Parse(closing.Paper).Target != to)
        {
            throw new MoveRefusedException($"the registry has signed list {closing.Number} for another hub, or the store does not have it");
        }
        await store.PutAsync(IdList.NameOf(number), await book.SignAsync(closing.Paper, ct), ct);
        return (await ListsAsync(ct))[^1];
    }

    /// <summary>Takes the list of the other hub: from here on this hub onboards, and no id that is on it.</summary>
    public async Task<SignedIdList> ReceiveListAsync(string file, CancellationToken ct)
    {
        var signed = await book.OpenListAsync(file, ct);
        var lists = await ListsAsync(ct);
        // The first list of a pair may have a higher number: it has the ids of the pairs before.
        var expected = lists.LastOrDefault() is { } before ? before.List.Number + 1 : signed.List.Number;
        if (lists.Any(l => l.File == file))
        {
            return signed;
        }
        if (NotThePeer(signed.List.Source) is { } stranger)
        {
            throw new MoveRefusedException(stranger);
        }
        if (signed.List.Target != Hub || signed.List.Number != expected || signed.List.Source != (lists.LastOrDefault()?.List.Target ?? options.OnboardsFirst))
        {
            throw new MoveRefusedException($"list {signed.List.Number} of {signed.List.Source} for {signed.List.Target} does not follow the {lists.Count} in the store");
        }
        await store.PutAsync(signed.List.Name, file, ct);
        return signed;
    }

    public async Task<string?> ListFileAsync(int number, CancellationToken ct) => (await ListsAsync(ct)).SingleOrDefault(l => l.List.Number == number)?.File;

    private async Task<IReadOnlyList<SignedIdList>> ListsAsync(CancellationToken ct)
    {
        var lists = new List<SignedIdList>();
        foreach (var name in (await store.ListAsync(ct)).Where(n => n.StartsWith(IdList.Folder + "/", StringComparison.Ordinal)))
        {
            try
            {
                var signed = await book.OpenListAsync(await store.ReadAsync(name, ct) ?? throw new MoveRefusedException("it is gone"), ct);
                lists.Add(signed.List.Name == name ? signed : throw new MoveRefusedException("it is another list"));
            }
            catch (MoveRefusedException e)
            {
                throw new RecordStoreException($"{name} in the store cannot be believed: {e.Message}");
            }
        }
        return lists.OrderBy(l => l.List.Number).ToList();
    }
}

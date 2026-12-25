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
    ILogger<MoveService> logger, IMoveCluster? cluster = null)
{
    private static readonly DateTimeOffset NumbersFrom = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private string Hub => options.Hub;

    /// <summary>Nine digits last for 31 years. A clock that goes back is no danger while the registry is whole: a number is always above the last.</summary>
    private int SecondsNow() => (int)Math.Clamp((clock.GetUtcNow() - NumbersFrom).TotalSeconds, 1, MoveText.MadeInLimit);

    // ---- at the source

    public Task<RegistryResult> StopAsync(string id, Audit audit, CancellationToken ct) => registry.MoveAsync(id, audit, (t, h) => TenantRules.StopForMove(t, h, SecondsNow()), ct);

    public Task<RegistryResult> CallOffAsync(string id, Audit audit, CancellationToken ct) => registry.MoveAsync(id, audit, (t, _) => TenantRules.CallOffMove(t), ct);

    public Task<RegistryResult> StartRehearsalAsync(string id, Audit audit, CancellationToken ct) => registry.MoveAsync(id, audit, (t, h) => TenantRules.StartRehearsal(t, h, SecondsNow()), ct);

    public Task<RegistryResult> EndRehearsalAsync(string id, Audit audit, CancellationToken ct) => registry.MoveAsync(id, audit, (t, _) => TenantRules.EndRehearsal(t), ct);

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
        var history = row is null ? [] : (await registry.EventsAsync(id, ct)).Where(e => e.Generation == row.Generation).Reverse().Select(e => (e.Kind, e.Subject)).ToList();
        var (record, refused) = TenantRules.CopiedOf(row, history, madeIn, arrival?.Record, jobs, Hub);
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
            return there.Record with { Closed = record.Closed } == record ? RegistryResult.Accepted(row!)
                : RegistryResult.Conflict($"{record.Name} is in the store and names another result: files that are made again need a new {(madeIn.Rehearsal ? "rehearsal" : "stop")}");
        }
        await store.PutAsync(record.Name, await book.SignAsync(record.Render(), ct), ct);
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
        var departed = await registry.MoveAsync(id, audit, (t, h) => TenantRules.Depart(t, h, arrival?.Record, copied?.Record, jobs, build, Hub), ct);
        return departed.Kind == ResultKind.Accepted ? await SayAsync(id, audit, ct) : departed;
    }

    public async Task<RegistryResult> TakeBackAsync(string id, Audit audit, CancellationToken ct)
    {
        var (refusal, taken) = await registry.GetAsync(id, ct) is { State: TenantStates.Departed, HubMove.HubGeneration: { } generation }
            ? (await FindAsync(id, generation, RecordKinds.Refused, ct), await FindAsync(id, generation, RecordKinds.Taken, ct))
            : (null, null);
        return await registry.MoveAsync(id, audit, (t, _) => TenantRules.TakeBack(t, refusal?.Record, taken?.Record, Hub, clock.GetUtcNow()), ct);
    }

    public Task<RegistryResult> AskCopyGraceEndAsync(string id, int generation, string reason, Audit audit, CancellationToken ct) =>
        registry.MoveAsync(id, audit, (t, _) => TenantRules.AskCopyGraceEnd(t, generation, audit.Subject, reason), ct);

    public Task<RegistryResult> EndCopyGraceAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        registry.MoveAsync(id, audit, (t, _) => TenantRules.EndCopyGrace(t, generation, audit.Subject, clock.GetUtcNow()), ct);

    // ---- at the target

    /// <summary>
    /// Gives the arrival its generation. The Job that makes the key pair is rendered from the tenant file of this
    /// state. The same call again goes on with the same generation, and so with the same pair.
    /// </summary>
    public async Task<RegistryResult> ArriveAsync(ArrivalPlan plan, Audit audit, CancellationToken ct)
    {
        if (options.Peers.All(p => p.Name != plan.From))
        {
            return RegistryResult.Conflict($"{plan.From} is not a hub that {Hub} knows");
        }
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
        return await registry.MoveAsync(plan.Id, audit, (t, _) => TenantRules.Arrive(t, plan, Hub, clock.GetUtcNow(), highest), ct);
    }

    /// <summary>With the key of this move the <c>arrival</c> is complete: it is signed and stored, and only then is a database made for the tenant.</summary>
    public async Task<RegistryResult> SayArrivalAsync(string id, string? key, Audit audit, CancellationToken ct)
    {
        var row = await registry.GetAsync(id, ct);
        var again = row is { State: TenantStates.Arriving, HubMove: { Paper: { } paper, Accepted: false } } && (key is null || MoveRecord.Parse(paper).Key == key);
        if (!again)
        {
            var jobs = await AskAsync(c => c.JobsAsync(id, ct));
            var given = await registry.MoveAsync(id, audit, (t, _) => TenantRules.GiveArrivalKey(t, jobs, key, Hub), ct);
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
            return await registry.MoveAsync(id, audit, (t, _) => TenantRules.Accept(t, null, null, [], Hub), ct);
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
            var accepted = await registry.MoveAsync(id, audit, (t, _) => TenantRules.Accept(t, departure?.Record, null, jobs, Hub), ct);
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
        if (row is not { State: TenantStates.Refused, HubMove: { } last } || (last.Stored && last.ArrivalGone))
        {
            var departure = row is { State: TenantStates.Arriving } ? await FindAsync(id, row.Generation, RecordKinds.Departure, ct) : null;
            var refused = await registry.MoveAsync(id, audit, (t, _) => TenantRules.Refuse(t, departure?.Record, Hub), ct);
            if (refused.Kind != ResultKind.Accepted)
            {
                return refused;
            }
            row = refused.Tenant;
        }
        return await FinishRefusalAsync(row!, audit, ct);
    }

    /// <summary>Sees the copy and the key pair gone, and only then signs the refusal, if nobody else has.</summary>
    private async Task<RegistryResult> FinishRefusalAsync(Tenant row, Audit audit, CancellationToken ct)
    {
        if (row.HubMove is { ArrivalGone: false })
        {
            var gone = await AskAsync(c => c.ArrivalIsGoneAsync(row.Id, row.Generation, ct));
            var seen = await registry.MoveAsync(row.Id, audit, (t, _) => TenantRules.ArrivalSeenGone(t, gone), ct);
            if (seen.Kind != ResultKind.Accepted)
            {
                return seen;
            }
        }
        return await SayAsync(row.Id, audit, ct);
    }

    // ---- at both

    /// <summary>
    /// Takes a record that a person brought from the other hub. It has to be one that this hub waits for: a name in
    /// the store is given once, and a record of another move would take the place of the right one.
    /// </summary>
    public async Task<RegistryResult> ReceiveAsync(string file, Audit audit, CancellationToken ct)
    {
        var record = (await book.OpenAsync(file, ct)).Record;
        var row = await registry.GetAsync(record.Tenant, ct);
        var here = record.Target == Hub;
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
            (RecordKinds.Taken or RecordKinds.Refused, false) => TenantRules.WhyNotForThisDeparture(row, record, Hub),
            // Whatever state the row says: this hub may have been shut out, and its registry may be older than the refusal.
            // But only of an arrival that it knows: a number is stored for good, and the next one has to be above it.
            (RecordKinds.Refused, true) => row?.Generation == record.Generation || await store.ReadAsync(MoveRecord.NameOf(record.Tenant, record.Generation, RecordKinds.Arrival), ct) is not null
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
                return await registry.MoveAsync(record.Tenant, audit, (t, _) => TenantRules.TakeCopied(t, record, Hub), ct);
            case RecordKinds.Taken when row!.HubMove is not { Taken: true }:
                return await TakenAsync(record, audit, ct);
            case RecordKinds.Refused when here && row is not null && TenantRules.EndArrival(row, record, Hub).Kind == ResultKind.Accepted:
                return await registry.MoveAsync(record.Tenant, audit, (t, _) => TenantRules.EndArrival(t, record, Hub), ct);
            default:
                return row is null ? new RegistryResult(ResultKind.Accepted) : RegistryResult.Accepted(row);
        }
    }

    private async Task<RegistryResult> TakenAsync(MoveRecord record, Audit audit, CancellationToken ct)
    {
        var refusal = await FindAsync(record.Tenant, record.Generation, RecordKinds.Refused, ct);
        var taken = await registry.MoveAsync(record.Tenant, audit, (t, _) => TenantRules.TakenArrived(t, record, refusal?.Record, Hub), ct);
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
        if (move.Stored)
        {
            return RegistryResult.Accepted(row);
        }
        var record = MoveRecord.Parse(paper);
        if (record.Target == Hub && await FindAsync(id, record.Generation, RecordKinds.Refused, ct) is { } refusal)
        {
            // When a refusal is what the row had to say, it is said already, whoever signed it.
            var ended = await EndAsync(id, refusal, audit, ct);
            return record.Kind == RecordKinds.Refused ? ended : Ended(ended, refusal);
        }
        if (await FindAsync(id, record.Generation, record.Kind, ct) is { } there)
        {
            if (there.Record != record)
            {
                return RegistryResult.Conflict($"the store has another {record.Name} than the row: the registry may be older than the store, and nothing is written (ADR 0017)");
            }
        }
        else
        {
            try
            {
                await store.PutAsync(record.Name, await book.SignAsync(paper, ct), ct);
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
        return await registry.MoveAsync(id, audit, (t, _) => TenantRules.RecordStored(t, paper, clock.GetUtcNow()), ct);
    }

    private Task<RegistryResult> EndAsync(string id, SignedRecord refusal, Audit audit, CancellationToken ct) =>
        registry.MoveAsync(id, audit, (t, _) => TenantRules.EndArrival(t, refusal.Record, Hub), ct);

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
        var why = TenantRules.WhyNotOnboard(row, id, lists.Select(l => l.List).ToList(), Hub, options.OnboardsFirst);
        // The row may be the thing that was lost. The hub's own records are the witness: whatever the registry says,
        // an id that left is not new here, nor is one that a record places here and no row knows.
        if (why is null && await LastMoveAsync(id, ct) is { } move)
        {
            why = move.IsNotHere ? $"the records of this hub say that this id is not new: {move.Said.Name}, with {move.Hub}. It comes back only as an arrival"
                : row is null ? $"the records of this hub say that the tenant is here ({move.Said.Name}), and the registry does not know it: the comparison comes first (ADR 0017)"
                : null;
        }
        return (why, lists.Count);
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
        if (options.Peers.All(p => p.Name != to))
        {
            throw new MoveRefusedException($"{to} is not a hub that {Hub} knows");
        }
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
        var number = lists.Count + 1;
        var closing = await registry.CloseOnboardingAsync(number, ids => new IdList(number, Hub, to, ids).Render(), audit, ct);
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
        var expected = lists.Count + 1;
        if (lists.Any(l => l.File == file))
        {
            return signed;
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

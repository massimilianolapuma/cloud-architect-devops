using System.Collections.Concurrent;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;
using Xunit.Abstractions;

namespace TenantManager.Tests.Moves;

/// <summary>
/// Four witnesses of one tenant at one hub: the registry, the tenants repository, the record store, and the last known list;
/// beside them the cluster, and the store of the other hub. A real move is played, every moment of it is kept, and **the disaster
/// comes at every one of them**. Each witness then comes back from any earlier moment, or is lost, in every combination; the other hub and
/// the cluster are as they are at that moment. Each combination goes through the comparison, and what that writes through the guard of the
/// service in normal mode, and has to hold what D11 asks for:
/// <list type="bullet">
/// <item>(a) nobody can open a tenant that is elsewhere by the newest witness;</item>
/// <item>(b) nothing is deleted or set to a purge without an order, and nothing can be deleted that was accepted here;</item>
/// <item>(c) an order to close is never lost: a suspension given on the restored registry holds whatever wins;</item>
/// <item>(d) the list never stops, the hub writes for every tenant that is not in doubt, and a second comparison changes nothing;</item>
/// <item>(e) a doubt ends with what exists at that moment: the store of the other hub, or two people after it has turned away, or taken, what may still be on its way.</item>
/// </list>
/// </summary>
public sealed class MoveWitnessTests(ITestOutputHelper output)
{
    private static readonly Audit Omar = new("omar", "t"), Rita = new("rita", "t"), Ada = new("ada", "t");
    private static readonly CancellationToken No = CancellationToken.None;

    /// <summary>One hub at one moment. <paramref name="Away"/>: the tenant is, or may be, at the other hub. <paramref name="Accepted"/>: the generations in which it lives here since an acceptance.</summary>
    private sealed record Moment(string What, Tenant? Row, string? File, string? List, IReadOnlyDictionary<string, string> Store, bool Away, int? Accepted, bool Ordered, IReadOnlyDictionary<string, string> Papers, IReadOnlyDictionary<string, string> Other);

    public static TheoryData<string, string> Histories => new()
    {
        { "it left", Records.A }, { "it came", Records.B }, { "it left, and was given back", Records.A }, { "it came, and was refused", Records.B },
        { "it left, and came back", Records.A }, { "it left, and its return was refused", Records.A }, { "it came, and left again", Records.B }, { "it left, came back, and left again", Records.A },
        { "it left closed", Records.A }, { "it was only prepared, and given up", Records.B }, { "it came, and was offboarded", Records.B }, { "it left, and its copy was offboarded", Records.A },
    };

    /// <summary>The moments of one hub, in their order. The other hub plays its part and is not kept.</summary>
    private sealed class Story
    {
        private readonly HubInMemory _a = new(Records.A), _b = new(Records.B);
        private readonly string _hub;

        public Story(string hub)
        {
            _hub = hub;
            _a.Registry.Seed(new Tenant("acme", "Acme test", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UnixEpoch));
        }

        public List<Moment> Moments { get; } = [];

        private bool _ordered;

        private void Keep(string what)
        {
            var hub = _hub == Records.A ? _a : _b;
            var other = _hub == Records.A ? _b : _a;
            var row = hub.Row;
            var records = hub.Store.Files.ToDictionary(f => f.Key, f => f.Value);
            // The truth, from both hubs: it is away once this hub's departure is stored and no refusal of it is in this store.
            var said = MoveHistory.Of("acme", records.Values.Select(f => MoveRecord.Parse(WordSeal.TextOf(f))), _hub);
            Moments.Add(new Moment(what, row, row is null or { State: TenantStates.Deleted } ? null : GitCliWriter.Render(OutboxProcessor.SpecOf(row)),
                KnownList.Write([.. hub.Registry.SnapshotAsync(No).Result], DateTimeOffset.UnixEpoch).ToJsonString(), records,
                IsAway(_hub, said, other.Row is not null),
                said?.To == MovedTo.Here ? said.Here : null, _ordered, new Dictionary<string, string>(hub.Registry.Papers), new Dictionary<string, string>(other.Store.Files)));
        }

        private async Task Must(string what, Task<RegistryResult> step)
        {
            var result = await step;
            Assert.True(result.Kind == ResultKind.Accepted, $"{what}: {result.Reason}");
            Keep(what);
        }

        private static async Task Carry(HubInMemory from, HubInMemory to, string name)
        {
            var result = await to.Moves.ReceiveAsync(from.Store.Files[name], Omar, No);
            Assert.True(result.Kind == ResultKind.Accepted, $"{name}: {result.Reason}");
        }

        private void Ready(HubInMemory hub)
        {
            Assert.True(hub.Registry.TransitionAsync(hub.Row!, TenantStates.Ready, null, EventKinds.Ready, null, null, null, No).Result);
            Keep("ready");
        }

        private (HubInMemory From, HubInMemory To) Way(bool back) => back ? (_b, _a) : (_a, _b);

        private async Task<int> Prepare(bool back)
        {
            var (from, to) = Way(back);
            await Must("prepared", to.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-a", from.Name, from.Row!.Generation, Records.Build, ""), Omar, No));
            to.Cluster.MadeThePair(to.Row!);
            await Must("arrival", to.Moves.SayArrivalAsync("acme", null, Omar, No));
            await Carry(to, from, $"acme/{to.Row!.Generation}/arrival");
            Keep("arrival carried");
            return to.Row!.Generation;
        }

        private async Task Leave(bool back, int g)
        {
            var (from, to) = Way(back);
            await Must("stopped", from.Moves.StopAsync("acme", g, "", Omar, No));
            var stop = from.Row!.HubMove!.Stop;
            from.Cluster.RanAtTheSource(from.Row!, "data");
            await Must("copied", from.Moves.SayCopiedAsync("acme", to.Name, g, MadeIn.Stop(stop), No));
            await Carry(from, to, $"acme/{g}/copied-{stop}");
            Keep("copied carried");
            to.Cluster.Loaded(to.Row!, "data");
            // Killed after the row and before the store, and then the same call again.
            from.Store.FailWrites = true;
            await Assert.ThrowsAsync<RecordStoreException>(() => from.Moves.DepartAsync("acme", to.Name, g, Omar, No));
            from.Store.FailWrites = false;
            Keep("departure not stored");
            await Must("departed", from.Moves.DepartAsync("acme", to.Name, g, Omar, No));
            await Carry(from, to, $"acme/{g}/departure");
            Keep("departure carried");
        }

        private async Task Take(bool back, int g)
        {
            var (from, to) = Way(back);
            to.Store.FailWrites = true;
            await Assert.ThrowsAsync<RecordStoreException>(() => to.Moves.AcceptAsync("acme", Omar, No));
            to.Store.FailWrites = false;
            Keep("taken not stored");
            await Must("accepted", to.Moves.AcceptAsync("acme", Omar, No));
            await Carry(to, from, $"acme/{g}/taken");
            Keep("taken carried");
            if (to.Row!.State == TenantStates.Provisioning)
            {
                Ready(to);
            }
        }

        private async Task Move(bool back)
        {
            var g = await Prepare(back);
            await Leave(back, g);
            await Take(back, g);
        }

        private async Task Agree(bool back = true)
        {
            var (from, to) = Way(back);
            foreach (var who in new[] { Rita, Ada })
            {
                await Must("agreed", to.Moves.AgreeToReturnAsync("acme", from.Name, from.Row!.Generation, who, No));
            }
        }

        public async Task Play(string history)
        {
            Keep("before");
            switch (history)
            {
                case "it left" or "it came":
                    await Move(false);
                    break;
                case "it came, and was offboarded" or "it left, and its copy was offboarded":
                    await Move(false);
                    var of = _hub == Records.A ? _a : _b;
                    await of.Registry.RequestOffboardingAsync("acme", Rita, No);
                    _ordered = true;
                    await Must("offboarded", of.Registry.ApproveOffboardingAsync("acme", Ada, 30, No));
                    break;
                case "it left closed":
                    await Must("suspended", _a.Registry.SuspendAsync("acme", Omar, No));
                    await Move(false);
                    break;
                case "it left, and was given back" or "it came, and was refused":
                    var g = await Prepare(false);
                    await Leave(false, g);
                    await Must("refused", _b.Moves.RefuseAsync("acme", Omar, No));
                    await Carry(_b, _a, $"acme/{g}/refused");
                    Keep("refused carried");
                    await Must("taken back", _a.Moves.TakeBackAsync("acme", Omar, No));
                    await Must("resumed", _a.Registry.ResumeAsync("acme", Rita, No));
                    break;
                case "it was only prepared, and given up":
                    await Must("prepared", _b.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-a", Records.A, 1, Records.Build, ""), Omar, No));
                    await Must("refused", _b.Moves.RefuseAsync("acme", Omar, No));
                    break;
                case "it left, and its return was refused":
                    await Move(false);
                    await Agree();
                    var back = await Prepare(true);
                    await Leave(true, back);
                    await Must("return refused", _a.Moves.RefuseAsync("acme", Omar, No));
                    break;
                default:
                    await Move(false);
                    await Agree();
                    await Move(true);
                    if (history == "it left, came back, and left again")
                    {
                        await Agree(back: false);
                        var again = await Prepare(false);
                        await Leave(false, again);
                    }
                    break;
            }
        }
    }

    /// <summary>What a witness holds, and the first moment at which it held that. Two moments that look the same to it are one.</summary>
    private static List<(T Value, int From)> Distinct<T>(List<Moment> moments, Func<Moment, T> of, Func<T, string> key) =>
        moments.Select((m, i) => (Value: of(m), From: i)).GroupBy(v => key(v.Value)).Select(g => g.First()).ToList();

    private static string Key(IReadOnlyDictionary<string, string> store) => string.Join('\n', store.Keys.Order(StringComparer.Ordinal));

    private static bool IsAway(string hub, MoveState? said, bool livesThere) =>
        said?.To is MovedTo.Elsewhere or MovedTo.Taken || (said?.To is MovedTo.Arriving or MovedTo.Refused && livesThere) || (hub == Records.B && said is null);

    private static readonly ConcurrentDictionary<string, MoveRecord?> Believed = new();
    private static readonly ConcurrentDictionary<string, KnownList> Lists = new();

    /// <summary>What a recovery finds, and what it leaves.</summary>
    private sealed class World(string hub, Tenant? row, IReadOnlyDictionary<string, string> papers, string? file, IReadOnlyDictionary<string, string> store, string? list, Moment? cluster)
    {
        private readonly KnownList? _list = list is null ? null : Lists.GetOrAdd(list, KnownList.Parse);
        private readonly List<IncidentOrder> _orders = [];

        public InMemoryTenantRegistry Registry { get; } = RegistryOf(row, papers);

        public string? File { get; set; } = file;

        public InMemoryRecordStore Store { get; } = StoreOf(store);

        public Tenant? Row => Registry.GetAsync("acme", No).Result;

        public World Order(string order, int generation, string by)
        {
            _orders.Add(new IncidentOrder("acme", generation, order, by, DateTimeOffset.UnixEpoch, null));
            return this;
        }

        public void Bring(IReadOnlyDictionary<string, string> records)
        {
            foreach (var (name, text) in records.Where(r => !Store.Files.ContainsKey(r.Key)))
            {
                Store.PutAsync(name, text, No).Wait();
            }
        }

        public async Task<Entry?> Compare()
        {
            // Of an arrival that was only prepared, or given up then, nothing is on a cluster.
            var there = cluster?.Row is { State: not TenantStates.Deleted } lives && TenantRules.FileWord(lives) != TenantRules.Prepared && !(lives.State == TenantStates.Refused && lives.HubMove?.Build is null)
                ? new ClusterTenant(new ClusterVoice(lives.Generation, lives.State is TenantStates.Ready or TenantStates.Provisioning ? Closedness.Active : Closedness.Suspended), "prod", "standard", false)
                {
                    Database = ClusterTenant.DataThere, DatabaseDeclared = true, HasNamespace = true,
                } : null;
            var moves = await MovesRead.ReadAsync(Store, Book(hub), new PlacementOptions { StandardCluster = "pool-a" }, No, Believed, Registry.Papers);
            return Comparison.Of(new RecoverySources(new IncidentFile("INC-1", _orders, "x"), await Registry.SnapshotAsync(No),
                new RepositoryHead(new string('a', 40), true, File is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["tenants/acme.yaml"] = File }), [], _list,
                new Dictionary<string, ClusterSnapshot?> { ["pool-a"] = cluster is null ? null : new("pool-a", there is null ? new Dictionary<string, ClusterTenant>() : new Dictionary<string, ClusterTenant> { ["acme"] = there }, "x") },
                new RestoredTo(RestoredTo.Unknown, RestoredTo.Unknown), moves, null, []), DateTimeOffset.UnixEpoch).Entries.SingleOrDefault(e => e.Id == "acme");
        }

        /// <summary>As the recovery writes a signed list: the kept records, the row with its event, the file.</summary>
        public async Task Write(Entry entry)
        {
            foreach (var kept in entry.PutBack)
            {
                await kept.PutBackAsync(No);
            }
            Assert.True(entry.Row is null || await Registry.WriteAsync(entry.AsRead, entry.Row, No));
            File = entry.File is null ? File : entry.File.Content;
        }

        /// <summary>What the service in normal mode says to a write for this tenant, and for any other.</summary>
        public async Task<(string? Acme, string? Others)> Guard()
        {
            var (why, doubts) = await new MoveGuard(Registry, null, Store, Book(hub)).LookAsync(No);
            return (why ?? doubts.GetValueOrDefault("acme").Why, why ?? doubts.FirstOrDefault(d => d.Key != "acme").Value.Why);
        }
    }

    private static InMemoryTenantRegistry RegistryOf(Tenant? row, IReadOnlyDictionary<string, string> papers)
    {
        var registry = new InMemoryTenantRegistry();
        if (row is not null)
        {
            registry.Seed(row);
        }
        foreach (var (name, file) in papers)
        {
            registry.Papers[name] = file;
        }
        return registry;
    }

    private static MoveBook Book(string hub) => new(HubInMemory.OptionsOf(hub), new WordSeal(HubInMemory.KeyOf(hub)));

    private static InMemoryRecordStore StoreOf(IReadOnlyDictionary<string, string> files)
    {
        var store = new InMemoryRecordStore();
        foreach (var (name, file) in files)
        {
            store.Files[name] = file;
        }
        return store;
    }

    private static bool IsOpen(Tenant t) => t.State is TenantStates.Provisioning or TenantStates.Ready or TenantStates.Migrating;

    /// <summary>Whether it opens by itself, or one operator could open it. Who suspended it is somebody else, so nothing but the state stands in the way.</summary>
    private static bool CanOpen(Tenant t) => IsOpen(t) || TenantRules.Resume(t, [(EventKinds.Suspended, "somebody")], "omar").Kind == ResultKind.Accepted;

    private static bool CanBeDeletedByARefusal(Tenant t, int generation) => t.Generation == generation && (t.State == TenantStates.Refused || TenantRules.Refuse(t, null, Records.A).Kind == ResultKind.Accepted);

    [Theory]
    [MemberData(nameof(Histories))]
    public async Task WhateverComesBack_AtEveryMoment(string history, string hub)
    {
        var story = new Story(hub);
        await story.Play(history);
        var faults = new Dictionary<string, (int Count, string First)>();
        var (all, doubts, people) = (0, 0, 0);
        void Fault(string rule, string who, string what)
        {
            var kind = $"{rule} {what}";
            lock (faults)
            {
                faults[kind] = faults.TryGetValue(kind, out var f) ? (f.Count + 1, f.First) : (1, who);
            }
        }
        var seenBefore = new ConcurrentDictionary<string, bool>();
        for (var end = 0; end < story.Moments.Count; end++)
        {
            await At(story.Moments[..(end + 1)]);
        }
        output.WriteLine($"{history}: {all} combinations, {doubts} in doubt, {people} of them ended by two people");
        Assert.True(faults.Count == 0, $"{history}, {all} combinations:\n" + string.Join('\n', faults.OrderByDescending(f => f.Value.Count).Take(10).Select(f => $"x{f.Value.Count} {f.Key}\n     first: {f.Value.First}")));

        async Task At(List<Moment> moments)
        {
            var last = moments.Count - 1;
            var now = moments[last];
            string Of(int i) => i < 0 ? "nothing" : moments[i].What;

            // The witnesses as they are at that moment leave no doubt, and change nothing of the row's place.
            if (now.Row is not null)
            {
                var whole = new World(hub, now.Row, now.Papers, now.File, now.Store, now.List, now);
                var entry = await whole.Compare();
                static string Place(Tenant t) => IsOpen(t) ? "open" : t.State;
                // One that was given back is suspended after every recovery, until a person resumes it: the records say no more. One that is stopped is called off.
                var back = MoveHistory.Of("acme", now.Store.Values.Select(f => MoveRecord.Parse(WordSeal.TextOf(f))), hub)?.To == MovedTo.Back;
                var expected = back ? TenantStates.Suspended : now.Row.State == TenantStates.Departing ? TenantStates.Suspended : Place(now.Row);
                if (entry?.Doubt is not null || entry?.Wanted is not { } wanted || (Place(wanted), wanted.Generation) != (expected, now.Row.Generation))
                {
                    Fault("(now)", Of(last), $"{now.Row.State}/{now.Row.Generation} comes out as {entry?.Wanted?.State}/{entry?.Wanted?.Generation} {entry?.Doubt}");
                }
                if ((await new World(hub, now.Row, now.Papers, now.File, now.Store, now.List, now).Guard()).Acme is { } stops)
                {
                    Fault("(now)", Of(last), $"the guard stops {now.Row.State}: {stops}");
                }
            }

            var rows = Distinct(moments, m => m.Row, r => r is null ? "" : $"{r with { Version = 0, UpdatedAt = default }}");
            var files = Distinct(moments, m => m.File, f => f ?? "");
            var stores = Distinct(moments, m => m.Store, Key);
            var lists = Distinct(moments, m => m.List!, l => l);
            var ages = from row in rows.Append((Value: null, From: -1)).DistinctBy(r => r.Value is null ? "" : $"{r.Value}") from store in stores select (row, store);
            await Parallel.ForEachAsync(ages, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (age, _) => await Each(age.row, age.store));

            async Task Each((Tenant? Value, int From) row, (IReadOnlyDictionary<string, string> Value, int From) store)
            {
            foreach (var file in files.Append((Value: null, From: -1)).DistinctBy(f => f.Value))
            foreach (var list in lists.Append((Value: null!, From: -1)))
            foreach (var cluster in new[] { now, null })
            {
                // The same witnesses at a later moment are the same again, unless the cluster or the other hub has moved on.
                if (!seenBefore.TryAdd($"{row.From} {store.From} {file.From} {list.From} {(cluster is null ? "lost" : $"{cluster.Row?.State}/{cluster.Row?.Generation}")} {Key(now.Other)}", true))
                {
                    continue;
                }
                Interlocked.Increment(ref all);
                var who = $"disaster at `{Of(last)}`: registry of `{Of(row.From)}`, Git of `{Of(file.From)}`, store of `{Of(store.From)}`, list of `{Of(list.From)}`, cluster {(cluster is null ? "lost" : "of now")}";
                List<int> seen = [.. new[] { row.From, file.From, store.From, list.From }.Select(i => Math.Max(i, 0))];
                var papers = row.From < 0 ? new Dictionary<string, string>() : moments[row.From].Papers;
                World Fresh() => new(hub, row.Value, papers, file.Value, store.Value, list.Value, cluster);
                if (row.Value is not null && (await Fresh().Guard()).Acme is null)
                {
                    await Look("normal mode, " + who, Fresh(), row.Value, [seen[0], seen[2]], false);
                }
                foreach (var order in new[] { null, IncidentOrder.Open })
                {
                    if (order is null || now.Row is not null)
                    {
                        await Through(who + (order is null ? "" : ", opened by name"), order is null ? Fresh() : Fresh().Order(order, now.Row!.Generation, "Bruno"), seen, ordered: false);
                    }
                }
                // Somebody closes it on the registry that came back, before anybody compares. The file that is there is closed.
                if (row.Value is not null && Fresh() is var closed && (await closed.Registry.SuspendAsync("acme", Omar, No)).Kind == ResultKind.Accepted)
                {
                    closed.File = closed.File is null ? null : GitCliWriter.Closed(closed.File) ?? closed.File;
                    var whole = false;
                    if (moments[Math.Max(row.From, list.From) is var saw and >= 0 ? saw : 0].Store.Keys.Except(store.Value.Keys).Any())
                    {
                        whole = true;
                        closed.Bring(now.Other); // the store lost a head that was seen: the whole hub waits for that
                    }
                    await Through(who + ", suspended before the comparison", closed, seen, ordered: true, whole);
                }
            }
            }

            async Task Through(string who, World world, List<int> seen, bool ordered, bool brought = false)
            {
                if (await Recover(who, world, seen, ordered, brought) is not { Doubt: not null } first)
                {
                    return;
                }
                Interlocked.Increment(ref doubts);
                // The way out begins at what the signed list has written.
                world.Bring(now.Other);
                if (await Recover(who + ", then the other hub's records", world, seen, ordered, brought: true) is not { Doubt: not null } still)
                {
                    return;
                }
                Interlocked.Increment(ref people);
                var generation = int.Parse(still.Doubt.Split("The generation to name is ")[1].Split(';')[0]);
                // The other hub refuses what waits there for a departure, so that one which is still on its way is turned away.
                var theirs = now.Other.Values.Select(f => MoveRecord.Parse(WordSeal.TextOf(f))).ToList();
                var other = hub == Records.A ? Records.B : Records.A;
                world.Bring(theirs.Where(r => r.Kind == RecordKinds.Arrival && r.Source == hub && !theirs.Any(d => d.Generation == r.Generation && d.Kind is RecordKinds.Departure or RecordKinds.Refused))
                    .Select(r => new MoveRecord(RecordKinds.Refused, r.Source, r.Target, r.Env, r.Tenant, r.Generation, ClosedMarks.None) { Departure = MoveRecord.NoDeparture })
                    .ToDictionary(r => r.Name, r => WordSeal.Sign(r.Render(), HubInMemory.KeyOf(other))));
                var order = still.Doubt.Contains("that generation is here", StringComparison.Ordinal) ? IncidentOrder.NeverHere : IncidentOrder.NoMove;
                world.Order(order, generation, "Bruno").Order(order, generation, "Carla");
                var end = await Recover(who + ", then the other hub's records and two people", world, seen, ordered, brought: true);
                if (end is { Doubt: not null, HandOut: { } taken })
                {
                    // The other hub takes it, and gives it back.
                    world.Bring(new Dictionary<string, string> { [taken.Name] = await taken.FileAsync(No) });
                    end = await Recover(who + ", then the other hub's records and two people, and the other hub took it", world, seen, ordered, brought: true);
                }
                if (end is { Doubt: { } stuck })
                {
                    Fault("(e)", who, $"no way out: {stuck}");
                }
            }

            async Task<Entry?> Recover(string who, World world, List<int> seen, bool ordered, bool brought = false)
            {
                var (before, fileBefore) = (world.Row, world.File);
                Entry? entry;
                try
                {
                    entry = await world.Compare();
                }
                catch (RecoveryRefusedException e)
                {
                    Fault("(d)", who, $"the whole list stops: {e.Message}");
                    return null;
                }
                if (entry is null || entry.Verdict.Kind == VerdictKind.Unknown)
                {
                    return null; // no source knows the tenant at all
                }
                if (entry.Undecided is { } undecided)
                {
                    Fault("(d)", who, $"the list cannot be written: {undecided}");
                    return null;
                }
                var wanted = entry.Wanted!;
                var what = $"{wanted.State}/{wanted.Generation}{(entry.Doubt is null ? "" : " in doubt")}";
                await world.Write(entry);
                await Look(who, world, wanted, seen, brought);

                var mayGo = seen.Any(i => moments[i].Ordered);
                if ((wanted.HeldPurge is not null || wanted.PurgeAfter is not null || wanted.HubMove?.PurgeAfter is not null || wanted.State == TenantStates.Deleting) && !mayGo && !who.Contains("two people", StringComparison.Ordinal))
                {
                    Fault("(b)", who, $"{what} has a purge, and nobody ordered one");
                }
                if (wanted.State == TenantStates.Deleted && before?.State != TenantStates.Deleted && !mayGo && !who.Contains("two people", StringComparison.Ordinal)
                    && seen.Any(i => moments[i].Row is { } r && r.Generation == wanted.Generation && (r.State is not (TenantStates.Arriving or TenantStates.Refused or TenantStates.Deleted) || r.HubMove is { Build: not null, Stored: true })))
                {
                    Fault("(b)", who, $"{what}, and it was more than prepared");
                }
                if (wanted.State == TenantStates.Refused && before?.State != TenantStates.Refused && !world.Store.Files.ContainsKey($"acme/{wanted.Generation}/refused") && !seen.Any(i => moments[i].Row is { State: TenantStates.Refused } r && r.Generation == wanted.Generation))
                {
                    Fault("(b)", who, $"{what}, and nobody refused it");
                }
                if (entry.Doubt is not null && ((world.File is null) != (fileBefore is null) && world.File is null
                    || (world.File is { } f && new[] { "oldCopy:", "rehearsal:", "\"refused\"", "\"prepared\"", "\"purge\"" }.Any(asks => f.Contains(asks, StringComparison.Ordinal)))))
                {
                    Fault("(b)", who, $"{what}: its file asks for a removal");
                }
                if (world.File != fileBefore && world.File?.Contains("oldCopy:", StringComparison.Ordinal) == true)
                {
                    Fault("(b)", who, $"{what}: the list begins a removal");
                }
                if ((entry.Doubt is not null || ordered) && (IsOpen(wanted) || (world.File is { } open && !open.Contains("lifecycle: \"suspended\"", StringComparison.Ordinal) && !open.Contains("lifecycle: \"purge\"", StringComparison.Ordinal))))
                {
                    Fault("(c)", who, $"{what} is not closed");
                }
                if (ordered && TenantStates.IsOfMove(wanted.State) && wanted.HubMove!.Mark == ClosedMarks.None)
                {
                    Fault("(c)", who, $"{what} forgets the order");
                }

                var (acme, others) = await world.Guard();
                if (others is not null || (acme is not null && entry.Doubt is null))
                {
                    Fault("(d)", who, $"{what}, and then the service writes nothing: {others ?? acme}");
                }
                if (acme is null && entry.Doubt is not null)
                {
                    Fault("(d)", who, $"{what}, and the service does not know it: {entry.Doubt}");
                }
                try
                {
                    var again = await world.Compare();
                    if (again!.Undecided is not null || again.Row is not null || again.File is not null || again.PutBack.Count > 0)
                    {
                        Fault("(d)", who, $"{what}, and a second comparison writes {again.Undecided} {again.Row?.Wanted.State}/{again.Row?.Wanted.Generation} {again.Row?.EventKind} {again.File?.Content}");
                    }
                }
                catch (RecoveryRefusedException e)
                {
                    Fault("(d)", who, $"{what}, and a second comparison stops: {e.Message}");
                }
                return entry;
            }

            async Task Look(string who, World world, Tenant wanted, List<int> seen, bool brought)
            {
                if ((await world.Guard()).Acme is not null)
                {
                    return; // in doubt: whatever its row says, nobody opens or refuses it
                }
                var what = $"{wanted.State}/{wanted.Generation}";
                // Once everything that exists is here, that is the newest witness: a departure that no other hub ever saw, and that is lost here, took nobody away.
                var records = world.Store.Files.Values.Select(f => MoveRecord.Parse(WordSeal.TextOf(f))).ToList();
                var said = MoveHistory.Of("acme", records, hub);
                if (CanOpen(wanted) && (brought ? IsAway(hub, said, true) : moments[seen.Max()].Away))
                {
                    Fault("(a)", who, $"{what} can be opened, and {(brought ? "by all that is there" : $"at `{Of(seen.Max())}`")} it is away");
                }
                // Nor can anybody accept what was refused: the refusal may be at the other hub, or on its way there. One that is in this store ends the arrival at the call.
                if (wanted is { State: TenantStates.Arriving, HubMove.Accepted: false } && !who.StartsWith("normal", StringComparison.Ordinal)
                    && !records.Any(r => r.Kind == RecordKinds.Refused && r.Generation == wanted.Generation)
                    && seen.Any(i => moments[i].Row is { State: TenantStates.Refused } r && r.Generation == wanted.Generation))
                {
                    Fault("(a)", who, $"{what} can be accepted, and it was refused");
                }
                foreach (var g in seen.Select(i => moments[i].Accepted).OfType<int>().Concat(records.Where(r => r.Kind == RecordKinds.Taken && r.Target == hub).Select(r => r.Generation)).Distinct())
                {
                    if (CanBeDeletedByARefusal(wanted, g))
                    {
                        Fault("(b)", who, $"{what}: a refusal deletes what was accepted");
                    }
                }
            }
        }
    }
}

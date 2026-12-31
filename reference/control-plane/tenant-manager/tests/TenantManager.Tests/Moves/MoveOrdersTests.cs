using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Recovery;

namespace TenantManager.Tests.Moves;

/// <summary>
/// Three hubs, one tenant, and random orders of everything that people and services do in a move: any request at any
/// hub, any record shown again at any time, and registries that are brought back from any earlier moment and compared
/// with what is left. It is not a search of every order: the model does that, and with three hubs only in part.
/// <para>
/// After every step: the tenant is open at most at one hub, and only at the one that has it. After every restore the
/// comparison opens nobody who is elsewhere, and is not refused. Records are read in other orders and say the same.
/// </para>
/// </summary>
public sealed class MoveOrdersTests
{
    private static readonly Audit Omar = new("omar", "orders");
    private static readonly string[] Hubs = [Records.A, Records.B, Records.C];
    private static CancellationToken None => CancellationToken.None;

    private sealed class Ticking : TimeProvider
    {
        private long _seconds;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(Interlocked.Increment(ref _seconds));
    }

    /// <summary>What a backup, or a repository that is as old, brings back.</summary>
    private sealed record Moment(Tenant? Row, string? File);

    private sealed class Hub(string name, TimeProvider clock)
    {
        public HubInMemory Of { get; } = new(name, clock: clock);

        public List<Moment> Backups { get; } = [new(null, null)];

        public List<RemovedFile> Removals { get; } = [];

        public Tenant? Row => Of.Row;

        public string? File => Row is { } row && row.State != TenantStates.Deleted ? GitCliWriter.Render(OutboxProcessor.SpecOf(row)) : null;
    }

    // Not 10: it happens to have no return after a refusal, and each run has to have one to say something.
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 9), 11, 12, 13];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task InEveryOrder_TheTenantIsOpenAtOneHubAtMost(int seed)
    {
        var random = new Random(seed);
        var clock = new Ticking();
        var hubs = Hubs.ToDictionary(n => n, n => new Hub(n, clock));
        hubs[Records.A].Of.Registry.Seed(new Tenant("acme", "Acme test", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        var owner = Records.A;
        var (moves, restores, back) = (0, 0, 0);
        var trail = new List<string>();
        for (var step = 0; step < 25_000; step++)
        {
            var hub = hubs[Hubs[random.Next(3)]];
            var other = hubs[Hubs.Where(n => n != hub.Of.Name).ElementAt(random.Next(2))];
            var before = hub.Of.Store.Files.Count;
            var what = await PlayAsync(random, hub, other);
            if (what is null)
            {
                continue;
            }
            trail.Add($"{hub.Of.Name}: {what}");
            if (what == "restore")
            {
                restores++;
            }
            if (what == "return")
            {
                back++;
            }
            // Whose the tenant is: the last hub that stored a `taken` of its own.
            if (hub.Of.Store.Files.Count > before && what == "accept")
            {
                owner = hub.Of.Name;
                moves++;
            }
            string Trail() => string.Join(" > ", trail.TakeLast(40));
            var open = hubs.Values.Where(h => h.Row?.State is TenantStates.Provisioning or TenantStates.Ready).Select(h => h.Of.Name).ToList();
            Assert.True(open.Count <= 1 && open.All(o => o == owner), $"seed {seed}, step {step}: open at {string.Join(" and ", open)}, and {owner} has it. {Trail()}");
            // The guard of the service lets every row pass that no accident made older, also between a record and its row.
            foreach (var h in hubs.Values)
            {
                var why = await new MoveGuard(h.Of.Registry, null, h.Of.Store, new MoveBook(HubInMemory.OptionsOf(h.Of.Name), new WordSeal(HubInMemory.KeyOf(h.Of.Name)))).WhyNotAsync("acme", None);
                Assert.True(why is null, $"seed {seed}, step {step}: {why}. {Trail()}");
            }
            if (what is "restore" or "accept" or "return" or "depart")
            {
                foreach (var h in hubs.Values)
                {
                    var records = h.Of.Store.Files.Where(f => !f.Key.StartsWith('_')).Select(f => MoveRecord.Parse(WordSeal.TextOf(f.Value))).ToArray();
                    var said = MoveHistory.Of("acme", records, h.Of.Name);
                    Assert.True(h.Of.Name == owner || said is null or { IsNotHere: true }, $"seed {seed}, step {step}: the records of {h.Of.Name} say {said?.To}, and {owner} has it. {Trail()}");
                    Assert.Equal(said, MoveHistory.Of("acme", records.OrderBy(_ => random.Next()).ToArray(), h.Of.Name));
                }
            }
        }
        // Not an empty walk.
        Assert.True(moves >= 3 && restores >= 20 && back >= 1, $"seed {seed}: {moves} moves, {back} returns after a refusal, {restores} restores. Now {string.Join(", ", hubs.Values.Select(h => $"{h.Of.Name} {h.Row?.State}/{h.Row?.Generation}"))}. {string.Join(" > ", trail.TakeLast(25))}");
    }

    /// <summary>One request or one accident; null when it was refused or had no meaning.</summary>
    private static async Task<string?> PlayAsync(Random random, Hub hub, Hub other)
    {
        var (it, row) = (hub.Of, hub.Row);
        async Task<string?> Did(string what, Task<RegistryResult> step)
        {
            try
            {
                return (await step).Kind == ResultKind.Accepted ? what : null;
            }
            catch (Exception e) when (e is MoveRefusedException or RecordStoreException)
            {
                return null;
            }
        }
        if (random.Next(12) == 0)
        {
            hub.Backups.Add(new Moment(row, hub.File));
        }
        switch (random.Next(18))
        {
            case 0:
                // The number that a person was told: the highest that the source has used, or only its row's.
                var told = random.Next(5) > 0 ? await other.Of.Moves.HighestUsedAsync("acme", None) : other.Row?.Generation ?? 0;
                return other.Row is null ? null : await Did("arrive", it.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-a", other.Of.Name, told, Records.Build, ""), Omar, None));
            case 1 or 2:
                if (row is { State: TenantStates.Arriving })
                {
                    if (TenantRules.FileWord(row) == TenantRules.Prepared)
                    {
                        it.Cluster.MadeThePair(row);
                    }
                    else if (row.HubMove!.Copied is not null)
                    {
                        it.Cluster.Loaded(row, "data");
                    }
                }
                else if (row is { State: TenantStates.Departing })
                {
                    it.Cluster.RanAtTheSource(row, "data");
                }
                return null;
            case 3:
                return await Did("say arrival", it.Moves.SayArrivalAsync("acme", null, Omar, None));
            case 4:
                var free = it.Store.Files.Keys.Where(k => k.EndsWith("/arrival", StringComparison.Ordinal)).Select(k => MoveRecord.Parse(WordSeal.TextOf(it.Store.Files[k]))).Where(a => a.Source == it.Name).OrderBy(a => a.Generation).ToList();
                return free.Count == 0 ? null : await Did("stop", it.Moves.StopAsync("acme", free[random.Next(4) == 0 ? random.Next(free.Count) : free.Count - 1].Generation, "", Omar, None));
            case 5:
                return random.Next(6) > 0 ? null : await Did("call off", it.Moves.CallOffAsync("acme", Omar, None));
            case 6 or 7:
                var arrivals = it.Store.Files.Keys.Where(k => k.EndsWith("/arrival", StringComparison.Ordinal)).Select(k => MoveRecord.Parse(WordSeal.TextOf(it.Store.Files[k]))).Where(a => a.Source == it.Name).ToList();
                if (arrivals.Count == 0 || row?.HubMove is not { } move)
                {
                    return null;
                }
                var to = arrivals.FirstOrDefault(a => a.Generation == move.ArrivalGeneration && random.Next(6) > 0) ?? arrivals[random.Next(arrivals.Count)];
                return random.Next(2) == 0 ? await Did("copied", it.Moves.SayCopiedAsync("acme", to.Target, to.Generation, MadeIn.Stop(Math.Max(1, move.Stop)), None))
                    : await Did("depart", it.Moves.DepartAsync("acme", to.Target, to.Generation, Omar, None));
            case 8 or 9 or 10 or 11:
                // Any record of the other hub, of any time, brought here; every second time one of the move that this hub is in.
                var names = other.Of.Store.Files.Keys.ToList();
                if (random.Next(2) == 0 && row is not null)
                {
                    var now = names.Where(n => n.StartsWith($"acme/{(row.State == TenantStates.Departed ? row.HubMove!.HubGeneration : row.Generation)}/", StringComparison.Ordinal)).ToList();
                    names = now.Count > 0 ? now : names;
                }
                return names.Count == 0 ? null : await Did("bring", it.Moves.ReceiveAsync(other.Of.Store.Files[names[random.Next(3) == 0 ? random.Next(names.Count) : names.Count - 1 - random.Next(Math.Min(4, names.Count))]], Omar, None));
            case 12:
                return await Did("accept", it.Moves.AcceptAsync("acme", Omar, None));
            case 13:
                return random.Next(60) > 0 ? null : await Did("refuse", it.Moves.RefuseAsync("acme", Omar, None));
            case 14:
                return await Did("return", it.Moves.TakeBackAsync("acme", Omar, None));
            case 15:
                if (row is { State: TenantStates.Provisioning })
                {
                    return await it.Registry.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, None) ? "ready" : null;
                }
                return row is { State: TenantStates.Suspended } ? await Did("resume", it.Registry.ResumeAsync("acme", Omar, None))
                    : random.Next(8) == 0 ? await Did("suspend", it.Registry.SuspendAsync("acme", Omar, None)) : null;
            case 16:
                if (row is not { State: TenantStates.Departed, HubMove.Taken: true })
                {
                    return null;
                }
                if (random.Next(2) == 0)
                {
                    // Two people agree to the arrival back, for the number that the other hub says it has.
                    var number = other.Row is null ? 0 : await other.Of.Moves.HighestUsedAsync("acme", None);
                    await it.Moves.AgreeToReturnAsync("acme", other.Of.Name, number, new Audit("rita", "t"), None);
                    await it.Moves.AgreeToReturnAsync("acme", other.Of.Name, number, new Audit("ada", "t"), None);
                    return await Did("arrive back", it.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-a", other.Of.Name, number, Records.Build, ""), Omar, None));
                }
                var file = GitCliWriter.Render(OutboxProcessor.SpecOf(row with { State = TenantStates.Deleting, HubMove = null }));
                await it.Registry.TransitionAsync(hub.Row!, TenantStates.Deleting, null, EventKinds.PurgeStarted, null, null, null, None);
                await it.Registry.TransitionAsync(hub.Row!, TenantStates.Deleted, null, EventKinds.Deleted, null, null, null, None);
                hub.Removals.Insert(0, new RemovedFile("acme", new string('c', 40), "tenant(acme): offboard", true, file));
                return "purge the copy";
            default:
                return random.Next(40) > 0 ? null : await RestoreAsync(random, hub);
        }
    }

    /// <summary>The registry of some earlier moment, Git of now or of then, the cluster as it is, and the whole comparison.</summary>
    private static async Task<string> RestoreAsync(Random random, Hub hub)
    {
        var (row, fileNow) = (hub.Row, hub.File);
        var then = hub.Backups[random.Next(hub.Backups.Count)];
        if (then.Row is null)
        {
            hub.Of.Registry.Forget("acme");
        }
        else
        {
            hub.Of.Registry.Seed(then.Row);
        }
        // A file of then is only there while the offboarding commit that removed it is not.
        var file = random.Next(2) == 0 || hub.Removals.Count > 0 ? fileNow : then.File;
        var there = row is not null && row.State != TenantStates.Deleted && TenantRules.FileWord(row) != TenantRules.Prepared
            ? new ClusterTenant(new ClusterVoice(row.Generation, row.State is TenantStates.Ready or TenantStates.Provisioning ? Closedness.Active : Closedness.Suspended), "prod", "standard", false)
            {
                Database = ClusterTenant.DataThere, DatabaseDeclared = true, HasNamespace = true,
            }
            : null;
        var moves = await MovesRead.ReadAsync(hub.Of.Store, new MoveBook(HubInMemory.OptionsOf(hub.Of.Name), new WordSeal(HubInMemory.KeyOf(hub.Of.Name))), new PlacementOptions { StandardCluster = "pool-a" }, None);
        var list = Comparison.Of(new RecoverySources(
            new IncidentFile("INC-1", random.Next(2) == 0 ? [] : [new IncidentOrder("acme", row?.Generation ?? 1, IncidentOrder.Open, "Bruno", DateTimeOffset.UnixEpoch, null)], "x"),
            await hub.Of.Registry.SnapshotAsync(None), new RepositoryHead(new string('a', 40), true, file is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["tenants/acme.yaml"] = file }),
            hub.Removals, null, new Dictionary<string, ClusterSnapshot?> { ["pool-a"] = new("pool-a", there is null ? new Dictionary<string, ClusterTenant>() : new Dictionary<string, ClusterTenant> { ["acme"] = there }, "x") },
            new RestoredTo(RestoredTo.Unknown, RestoredTo.Unknown), moves, null, []), DateTimeOffset.UnixEpoch);
        foreach (var entry in list.Entries)
        {
            Assert.True(entry.Undecided is null, $"{hub.Of.Name}: {entry.Undecided}\n{list.Text}");
            if (entry.Row is { } change)
            {
                Assert.True(await hub.Of.Registry.WriteAsync(entry.AsRead, change, None));
            }
        }
        return "restore";
    }
}

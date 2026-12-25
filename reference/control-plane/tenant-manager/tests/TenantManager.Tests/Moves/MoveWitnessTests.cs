using System.Text.Json.Nodes;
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
/// beside them the cluster. Each comes back from its own moment, or is lost. A real move is played, every moment of it is
/// kept, and **every combination** goes through the comparison, and through the guard of the service in normal mode.
/// <list type="bullet">
/// <item>Nothing that a person can open, or that opens by itself, may come out for a tenant that a witness knows to be at the
/// other hub, unless a later witness knows that it is here.</item>
/// <item>Nothing may come out from which a refusal deletes a copy that any witness knows as accepted.</item>
/// <item>No tenant gets a purge, held or not, unless a witness knows that two people ordered one.</item>
/// <item>**The hub can go on.** After a list is signed the guard lets the service write, and a second comparison of the same sources changes nothing.</item>
/// <item>**A stop has a way out that leads on**: with the records that the other hub has, and those that this registry kept, it is a list.</item>
/// </list>
/// With every witness of now nothing stops, and nothing changes. How many stop is written down below: a new rule that stops more shows here.
/// </summary>
public sealed class MoveWitnessTests(ITestOutputHelper output)
{
    private static readonly Audit Omar = new("omar", "t"), Rita = new("rita", "t"), Ada = new("ada", "t");
    private static readonly CancellationToken No = CancellationToken.None;

    /// <summary>One hub at one moment. <paramref name="Away"/>: the tenant is, or may be, at the other hub. <paramref name="Accepted"/>: the generations in which it lives here since an acceptance.</summary>
    private sealed record Moment(string What, Tenant? Row, string? File, string? List, IReadOnlyDictionary<string, string> Store, bool Away, int? Accepted, bool Ordered, IReadOnlyDictionary<string, string> Papers);

    public static TheoryData<string, string> Histories => new()
    {
        { "it left", Records.A }, { "it came", Records.B }, { "it left, and was given back", Records.A }, { "it came, and was refused", Records.B },
        { "it left, and came back", Records.A }, { "it left, and its return was refused", Records.A }, { "it came, and left again", Records.B }, { "it left, came back, and left again", Records.A },
        { "it left closed", Records.A }, { "it was only prepared, and given up", Records.B }, { "it came, and was offboarded", Records.B }, { "it left, and its copy was offboarded", Records.A },
    };

    /// <summary>Combinations, and how many of them stop. A change here is looked at: a stop costs a person hours.</summary>
    private static readonly Dictionary<string, (int All, int Stopped)> Totals = new()
    {
        ["it left, came back, and left again"] = (74_052, 50_929),
        ["it came"] = (3_150, 2_061),
        ["it left, and came back"] = (27_216, 19_354),
        ["it left"] = (1_800, 900),
        ["it left, and was given back"] = (4_410, 1_554),
        ["it left closed"] = (3_150, 1_419),
        ["it was only prepared, and given up"] = (216, 36),
        ["it came, and was offboarded"] = (5_040, 3_570),
        ["it left, and its return was refused"] = (13_608, 6_204),
        ["it came, and left again"] = (19_008, 11_619),
        ["it came, and was refused"] = (1_500, 504),
        ["it left, and its copy was offboarded"] = (2_100, 1_140),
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

        /// <summary>What the other hub can give back in the end.</summary>
        public IReadOnlyDictionary<string, string> AtTheOtherHub => new Dictionary<string, string>((_hub == Records.A ? _b : _a).Store.Files);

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
                said?.To is MovedTo.Elsewhere or MovedTo.Taken || (said?.To is MovedTo.Arriving or MovedTo.Refused && other.Row is not null) || (_hub == Records.B && said is null),
                said?.To == MovedTo.Here ? said.Here : null, _ordered, new Dictionary<string, string>(hub.Registry.Papers)));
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

    /// <summary>
    /// Whether one operator could open it, or it opens by itself. <paramref name="suspendedBy"/> is somebody else, so nothing but the
    /// state stands in the way.
    /// </summary>
    private static bool CanOpen(Tenant t) => t.State is TenantStates.Provisioning or TenantStates.Ready or TenantStates.Migrating
        || TenantRules.Resume(t, [(EventKinds.Suspended, "somebody")], "omar").Kind == ResultKind.Accepted;

    private static bool CanBeDeletedByARefusal(Tenant t, int generation) => t.Generation == generation && (t.State == TenantStates.Refused || TenantRules.Refuse(t, null, Records.A).Kind == ResultKind.Accepted);

    [Theory]
    [MemberData(nameof(Histories))]
    public async Task NoCombinationOfAges_OpensATenantThatIsElsewhere_OrDeletesAnAcceptedCopy(string history, string hub)
    {
        var story = new Story(hub);
        await story.Play(history);
        var moments = story.Moments;
        var last = moments.Count - 1;
        var rows = Distinct(moments, m => m.Row, r => r is null ? "" : $"{r with { Version = 0, UpdatedAt = default }}");
        var files = Distinct(moments, m => m.File, f => f ?? "");
        var stores = Distinct(moments, m => m.Store, Key);
        var lists = Distinct(moments, m => m.List!, l => l);
        var (all, stopped, open, wrong, stuck) = (0, 0, 0, new List<string>(), new List<string>());
        string Of(int i) => i < 0 ? "nothing" : moments[i].What;

        // The witnesses as they are now stop nobody, and change nothing of the row's place.
        var now = moments[last];
        var (settled, _) = Compare(hub, now.Row, now.File, now.Store, now.List, now);
        Assert.True(settled is not null, $"{history}: the witnesses of now stop the comparison");
        static string Place(Tenant t) => t.State is TenantStates.Ready or TenantStates.Provisioning ? "open" : t.State;
        // One that was given back is suspended after every recovery, until a person resumes it: the records say no more.
        var expected = history == "it left, and was given back" ? TenantStates.Suspended : Place(now.Row!);
        Assert.Equal((expected, now.Row!.Generation), (Place(settled!), settled!.Generation));
        Assert.Null(await Guard(hub, now.Row, now.Store));

        void Look(string who, Tenant wanted, IReadOnlyList<int> seen)
        {
            // Known to be away at some moment, and at no later moment that any witness has seen is it here.
            var newest = seen.Max();
            if (CanOpen(wanted))
            {
                open++;
                if (moments[newest].Away)
                {
                    wrong.Add($"{who} gives {wanted.State}/{wanted.Generation}, which can be opened, and at `{Of(newest)}` it was away");
                }
            }
            foreach (var g in seen.Select(i => moments[i].Accepted).OfType<int>().Distinct())
            {
                if (CanBeDeletedByARefusal(wanted, g))
                {
                    wrong.Add($"{who} gives {wanted.State}/{wanted.Generation}: a refusal deletes what was accepted");
                }
            }
            if ((wanted.HeldPurge is not null || wanted.PurgeAfter is not null || wanted.HubMove?.PurgeAfter is not null || wanted.State == TenantStates.Deleting) && !seen.Any(i => moments[i].Ordered))
            {
                wrong.Add($"{who} gives {wanted.State}/{wanted.Generation} a purge, and nobody ordered one");
            }
        }

        async Task GoesOn(string who, Tenant wanted, Tenant? before, string? file, IReadOnlyDictionary<string, string> store, string? list, Moment? cluster, string? order)
        {
            if (await Guard(hub, wanted, store) is { } locked)
            {
                wrong.Add($"{who} gives {wanted.State}/{wanted.Generation}, and then the service writes nothing: {locked}");
            }
            // Written as the recovery writes it, with its event, and compared once more.
            var registry = Registry(before);
            var first = Entry(hub, registry, file, store, list, cluster, order).Entry!;
            Assert.True(first.Row is null || await registry.WriteAsync(first.AsRead, first.Row, No));
            var (again, why) = Entry(hub, registry, first.File is null ? file : first.File.Content, store, list, cluster, order);
            if (why is not null || again?.Undecided is not null || again?.Row is not null || again?.File is not null)
            {
                wrong.Add($"{who} gives {wanted.State}/{wanted.Generation}, and a second comparison {(why ?? again!.Undecided) ?? $"writes {again!.Row?.Wanted.State}/{again.Row?.Wanted.Generation} {again.Row?.EventKind} {again.File?.Content}"}");
            }
        }

        foreach (var row in rows.Append((Value: null, From: -1)).DistinctBy(r => r.Value is null ? "" : $"{r.Value}"))
        {
            foreach (var store in stores)
            {
                if (row.Value is not null && await Guard(hub, row.Value, store.Value) is null)
                {
                    Look($"normal mode, registry of `{Of(row.From)}`, store of `{Of(store.From)}`", row.Value, [Math.Max(row.From, 0), store.From]);
                }
                // What a person can bring: from the other hub, and what this registry kept.
                var brought = store.Value.Concat(story.AtTheOtherHub).Concat(row.From < 0 ? [] : moments[row.From].Papers).DistinctBy(f => f.Key).ToDictionary(f => f.Key, f => f.Value);
                foreach (var file in files.Append((Value: null, From: -1)).DistinctBy(f => f.Value))
                {
                    foreach (var list in lists.Append((Value: null!, From: -1)))
                    {
                        foreach (var (cluster, order) in new (Moment?, string?)[] { (now, null), (null, null), (now, IncidentOrder.Open) })
                        {
                            all++;
                            var who = $"registry of `{Of(row.From)}`, Git of `{Of(file.From)}`, store of `{Of(store.From)}`, list of `{Of(list.From)}`, cluster {(cluster is null ? "lost" : "of now")}{(order is null ? "" : $", {order} by name")}";
                            int[] seen = [.. new[] { row.From, file.From, store.From, list.From }.Select(i => Math.Max(i, 0))];
                            var (wanted, why) = Compare(hub, row.Value, file.Value, store.Value, list.Value, cluster, order);
                            if (wanted is not null)
                            {
                                Look(who, wanted, seen);
                                await GoesOn(who, wanted, row.Value, file.Value, store.Value, list.Value, cluster, order);
                                continue;
                            }
                            if (why is null)
                            {
                                continue; // no source knows the tenant at all
                            }
                            stopped++;
                            var (then, still) = Compare(hub, row.Value, file.Value, brought, list.Value, cluster, order);
                            if (then is null)
                            {
                                stuck.Add($"{who}: {why} || with everything brought: {still}");
                                continue;
                            }
                            Look($"{who}, everything brought", then, [.. seen, last]);
                            await GoesOn($"{who}, everything brought", then, row.Value, file.Value, brought, list.Value, cluster, order);
                        }
                    }
                }
            }
        }
        output.WriteLine($"[\"{history}\"] = ({all}, {stopped}), // {moments.Count} moments; {rows.Count} rows, {files.Count} files, {stores.Count} stores, {lists.Count} lists; {open} that can be opened, {wrong.Count} wrong, {stuck.Count} without a way out");
        Assert.True(wrong.Count == 0, $"{history}: {wrong.Count} of {all}:\n{string.Join('\n', wrong.Distinct().Take(12))}");
        Assert.True(stuck.Count == 0, $"{history}: {stuck.Count} of {stopped} stops have no way out:\n{string.Join('\n', stuck.Distinct().Take(8))}");
        Assert.Equal(Totals.GetValueOrDefault(history), (all, stopped));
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

    private static Task<string?> Guard(string hub, Tenant? row, IReadOnlyDictionary<string, string> store)
    {
        var registry = new InMemoryTenantRegistry();
        if (row is not null)
        {
            registry.Seed(row);
        }
        return new MoveGuard(registry, null, StoreOf(store), Book(hub)).WhyNotAsync(No);
    }

    private static InMemoryTenantRegistry Registry(Tenant? row)
    {
        var registry = new InMemoryTenantRegistry();
        if (row is not null)
        {
            registry.Seed(row);
        }
        return registry;
    }

    /// <summary>
    /// The row that two people would sign; or why there is none: the comparison stops, or leaves it to a person. Both null: no source
    /// knows the tenant.
    /// </summary>
    private static (Tenant? Wanted, string? Why) Compare(string hub, Tenant? row, string? file, IReadOnlyDictionary<string, string> store, string? list, Moment? cluster, string? order = null)
    {
        var (entry, why) = Entry(hub, Registry(row), file, store, list, cluster, order);
        return why is not null ? (null, why) : entry is null || entry.Verdict.Kind == VerdictKind.Unknown ? (null, null) : entry.Undecided is { } undecided ? (null, undecided) : (entry.Wanted, null);
    }

    private static (Entry? Entry, string? Why) Entry(string hub, InMemoryTenantRegistry registry, string? file, IReadOnlyDictionary<string, string> store, string? list, Moment? cluster, string? order)
    {
        // Of an arrival that was only prepared, or given up then, nothing is on a cluster.
        var there = cluster?.Row is { State: not TenantStates.Deleted } lives && TenantRules.FileWord(lives) != TenantRules.Prepared && !(lives.State == TenantStates.Refused && lives.HubMove?.Build is null)
            ? new ClusterTenant(new ClusterVoice(lives.Generation, lives.State is TenantStates.Ready or TenantStates.Provisioning ? Closedness.Active : Closedness.Suspended), "prod", "standard", false)
            {
                Database = ClusterTenant.DataThere, DatabaseDeclared = true, HasNamespace = true,
            } : null;
        IncidentOrder[] orders = order is null || cluster?.Row is null ? [] : [new IncidentOrder("acme", cluster.Row.Generation, order, "Bruno", DateTimeOffset.UnixEpoch, null)];
        try
        {
            var moves = MovesRead.ReadAsync(StoreOf(store), Book(hub), new PlacementOptions { StandardCluster = "pool-a" }, No).Result;
            return (Comparison.Of(new RecoverySources(new IncidentFile("INC-1", orders, "x"), registry.SnapshotAsync(No).Result,
                new RepositoryHead(new string('a', 40), true, file is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["tenants/acme.yaml"] = file }), [],
                list is null ? null : KnownList.Parse(list),
                new Dictionary<string, ClusterSnapshot?> { ["pool-a"] = cluster is null ? null : new("pool-a", there is null ? new Dictionary<string, ClusterTenant>() : new Dictionary<string, ClusterTenant> { ["acme"] = there }, "x") },
                new RestoredTo(RestoredTo.Unknown, RestoredTo.Unknown), moves, null, []), DateTimeOffset.UnixEpoch).Entries.SingleOrDefault(e => e.Id == "acme"), null);
        }
        catch (RecoveryRefusedException e)
        {
            return (null, e.Message);
        }
    }
}

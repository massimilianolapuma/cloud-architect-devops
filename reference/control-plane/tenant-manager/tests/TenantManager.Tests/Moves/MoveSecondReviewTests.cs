using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.GitOps;
using TenantManager.Tests.Recovery;
using Xunit.Abstractions;

namespace TenantManager.Tests.Moves;

/// <summary>
/// The findings of the second review of 2026-12-25. Changed where the right answer is another one than the probe asked for: S2 is in doubt and
/// written as closed; S4 goes through an onboarding; S6 is a doubt about the one tenant that the signed list ends, for `taken` with two people; S7 has the step really in between.
/// </summary>
public sealed class MoveSecondReviewTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly RecoveryScenario _s;
    private readonly ITestOutputHelper _out;
    private readonly InMemoryRecordStore _store = new();
    private string _hub = Records.A;
    private static readonly Audit Omar = new("omar", "t"), Rita = new("rita", "t"), Ada = new("ada", "t");
    private static readonly CancellationToken No = CancellationToken.None;

    public MoveSecondReviewTests(SignersFixture people, ITestOutputHelper output)
    {
        _out = output;
        _s = new RecoveryScenario(people)
        {
            NoMovesBy = null,
            Records = (papers, ct) => RecoveryCommand.Records(_store, Book, new PlacementOptions { StandardCluster = "pool-a", PremiumCluster = "pool-a" })(papers, ct),
        };
        _s.Tenant("globex", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
    }

    private MoveBook Book => new(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub)));

    public void Dispose() => _s.Dispose();

    private void Store(params MoveRecord[] records) { foreach (var r in records) _store.Files[r.Name] = WordSeal.Sign(r.Render(), HubInMemory.KeyOf(r.Signer)); }

    private Tenant Acme => _s.RowOf("acme")!;

    // S1: the hourly list was made while a return was only prepared; registry and Git are a little older.
    [Theory]
    [InlineData("the registry is of before the return", "departed", true)]
    [InlineData("the registry is lost", null, true)]
    [InlineData("the same, the list without the word departed", "departed", null)]
    public async Task S1_AfterASignedList_TheHubCanAct(string what, string? state, bool? departed)
    {
        _out.WriteLine(what);
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken());
        _s.Tenant("acme", state is null ? null : "departed/1", null, list: "arriving/3", cluster: "suspended/1");
        var row = new Tenant("acme", "Tenant acme", "prod", "standard", "pool-a", TenantStates.Departed, 1, DateTimeOffset.UtcNow.AddHours(-1))
        { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), Stored = true, Taken = true, HasDeparted = true } };
        if (state is not null) _s.Registry.Seed(row);
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        if (departed is { } d) _s.Known("acme", "departed", d);
        try { await _s.Recover(); _out.WriteLine("apply: OK"); } catch (RecoveryRefusedException e) { _out.WriteLine("apply: REFUSED " + e.Message[..Math.Min(420, e.Message.Length)]); }
        _out.WriteLine($"row {Acme.State}/{Acme.Generation}; file: {_s.FileOf("acme")!.Replace("\n", " ")}");
        var guard = await new MoveGuard(_s.Registry, null, _store, Book).WhyNotAsync("acme", No);
        _out.WriteLine("guard, for every tenant of this hub: " + (guard ?? "passes"));
        string again; try { var c = await _s.Compare(); again = c.Entries.Any(e => e.Undecided is not null) ? "undecided" : "OK"; } catch (RecoveryRefusedException e) { again = "REFUSED " + e.Message[..Math.Min(420, e.Message.Length)]; }
        _out.WriteLine("a second comparison: " + again);
        Assert.Null(guard);
        Assert.Equal("OK", again);
    }

    // S2: the tenant lives at B, accepted. Registry and Git lost, the store of before, the list of when it was prepared. The cluster is alive and active.
    [Fact]
    public async Task S2_ALivingTenant_GetsNoHeldPurge()
    {
        _hub = Records.B;
        _s.Tenant("acme", null, null, list: "arriving/2", cluster: "active/2");
        _s.Database("acme", "present");
        var entry = (await _s.Compare()).Entries.Single(e => e.Id == "acme");
        Assert.Contains("acme/2/arrival is not in the store, and that generation was seen arriving here", entry.Doubt);
        Assert.Equal((VerdictKind.Suspended, null), (entry.Verdict.Kind, entry.Wanted!.HeldPurge));
        _s.Order("acme", 2, "no-move"); // one person does not end it
        Assert.NotNull((await _s.Compare()).Entries.Single(e => e.Id == "acme").Doubt);

        // The way out leads on: what the other hub has.
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        await _s.Recover();
        Assert.Equal((TenantStates.Arriving, null), (Acme.State, Acme.HeldPurge));
        Store(Records.Taken());
        await _s.Recover();
        Assert.Null(Acme.HeldPurge);
        Assert.NotEqual(TenantStates.Arriving, Acme.State);
    }

    // S3: what one write costs after a new record.
    [Fact]
    public async Task S3_TheGuard_WithRealSignaturesAndStore()
    {
        using var keys = new HubKeys();
        var root = Directory.CreateTempSubdirectory("s3").FullName;
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "../../../../../provider-migration/store/init.sh"));
        var bare = Path.Combine(root, "s.git");
        Run("sh", script, bare, Records.A);
        var options = new MoveOptions { Hub = Records.A, OnboardsFirst = Records.A, SigningKey = keys.A, EmergencyKey = keys.Emergency, GnupgHome = keys.Home, Peers = [new MovePeer { Name = Records.B, Fingerprint = keys.B }] };
        var seal = new GnupgSeal(keys.A, keys.Home);
        var clone = Path.Combine(root, "w"); Run("git", "clone", "-q", bare, clone);
        const int tenants = 25;
        for (var i = 0; i < tenants; i++)
            foreach (var r in new[] { Records.Arrival(), Records.Copied(), Records.Departure() }.Select(r => r with { Tenant = $"t{i:000}" }))
            { var p = Path.Combine(clone, r.Name); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, keys.Sign(r)); }
        Run("git", "-C", clone, "add", "."); Run("git", "-C", clone, "-c", "user.name=x", "-c", "user.email=x@x", "commit", "-qm", "all"); Run("git", "-C", clone, "push", "-q");
        using var store = new GitRecordStore(Records.A, bare, Path.Combine(root, "c"));
        var guard = new MoveGuard(new Support.InMemoryTenantRegistry(), null, store, new MoveBook(options, seal));
        var w = System.Diagnostics.Stopwatch.StartNew(); await guard.WhyNotAsync(No); var first = w.Elapsed;
        w.Restart(); await guard.WhyNotAsync(No); var second = w.Elapsed;
        _out.WriteLine($"{tenants * 3} records, a store on the same disk: first question, and each one after a new record: {first.TotalSeconds:0.0} s ({first.TotalMilliseconds / (tenants * 3):0} ms a record); the same head again: {second.TotalMilliseconds:0} ms");
        Directory.Delete(root, true);
    }

    // S4: an id that came, was offboarded here, was used again, and was offboarded again.
    [Fact]
    public async Task S4_AnIdOfThisHub_CanBeUsedAThirdTime()
    {
        var list = new IdList(1, Records.A, Records.B, ["acme", "globex"]);
        var registry = new Support.InMemoryTenantRegistry();
        string? WhyNot(string id = "acme") => TenantRules.WhyNotOnboard(registry.GetAsync(id, No).Result, id, [list], Records.B, Records.A);
        registry.Seed(new Tenant("acme", "A", "prod", "standard", "p", TenantStates.Deleted, 2, DateTimeOffset.UtcNow) { HubMove = new HubMove { Build = Records.Build, Copied = Records.Hash, CopiedStop = 1, Left = 1 } });
        for (var life = 3; life < 6; life++)
        {
            Assert.Null(WhyNot());
            var row = (await registry.OnboardAsync(new NewTenant("acme", "A", "prod", "standard", "p", "customer", "standard"), Omar, No)).Tenant!;
            Assert.Equal((life, new HubMove { LivedHere = true }), (row.Generation, row.HubMove)); // of the earlier life only that: no file, no build
            Assert.EndsWith("lifecycle: \"active\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
            registry.Seed(row.MoveTo(TenantStates.Deleted, null, DateTimeOffset.UtcNow));
        }
        registry.Seed(new Tenant("globex", "G", "prod", "standard", "p", TenantStates.Deleted, 2, DateTimeOffset.UtcNow));
        Assert.NotNull(WhyNot("globex")); // only prepared, and given up
    }

    // S5: two instances: the other one stores a record between this one's fetch and its look at the recorded head.
    private sealed class Racing(Func<Task> between) : IRecordStoreHeads
    {
        public string? Head; public bool On;
        public async Task<string?> LastAsync(CancellationToken ct) { if (On) { On = false; await between(); } return Head; }
        public Task SawAsync(string? before, string now, CancellationToken ct) { if (Head == before) Head = now; return Task.CompletedTask; }
    }

    [Fact]
    public async Task S5_AnotherInstanceThatWasFaster_IsNoRestoreOfTheStore()
    {
        var root = Directory.CreateTempSubdirectory("s5").FullName;
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "../../../../../provider-migration/store/init.sh"));
        var bare = Path.Combine(root, "s.git"); Run("sh", script, bare, Records.A);
        GitRecordStore? other = null;
        var heads = new Racing(async () => { await other!.PutAsync("acme/2/departure", "two\n", No); await other.HeadAsync(No); });
        using var one = new GitRecordStore(Records.A, bare, Path.Combine(root, "one"), heads);
        other = new GitRecordStore(Records.A, bare, Path.Combine(root, "two"), heads);
        await one.PutAsync("acme/2/arrival", "one\n", No);
        await one.HeadAsync(No); await other.HeadAsync(No);
        heads.On = true;
        string said; try { await one.HeadAsync(No); said = "fine"; } catch (RecordStoreException e) { said = e.Message[..150]; }
        _out.WriteLine(said);
        other.Dispose(); Directory.Delete(root, true);
        Assert.Equal("fine", said);
    }

    // S6: this hub signed a record, and its store came back from before it was handed over. Who has it?
    [Theory]
    [InlineData("taken")]
    [InlineData("departure")]
    [InlineData("arrival")]
    public async Task S6_ARecordThatWasNeverHandedOver_HasAWayBack(string lost)
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(new Tenant("acme", "Acme", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        async Task Must(Task<RegistryResult> t) { var r = await t; Assert.True(r.Kind == ResultKind.Accepted, r.Reason); }
        Task Carry(HubInMemory from, HubInMemory to, string n) => Must(to.Moves.ReceiveAsync(from.Store.Files[n], Omar, No));
        async Task Play()
        {
            await Must(b.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.A, 1, Records.Build, ""), Omar, No));
            b.Cluster.MadeThePair(b.Row!); await Must(b.Moves.SayArrivalAsync("acme", null, Omar, No)); if (lost == "arrival") return;
            await Carry(b, a, "acme/2/arrival"); await Must(a.Moves.StopAsync("acme", 2, "", Omar, No)); a.Cluster.RanAtTheSource(a.Row!, "data");
            await Must(a.Moves.SayCopiedAsync("acme", Records.B, 2, MadeIn.Stop(1), No)); await Carry(a, b, "acme/2/copied-1"); b.Cluster.Loaded(b.Row!, "data");
            await Must(a.Moves.DepartAsync("acme", Records.B, 2, Omar, No)); if (lost == "departure") return;
            await Carry(a, b, "acme/2/departure"); await Must(b.Moves.AcceptAsync("acme", Omar, No));
        }
        await Play();
        var (hub, other) = lost == "departure" ? (a, b) : (b, a);
        hub.Store.Files.Remove($"acme/2/{lost}");
        var why = await new MoveGuard(hub.Registry, null, hub.Store, new MoveBook(HubInMemory.OptionsOf(hub.Name), new WordSeal(HubInMemory.KeyOf(hub.Name)))).WhyNotAsync("acme", No);
        _out.WriteLine($"{lost}: row {hub.Row!.State}; the other hub has it: {other.Store.Files.ContainsKey($"acme/2/{lost}")}; its text is still in the row: {hub.Row.HubMove?.Paper?.Contains("kind: " + lost) == true}; every write of {hub.Name}: {(why is null ? "passes" : "503, " + why[..Math.Min(150, why.Length)])}");
        // And the recovery: the same row, its file, and a person who says that the store is whole.
        _hub = hub.Name;
        _s.Registry.Seed(hub.Row!);
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(hub.Row!)));
        foreach (var f in hub.Store.Files) _store.Files[f.Key] = f.Value;
        Entry Acme(Comparison c) => c.Entries.Single(e => e.Id == "acme");
        Assert.NotNull(why); // nothing of this tenant is written
        Assert.NotNull(Acme(await _s.Compare()).Doubt);

        foreach (var (name, file) in hub.Registry.Papers)
        {
            _s.Registry.Papers[name] = file;
        }
        var listed = await _s.Compare();
        Assert.Contains($"only the registry kept acme/2/{lost}", listed.Text);
        Assert.False(_store.Files.ContainsKey($"acme/2/{lost}")); // a comparison writes nothing
        if (lost == "taken")
        {
            Assert.Contains("whether a `refused` for it exists", Acme(listed).Notes.Single(n => n.Contains("kept")));
            await _s.Recover();
            Assert.False(_store.Files.ContainsKey("acme/2/taken")); // two people have to ask first
            _s.Order("acme", 2, "no-move");
            _s.Order("acme", 2, "no-move", by: "Carla");
            var asked = Acme((await _s.Recover()));
            Assert.False(_store.Files.ContainsKey("acme/2/taken"));
            _store.Files["acme/2/taken"] = await asked.HandOut!.FileAsync(No); // the other hub took it, and gives it back
        }
        await _s.Recover();
        Assert.True(_store.Files.ContainsKey($"acme/2/{lost}"));
        Assert.All((await _s.Compare()).Entries, e => Assert.True(e.Row is null && e.File is null && e.PutBack.Count == 0, $"{e.Row} {e.File}"));
        Assert.Null(await new MoveGuard(_s.Registry, null, _store, Book).WhyNotAsync("acme", No));
        // Only its own signature counts.
        _store.Files.Remove($"acme/2/{lost}");
        _s.Registry.Papers[$"acme/2/{lost}"] = WordSeal.Sign(WordSeal.TextOf(_s.Registry.Papers[$"acme/2/{lost}"]), HubInMemory.KeyOf(Records.C));
        var doubt = Acme(await _s.Compare()).Doubt;
        Assert.Contains("cannot be believed", doubt);
        await _s.Recover();
        Assert.DoesNotContain($"acme/2/{lost}", _store.Files.Keys);
        // And only a record of this hub: the one of the other hub is not for its registry to say.
        var theirs = lost == "departure" ? Records.Arrival() : Records.Departure();
        _store.Files.Remove(theirs.Name);
        _s.Registry.Papers.Remove($"acme/2/{lost}");
        _s.Registry.Papers[theirs.Name] = WordSeal.Sign(theirs.Render(), HubInMemory.KeyOf(theirs.Signer));
        Assert.Contains("the registry keeps", Acme(await _s.Compare()).Doubt);
        await _s.Recover();
        Assert.DoesNotContain(theirs.Name, _store.Files.Keys);
    }

    // S7: a move of another tenant goes on between the guard's look at the rows and its look at the store.
    [Fact]
    public async Task S7_AMoveOfAnotherTenant_InBetween_IsNoOldRegistry()
    {
        var b = new HubInMemory(Records.B);
        var r = await b.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-x", Records.A, 1, Records.Build, ""), Omar, No);
        Assert.Equal(ResultKind.Accepted, r.Kind);
        b.Cluster.MadeThePair(b.Row!);
        var before = b.Row!;
        Assert.Equal(ResultKind.Accepted, (await b.Moves.SayArrivalAsync("acme", null, Omar, No)).Kind);
        var after = b.Row!;
        async Task<string?> With(Tenant row) { b.Registry.Seed(row); return await new MoveGuard(b.Registry, null, b.Store, new MoveBook(HubInMemory.OptionsOf(b.Name), new WordSeal(HubInMemory.KeyOf(b.Name)))).WhyNotAsync("acme", No); }
        _out.WriteLine("rows of before `arrival`, store of after: " + (await With(before) ?? "passes"));
        _out.WriteLine("both of after: " + (await With(after) ?? "passes"));
    }

    // S7b: the departure itself: rows read before the call, store read after it.
    [Fact]
    public async Task S7b_ADeparture_InBetween()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(new Tenant("acme", "Acme", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        async Task Must(Task<RegistryResult> t) { var r = await t; Assert.True(r.Kind == ResultKind.Accepted, r.Reason); }
        await Must(b.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-x", Records.A, 1, Records.Build, ""), Omar, No));
        b.Cluster.MadeThePair(b.Row!); await Must(b.Moves.SayArrivalAsync("acme", null, Omar, No));
        await Must(a.Moves.ReceiveAsync(b.Store.Files["acme/2/arrival"], Omar, No)); await Must(a.Moves.StopAsync("acme", 2, "", Omar, No)); a.Cluster.RanAtTheSource(a.Row!, "data");
        await Must(a.Moves.SayCopiedAsync("acme", Records.B, 2, MadeIn.Stop(1), No));
        var before = a.Row!;
        // The guard has read the rows, and asks the store: in between the whole departure happens.
        a.Store.OnHead = () => { a.Store.OnHead = null; Must(a.Moves.DepartAsync("acme", Records.B, 2, Omar, No)).Wait(); };
        var guard = new MoveGuard(a.Registry, null, a.Store, new MoveBook(HubInMemory.OptionsOf(a.Name), new WordSeal(HubInMemory.KeyOf(a.Name))));
        var why = await guard.WhyNotAsync("acme", No);
        Assert.Equal(TenantStates.Departed, a.Row!.State);
        _out.WriteLine($"rows of before the departure ({before.State}), store of after: {why ?? "passes"}");
        Assert.Null(why);
    }

    private sealed class CountingSeal(IMoveSeal seal) : IMoveSeal
    {
        public int Opened { get; private set; }

        public Task<string> SignAsync(string text, CancellationToken ct) => seal.SignAsync(text, ct);

        public Task<(string Text, string Fingerprint, DateTimeOffset At)> OpenAsync(string file, CancellationToken ct) { Opened++; return seal.OpenAsync(file, ct); }
    }

    // S3: a signature that was good is not looked at again; another file under the same name is.
    [Fact]
    public async Task S3_OnlyNewRecords_AreVerified()
    {
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        var seal = new CountingSeal(new WordSeal(HubInMemory.KeyOf(_hub)));
        var guard = new MoveGuard(new Support.InMemoryTenantRegistry(), null, _store, new MoveBook(HubInMemory.OptionsOf(_hub), seal));
        await guard.WhyNotAsync(No);
        Assert.Equal(3, seal.Opened);
        Store(Records.Taken());
        await guard.WhyNotAsync(No);
        Assert.Equal(4, seal.Opened);
        _store.Files["acme/2/departure"] = WordSeal.Sign(Records.Departure().Render(), HubInMemory.KeyOf(Records.C));
        Assert.Contains("acme/2/departure in the store cannot be believed", await guard.WhyNotAsync("acme", No));
        Assert.Null(await guard.WhyNotAsync("globex", No));
    }

    // S8: a later version wrote a field, and the hub runs the older version again. An order to close.
    [Fact]
    public async Task S8_AfterARollback_ASuspensionIsStillTaken()
    {
        var registry = new Support.InMemoryTenantRegistry();
        var later = System.Text.Json.JsonSerializer.Deserialize<HubMove>("{\"Stop\":1,\"LaterField\":true}");
        registry.Seed(new Tenant("acme", "Acme", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow) { HubMove = later });
        _out.WriteLine("unknown fields read: " + string.Join(",", (await registry.GetAsync("acme", No))!.HubMove?.Unknown?.Keys.ToArray() ?? []));
        var r = await registry.SuspendAsync("acme", Omar, No);
        _out.WriteLine($"{r.Kind}: {r.Reason}");
        Assert.Equal(ResultKind.Accepted, r.Kind);
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static int Run(string f, params string[] args)
    {
        var p = new System.Diagnostics.ProcessStartInfo(f) { RedirectStandardError = true, RedirectStandardOutput = true };
        p.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var x in args) p.ArgumentList.Add(x);
        using var q = System.Diagnostics.Process.Start(p)!; q.WaitForExit(); return q.ExitCode;
    }
}

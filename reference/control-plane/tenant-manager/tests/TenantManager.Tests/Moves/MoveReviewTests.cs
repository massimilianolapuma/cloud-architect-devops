using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.GitOps;
using TenantManager.Tests.Recovery;
using Xunit.Abstractions;

namespace TenantManager.Tests.Moves;

/// <summary>The findings of the independent review of 2026-12-25, one test each. T7 and T13 were changed where the right answer is another one than the probe asked for.</summary>
public sealed class MoveReviewTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly RecoveryScenario _s;
    private readonly ITestOutputHelper _out;
    private readonly InMemoryRecordStore _store = new();
    private string _hub = Records.A;
    private static readonly Audit Omar = new("omar", "t"), Rita = new("rita", "t"), Ada = new("ada", "t");
    private static readonly CancellationToken No = CancellationToken.None;

    public MoveReviewTests(SignersFixture people, ITestOutputHelper output)
    {
        _out = output;
        _s = new RecoveryScenario(people)
        {
            NoMovesBy = null,
            Records = async (papers, ct) =>
            {
                var book = new MoveBook(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub)));
                await RecoveryCommand.PutBackAsync(papers, _store, book, ct);
                return await MovesRead.ReadAsync(_store, book, new PlacementOptions { StandardCluster = "pool-a", PremiumCluster = "pool-a" }, ct);
            },
        };
        _s.Tenant("globex", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
    }

    public void Dispose() => _s.Dispose();

    private void Store(params MoveRecord[] records)
    {
        foreach (var r in records) _store.Files[r.Name] = WordSeal.Sign(r.Render(), HubInMemory.KeyOf(r.Signer));
    }

    private Tenant Acme => _s.RowOf("acme")!;

    // T1: Git newer than registry and store. The file says `departed`.
    [Theory]
    [InlineData("ready/1", true)]
    [InlineData("ready/1", false)]
    [InlineData(null, true)]
    public async Task T1_FileSaysDeparted_StoreAndRegistryOlder(string? row, bool arrivalInStore)
    {
        _s.Tenant("acme", row, null, list: "ready/1", cluster: "active/1");
        _s.Push("acme", RecoveryScenario.File("acme", "suspended", 1, move: "departed"));
        if (arrivalInStore) Store(Records.Arrival());
        Comparison c;
        try { c = await _s.Recover(); } catch (RecoveryRefusedException e) { Assert.Contains("acme: its file says `departed`, which is written after the `departure` is stored", e.Message); return; }
        var entry = c.Entries.Single(e => e.Id == "acme");
        _out.WriteLine($"{entry.Verdict.Kind}: {string.Join(" | ", entry.Verdict.Reasons)}\nnotes: {string.Join(" | ", entry.Notes)}");
        var resumed = await _s.Registry.ResumeAsync("acme", Omar, No);
        _out.WriteLine($"resume by one operator: {resumed.Kind}, row {Acme.State}, file {OutboxProcessor.SpecOf(Acme).Lifecycle} move={OutboxProcessor.SpecOf(Acme).Move}");
        Assert.NotEqual(ResultKind.Accepted, resumed.Kind);
    }

    // T2: at the target; the store lacks `taken`, the living row shows that the tenant came and is open.
    [Fact]
    public async Task T2_StoreWithoutTaken_ALivingTenantIsNotTakenForAnArrival()
    {
        _hub = Records.B;
        _s.Tenant("acme", "ready/2", null, list: "ready/2", cluster: "active/2");
        var living = Acme with { HubMove = new HubMove { Build = Records.Build, Copied = Records.Copied().Result, CopiedStop = 1, Left = 1 } };
        _s.Registry.Seed(living);
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(living)));
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        Comparison c;
        try { c = await _s.Recover(); } catch (RecoveryRefusedException e) { Assert.Contains("acme: the row says ready: it lives here as generation 2, which came from another hub, and `taken` of this hub is not there", e.Message); return; }
        var entry = c.Entries.Single(e => e.Id == "acme");
        _out.WriteLine($"{entry.Verdict.Kind}: {string.Join(" | ", entry.Verdict.Reasons)}; copies {string.Join(" | ", entry.Copies)}; row {Acme.State}");
        var hub = new HubInMemory(_hub, _s.Registry, _store);
        var refused = await hub.Moves.RefuseAsync("acme", Omar, No); // what the list offers: "or ended with a refusal"
        _out.WriteLine($"refusal: {refused.Kind} {refused.Reason}; row {Acme.State}; store: {string.Join(", ", _store.Files.Keys)}");
        // `taken` had not been carried yet: the source takes the tenant back, with the data from before the move.
        var a = new HubInMemory(Records.A);
        foreach (var r in new[] { Records.Arrival(), Records.Copied(), Records.Departure() }) a.Store.Files[r.Name] = WordSeal.Sign(r.Render(), HubInMemory.KeyOf(r.Signer));
        a.Registry.Seed(new Tenant("acme", "Acme", "prod", "standard", "pool-a", TenantStates.Departed, 1, DateTimeOffset.UtcNow) { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), Stored = true, HasDeparted = true } });
        await a.Moves.ReceiveAsync(_store.Files["acme/2/refused"], Omar, No);
        var back = await a.Moves.TakeBackAsync("acme", Omar, No);
        var open = await a.Registry.ResumeAsync("acme", Omar, No);
        _out.WriteLine($"at the source: return {back.Kind}, resume {open.Kind}, row {a.Row!.State}: what was written at the target since the acceptance is lost");
        Assert.Equal(TenantStates.Ready, Acme.State);
    }

    // T3: only prepared at B, registry lost; then onboarding of an id that is on A's list.
    [Fact]
    public async Task T3_AnIdOnTheOtherHubsList_IsNotOnboarded_AfterAPreparedArrivalWasGivenUp()
    {
        _hub = Records.B;
        _s.Tenant("acme");
        _s.Push("acme", RecoveryScenario.File("acme", "active", 2, move: "prepared"));
        var list = new IdList(1, Records.A, Records.B, ["acme"]);
        _store.Files[list.Name] = WordSeal.Sign(list.Render(), HubInMemory.KeyOf(Records.A));
        var hub = new HubInMemory(_hub, _s.Registry, _store);
        _out.WriteLine("before: " + (await hub.Moves.WhyNotOnboardAsync("acme", No)).Why);
        await _s.Recover();
        _out.WriteLine($"row after the recovery: {Acme.State}/{Acme.Generation}, HasDeparted {Acme.HubMove?.HasDeparted}");
        var (why, seen) = await hub.Moves.WhyNotOnboardAsync("acme", No);
        var asked = await _s.Registry.OnboardAsync(new NewTenant("acme", "New", "prod", "standard", "pool-b", "customer", "standard") { IdListsSeen = seen }, Omar, No);
        _out.WriteLine($"why not: {why ?? "null"}; onboarding: {asked.Kind}, {asked.Tenant?.State}/{asked.Tenant?.Generation}");
        Assert.NotNull(why);
    }

    private static Tenant Ready(int g = 1) => new("acme", "Acme test", "prod", "standard", "pool-a", TenantStates.Ready, g, DateTimeOffset.UtcNow);

    private static async Task Must(Task<RegistryResult> t) { var r = await t; Assert.True(r.Kind == ResultKind.Accepted, r.Kind + " " + r.Reason); }

    private static async Task Carry(HubInMemory from, HubInMemory to, string name) => await Must(to.Moves.ReceiveAsync(from.Store.Files[name], Omar, No));

    private static async Task<int> Prepare(HubInMemory from, HubInMemory to)
    {
        var plan = new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-x", from.Name, from.Row!.Generation, Records.Build, "");
        await Must(to.Moves.ArriveAsync(plan, Omar, No));
        to.Cluster.MadeThePair(to.Row!);
        await Must(to.Moves.SayArrivalAsync("acme", null, Omar, No));
        await Carry(to, from, $"acme/{to.Row!.Generation}/arrival");
        return to.Row!.Generation;
    }

    private static async Task Leave(HubInMemory from, HubInMemory to, int g)
    {
        await Must(from.Moves.StopAsync("acme", g, "", Omar, No));
        var stop = from.Row!.HubMove!.Stop;
        from.Cluster.RanAtTheSource(from.Row!, "data");
        await Must(from.Moves.SayCopiedAsync("acme", to.Name, g, MadeIn.Stop(stop), No));
        await Carry(from, to, $"acme/{g}/copied-{stop}");
        to.Cluster.Loaded(to.Row!, "data");
        await Must(from.Moves.DepartAsync("acme", to.Name, g, Omar, No));
        await Carry(from, to, $"acme/{g}/departure");
    }

    private static async Task Move(HubInMemory from, HubInMemory to)
    {
        var g = await Prepare(from, to);
        await Leave(from, to, g);
        await Must(to.Moves.AcceptAsync("acme", Omar, No));
        await Carry(to, from, $"acme/{g}/taken");
        if (to.Row!.State == TenantStates.Provisioning) Assert.True(await to.Registry.TransitionAsync(to.Row!, TenantStates.Ready, null, EventKinds.Ready, null, null, null, No));
    }

    // T4: the refusal of a return is stored, and the answer is lost (or the service is killed before the row).
    [Fact]
    public async Task T4_ARefusedReturn_KilledBetweenStoreAndRow_IsDepartedAgain()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Move(a, b);
        await a.Registry.RequestOffboardingAsync("acme", Rita, No);
        await Must(a.Registry.ApproveOffboardingAsync("acme", Ada, 30, No));
        var date = a.Row!.HubMove!.PurgeAfter;
        await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Rita, No));
        await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Ada, No));
        await Prepare(b, a);
        a.Store.LoseTheAnswer = true;
        await Assert.ThrowsAsync<RecordStoreException>(() => a.Moves.RefuseAsync("acme", Omar, No));
        a.Store.LoseTheAnswer = false;
        for (var i = 1; i <= 3; i++)
        {
            var again = await a.Moves.RefuseAsync("acme", Omar, No);
            _out.WriteLine($"same call, {i}: {again.Kind} {again.Reason}; row {a.Row!.State}/{a.Row.Generation}, stored {a.Row.HubMove!.Stored}, gone {a.Row.HubMove.ArrivalGone}, purge date in the row {a.Row.HubMove.PurgeAfter}, before {a.Row.HubMove.Before?.PurgeAfter}");
        }
        _out.WriteLine($"purge of the copy, 60 days later: {TenantRules.StartPurgeAfterMove(a.Row, DateTimeOffset.UtcNow.AddDays(60)).Reason}");
        var plan = new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-x", Records.B, 3, Records.Build, "");
        var next = await a.Moves.ArriveAsync(plan, Omar, No);
        _out.WriteLine($"next arrival: {next.Kind}, remembers the departure: {a.Row!.HubMove!.Before is not null}");
        Assert.Equal((TenantStates.Departed, date), (a.Row.HubMove.Before is null ? a.Row.State : TenantStates.Departed, a.Row.HubMove.Before?.PurgeAfter));
    }

    // T5: the mark that the person who resumes has to see.
    [Fact]
    public async Task T5_TheMark_StaysWhileTheTenantIsClosed()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        var g = await Prepare(a, b);
        await Leave(a, b, g);
        var order = await a.Registry.SuspendAsync("acme", Rita, No);
        _out.WriteLine($"order at A: {order.Kind} {order.Reason}");
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        await Carry(b, a, $"acme/{g}/refused");
        await Must(a.Moves.TakeBackAsync("acme", Omar, No));
        _out.WriteLine($"back: {a.Row!.State}, mark {a.Row.HubMove!.Mark}");
        await Must(a.Registry.ChangeRingAsync("acme", "early", Omar, No));
        _out.WriteLine($"after a change of ring: {a.Row!.State}, mark {a.Row.HubMove?.Mark}");
        Assert.Equal(ClosedMarks.Suspended, a.Row.HubMove?.Mark);
    }

    // T6: the store comes back older while the service runs.
    [Fact]
    public async Task T6_AStoreThatWentBack_IsNoticed()
    {
        var root = Directory.CreateTempSubdirectory("probe").FullName;
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "../../../../../provider-migration/store/init.sh"));
        var bare = Path.Combine(root, "s.git");
        Assert.Equal(0, Run("sh", script, bare, Records.A));
        using var store = new GitRecordStore(Records.A, bare, Path.Combine(root, "clone"));
        await store.PutAsync("acme/2/arrival", "one\n", No);
        await store.PutAsync("acme/2/departure", "two\n", No);
        _out.WriteLine("before: " + string.Join(", ", await store.ListAsync(No)));
        Assert.Equal(0, Run("git", "-C", bare, "update-ref", "refs/heads/main", "refs/heads/main~1")); // a restore from an older copy
        IReadOnlyList<string> after;
        try { after = await store.ListAsync(No); } catch (RecordStoreException e) { _out.WriteLine("NOTICED " + e.Message); Directory.Delete(root, true); return; }
        _out.WriteLine("after the store went back: " + string.Join(", ", after) + "; departure: " + (await store.ReadAsync("acme/2/departure", No) ?? "null"));
        Directory.Delete(root, true);
        Assert.Contains("acme/2/departure", after);
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static int Run(string f, params string[] args)
    {
        var p = new System.Diagnostics.ProcessStartInfo(f) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var x in args) p.ArgumentList.Add(x);
        using var q = System.Diagnostics.Process.Start(p)!; q.WaitForExit(); return q.ExitCode;
    }

    // T7: registry and Git of a hub are restored together; the service starts in normal mode. The store knows that the tenant left.
    [Fact]
    public async Task T7_ARowOlderThanItsOwnStore_OpensNothing()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Move(a, b);
        var restored = new HubInMemory(Records.A, null, a.Store);
        restored.Registry.Seed(Ready()); // as in the backup
        _out.WriteLine($"B: {b.Row!.State}; A after the restore: {restored.Row!.State}, its file: {OutboxProcessor.SpecOf(restored.Row).Lifecycle}");
        // The registry alone does not read the store, and is not asked alone: the guard stands before every write of the service.
        // MoveApiTests has the same over HTTP, with the outbox, the reconciler and the observer.
        var guard = new MoveGuard(restored.Registry, null, restored.Store, new MoveBook(HubInMemory.OptionsOf(Records.A), new WordSeal(HubInMemory.KeyOf(Records.A))));
        var why = await guard.WhyNotAsync(No);
        _out.WriteLine(why ?? "nothing in the way");
        Assert.Contains("this registry is older than the record store of site-a: acme: acme/2/departure is in this hub's store (it is at site-b), and the row says ready, generation 1", why);
        var whole = new MoveGuard(a.Registry, null, a.Store, new MoveBook(HubInMemory.OptionsOf(Records.A), new WordSeal(HubInMemory.KeyOf(Records.A))));
        Assert.Null(await whole.WhyNotAsync(No));
    }

    // T8: a second order at the hub that was left, when the first mark travelled and was lifted there.
    [Fact]
    public async Task T8_AnOrderAtTheHubThatWasLeft_IsWrittenDown()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Must(a.Registry.SuspendAsync("acme", Omar, No));
        await Move(a, b);
        await Must(b.Registry.ResumeAsync("acme", Omar, No));
        var events = (await a.Registry.EventsAsync("acme", No)).Count;
        var order = await a.Registry.SuspendAsync("acme", Rita, No);
        _out.WriteLine($"B: {b.Row!.State}. A answers {order.Kind}: {order.Reason}; new events: {(await a.Registry.EventsAsync("acme", No)).Count - events}");
        Assert.True((await a.Registry.EventsAsync("acme", No)).Count > events);
    }

    // T9: an order while a rehearsal of the target is in the file.
    [Fact]
    public async Task T9_AnOrderAtTheTarget_WritesTheFile()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        var g = await Prepare(a, b);
        await Must(a.Moves.StartRehearsalAsync("acme", g, "", Omar, No));
        a.Cluster.RanAtTheSource(a.Row!, "data", rehearsal: true);
        var n = a.Row!.HubMove!.Rehearsal;
        await Must(a.Moves.SayCopiedAsync("acme", b.Name, g, MadeIn.RehearsalRun(n), No));
        await Carry(a, b, $"acme/{g}/copied-rehearsal-{n}");
        b.Registry.CompleteOutbox();
        var before = GitCliWriter.Render(OutboxProcessor.SpecOf(b.Row!));
        await Must(b.Registry.SuspendAsync("acme", Omar, No));
        var pending = await b.Registry.TenantsWithPendingOutboxAsync(No);
        _out.WriteLine($"the file has to change: {before != GitCliWriter.Render(OutboxProcessor.SpecOf(b.Row!))}; an entry in the outbox: {pending.Contains("acme")}");
        Assert.Contains("acme", pending);
    }

    // T10: an answer to another departure is stored, and takes the place of the right one.
    [Fact]
    public async Task T10_AnAnswerToAnotherDeparture_IsNotStored()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        var g = await Prepare(a, b);
        await Leave(a, b, g);
        var wrong = Records.Taken(g) with { Departure = Records.Hash };
        var r = await a.Moves.ReceiveAsync(WordSeal.Sign(wrong.Render(), HubInMemory.KeyOf(Records.B)), Omar, No);
        _out.WriteLine($"wrong taken: {r.Kind} {r.Reason}; in the store: {a.Store.Files.ContainsKey($"acme/{g}/taken")}");
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        try { var x = await a.Moves.ReceiveAsync(b.Store.Files[$"acme/{g}/refused"], Omar, No); _out.WriteLine($"right refused: {x.Kind} {x.Reason}"); } catch (MoveRefusedException e) { _out.WriteLine("right refused: " + e.Message); }
        Assert.False(a.Store.Files.ContainsKey($"acme/{g}/taken"));
    }

    // T11: a return refused, and the registry is of the time of the arrival: does the approved purge date survive?
    [Fact]
    public async Task T11_ThePurgeDateOfTheCopy_SurvivesARecovery_FromARowThatHasIt()
    {
        var date = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        _s.Tenant("acme", "arriving/3", null, cluster: "suspended/3");
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Hub = Records.B, HubGeneration = 2, Build = Records.Build, EncryptedColumns = "", Paper = Records.Arrival(3, Records.B, Records.A).Render(), Stored = true, HasDeparted = true,
            Before = new DepartedBefore(1, Records.B, 2, Records.Departure().Render(), 1, ClosedMarks.Suspended, date) } });
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A), Records.Refused(3, Records.B, Records.A));
        await _s.Recover();
        _out.WriteLine($"row {Acme.State}/{Acme.Generation}, purge {Acme.HubMove!.PurgeAfter}, copy gone {Acme.HubMove.CopyGone}");
        Assert.Equal((TenantStates.Departed, 1, date), (Acme.State, Acme.Generation, Acme.HubMove.PurgeAfter));
    }

    // T12: an offboarding that two people ordered at the target, which then refuses an arrival to which the tenant never left.
    [Fact]
    public async Task T12_AnOrderCarriedByARefusal_ReachesASourceThatNeverDeparted()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        var g = await Prepare(a, b);
        await Must(a.Moves.StopAsync("acme", g, "", Omar, No));
        await Must(b.Registry.RequestOffboardingAsync("acme", Rita, No));
        var approved = await b.Registry.ApproveOffboardingAsync("acme", Ada, 30, No);
        _out.WriteLine($"approved at B: {approved.Kind}, {approved.Reason}");
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        var file = b.Store.Files[$"acme/{g}/refused"];
        _out.WriteLine("the record says " + file.Split('\n').First(l => l.StartsWith("closed")));
        var events = (await a.Registry.EventsAsync("acme", No)).Count;
        var got = await a.Moves.ReceiveAsync(file, Omar, No);
        _out.WriteLine($"A: {got.Kind}, note '{got.Reason}', new events {(await a.Registry.EventsAsync("acme", No)).Count - events}, mark {a.Row!.HubMove!.Mark}");
        await Must(a.Moves.CallOffAsync("acme", Omar, No));
        _out.WriteLine($"called off: {a.Row!.State}");
        Assert.NotEqual(TenantStates.Provisioning, a.Row.State);
    }

    // T13: a return that is given up while the old copy is still there.
    [Fact]
    public async Task T13_AReturnGivenUp_BeforeTheOldCopyIsGone_HasAWayOut()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Move(a, b);
        await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Rita, No));
        await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Ada, No));
        await Must(a.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-x", Records.B, 2, Records.Build, ""), Omar, No));
        _out.WriteLine("prepared:\n" + GitCliWriter.Render(OutboxProcessor.SpecOf(a.Row!)));
        (a.Cluster.OldCopyIsGone, a.Cluster.ArrivalIsGone) = (false, false); // the old database has the name of the new one, and is there
        Assert.Contains("that are to go are not gone", (await a.Moves.RefuseAsync("acme", Omar, No)).Reason);
        Assert.Contains("move: \"refused\"\noldCopy: true\nstop: 1\n", GitCliWriter.Render(OutboxProcessor.SpecOf(a.Row!))); // the removal goes on
        a.Cluster.OldCopyIsGone = true;
        Assert.Contains("key pair of generation 3 are not gone", (await a.Moves.RefuseAsync("acme", Omar, No)).Reason);
        Assert.EndsWith("move: \"refused\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(a.Row!)));
        a.Cluster.ArrivalIsGone = true;
        var r = await a.Moves.RefuseAsync("acme", Omar, No);
        _out.WriteLine($"refusal: {r.Kind} {r.Reason}; old copy {a.Row!.HubMove!.OldCopy}; file:\n{GitCliWriter.Render(OutboxProcessor.SpecOf(a.Row))}");
        var again = await a.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-x", Records.B, 3, Records.Build, ""), Omar, No);
        _out.WriteLine($"another arrival: {again.Kind} {again.Reason}");
        Assert.Equal((ResultKind.Accepted, ResultKind.Accepted, 4), (r.Kind, again.Kind, a.Row!.Generation));
    }

    /// <summary>The other way round: the store is the older one. What the row knows to be stored is not there.</summary>
    [Fact]
    public async Task AStoreThatLacksWhatTheRowKnows_StopsEveryWrite()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Move(a, b);
        foreach (var (hub, lost, says) in new[] { (a, "acme/2/taken", "`taken` is stored"), (b, "acme/2/taken", "`taken` of this hub is not there"), (a, "acme/2/departure", "`departure` is stored") })
        {
            hub.Store.Files.Remove(lost);
            var why = await new MoveGuard(hub.Registry, null, hub.Store, new MoveBook(HubInMemory.OptionsOf(hub.Name), new WordSeal(HubInMemory.KeyOf(hub.Name)))).WhyNotAsync(No);
            Assert.Contains($"the record store of {hub.Name} lacks what the registry knows: acme: ", why);
            Assert.Contains(says, why);
            Assert.Contains("recovery add-record", why);
        }
    }

    /// <summary>It came back, with an order to close. A row from before the departure is of the same generation, and does not know the order: its stop shows it.</summary>
    [Fact]
    public void ARowFromBeforeADepartureThatWasGivenBack_IsBehind()
    {
        var state = MoveHistory.Of("acme", [Records.Arrival(), Records.Copied(), Records.Departure(), Records.Refused() with { Closed = ClosedMarks.Suspended }], Records.A);
        Assert.Equal(MovedTo.Back, state!.To);
        Assert.Contains("gave it back", MoveWitness.IsBehind(Ready(), state));
        Assert.Null(MoveWitness.IsBehind(Ready() with { HubMove = new HubMove { Stop = 1 } }, state));
        Assert.Null(MoveWitness.IsBehind(Ready(2), state)); // a later life of its own
    }

    /// <summary>The copy of a return is seen gone, its own refusal could not be stored, and two people signed one meanwhile. It is departed again, with its date.</summary>
    [Fact]
    public async Task AReturnThatTwoPeopleRefused_AfterItsCopyWasSeenGone_IsDepartedAgain()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Move(a, b);
        await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Rita, No));
        await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Ada, No));
        await Prepare(b, a);
        a.Store.FailWrites = true;
        await Assert.ThrowsAsync<RecordStoreException>(() => a.Moves.RefuseAsync("acme", Omar, No));
        a.Store.FailWrites = false;
        Assert.Equal((TenantStates.Refused, true, false), (a.Row!.State, a.Row.HubMove!.ArrivalGone, a.Row.HubMove.Stored));

        await Must(a.Moves.ReceiveAsync(WordSeal.Sign(Records.Emergency(3, Records.B, Records.A).Render(), HubInMemory.EmergencyKey), Omar, No));

        Assert.Equal((TenantStates.Departed, 1, true), (a.Row!.State, a.Row.Generation, a.Row.HubMove!.CopyGone));
    }

    /// <summary>An old refusal is a signed record for ever, and anybody can bring it again. It closes no later stop, and turns no move into an offboarding.</summary>
    [Fact]
    public async Task TheOrderOfAnEarlierRefusal_MarksNoLaterStop()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        var first = await Prepare(a, b);
        await Must(b.Registry.SuspendAsync("acme", Rita, No));
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        var old = b.Store.Files[$"acme/{first}/refused"];
        var second = await Prepare(a, b);
        await Must(a.Moves.StopAsync("acme", second, "", Omar, No));

        for (var i = 0; i < 2; i++)
        {
            var got = await a.Moves.ReceiveAsync(old, Omar, No);
            Assert.Equal(ResultKind.Accepted, got.Kind);
            Assert.Contains("not in force: give it here", got.Reason); // named each time
        }
        Assert.Equal((TenantStates.Departing, ClosedMarks.None), (a.Row!.State, a.Row.HubMove!.Mark));
        Assert.Single(await a.Registry.EventsAsync("acme", No), e => e.Kind == EventKinds.RefusedWithOrder);

        // The refusal of this very arrival does mark it.
        await Must(b.Registry.SuspendAsync("acme", Rita, No));
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        await Must(a.Moves.ReceiveAsync(b.Store.Files[$"acme/{second}/refused"], Omar, No));
        Assert.Equal(ClosedMarks.Suspended, a.Row!.HubMove!.Mark);
    }

    /// <summary>Everything but one thing is right: then the row is not marked.</summary>
    [Fact]
    public void OnlyTheRefusalOfThisArrival_MarksTheRow()
    {
        var arrival = Records.Arrival();
        var row = Ready() with { State = TenantStates.Departing, HubMove = new HubMove { Stop = 1, ArrivalGeneration = 2, ArrivalKey = arrival.Key, EncryptedColumns = "" } };
        var refusal = Records.Refused() with { Closed = ClosedMarks.Offboarding, Departure = MoveRecord.NoDeparture };
        string? Mark(Tenant t, MoveRecord r, MoveRecord? of) => TenantRules.OrderOfARefusal(t, r, of, false).Change?.OnRow!(t).HubMove?.Mark is { } mark and not ClosedMarks.None ? mark : null;
        Assert.Equal(ClosedMarks.Offboarding, Mark(row, refusal, arrival));
        Assert.Null(Mark(row, refusal with { Generation = 3 }, arrival with { Generation = 3 }));
        Assert.Null(Mark(row, refusal with { Target = Records.C }, arrival));
        Assert.Null(Mark(row, refusal with { Target = Records.C }, arrival with { Target = Records.C, Key = "another" }));
        Assert.Null(Mark(row, refusal with { Source = Records.C }, arrival));
        Assert.Null(Mark(row, refusal with { Env = "test" }, arrival));
        Assert.Null(Mark(row, refusal with { Tenant = "globex" }, arrival));
        Assert.Null(Mark(row, refusal, null));
        Assert.Null(Mark(row with { State = TenantStates.Ready }, refusal, arrival));
        Assert.Equal((null, null), TenantRules.OrderOfARefusal(row, refusal with { Closed = ClosedMarks.None }, arrival, false));

        // Each effect from its own place: the event from the events, the mark from the row.
        Assert.NotNull(TenantRules.OrderOfARefusal(row, refusal, arrival, written: true).Change); // written down when the row could not take the mark
        var marked = row with { HubMove = row.HubMove! with { Mark = ClosedMarks.Offboarding } };
        Assert.NotNull(TenantRules.OrderOfARefusal(marked, refusal, arrival, written: false).Change); // closed already by an order here, and nobody wrote this one down
        var (nothing, says) = TenantRules.OrderOfARefusal(marked, refusal, arrival, written: true);
        Assert.Null(nothing);
        Assert.Contains("it stays closed when the move is called off", says);
    }

    /// <summary>The refusal comes while the stop begins: after the look at the store, before the row. It is written down for a tenant that works, and still marks the stop.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // and the service is killed before it looks again: then the call-off does
    public async Task ARefusalThatComesWhileTheStopBegins_StillMarksIt(bool killed)
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Prepare(a, b);
        await Must(b.Registry.SuspendAsync("acme", Rita, No));
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        var reads = 0;
        a.Store.OnRead = name =>
        {
            if (name == "acme/2/arrival" && reads++ == 0)
            {
                a.Store.OnRead = killed ? later => a.Store.FailReads = later == "acme/2/refused" : null;
                a.Store.Files["acme/2/refused"] = b.Store.Files["acme/2/refused"];
            }
        };
        if (killed)
        {
            await Assert.ThrowsAsync<RecordStoreException>(() => a.Moves.StopAsync("acme", 2, "", Omar, No));
            (a.Store.OnRead, a.Store.FailReads) = (null, false);
            Assert.Equal((TenantStates.Departing, ClosedMarks.None), (a.Row!.State, a.Row.HubMove!.Mark));
        }
        else
        {
            var stopped = await a.Moves.StopAsync("acme", 2, "", Omar, No);
            Assert.Contains("refused while the stop began: call it off", stopped.Reason);
            Assert.Equal(ClosedMarks.Suspended, a.Row!.HubMove!.Mark);
        }
        await Must(a.Moves.CallOffAsync("acme", Omar, No));
        Assert.Equal(TenantStates.Suspended, a.Row!.State);
        Assert.Single(await a.Registry.EventsAsync("acme", No), e => e.Kind == EventKinds.RefusedWithOrder);
    }

    /// <summary>The event is there from a time when the tenant worked. The same record, brought during the stop that it answers, still marks it.</summary>
    [Fact]
    public async Task AnOrderThatWasWrittenDownBefore_StillMarksTheStopThatItAnswers()
    {
        var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
        a.Registry.Seed(Ready());
        await Prepare(a, b);
        await Must(b.Registry.SuspendAsync("acme", Rita, No));
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        var arrival = MoveRecord.Parse(WordSeal.TextOf(a.Store.Files["acme/2/arrival"]));
        Assert.Contains("not in force", (await a.Moves.ReceiveAsync(b.Store.Files["acme/2/refused"], Omar, No)).Reason);
        a.Registry.Seed(a.Row! with { State = TenantStates.Departing, HubMove = new HubMove { Stop = 1, ArrivalGeneration = 2, ArrivalKey = arrival.Key, EncryptedColumns = "" } });

        for (var i = 0; i < 2; i++)
        {
            Assert.Contains("it stays closed", (await a.Moves.ReceiveAsync(b.Store.Files["acme/2/refused"], Omar, No)).Reason);
            Assert.Equal(ClosedMarks.Suspended, a.Row!.HubMove!.Mark);
        }
        Assert.Equal([false, true], (await a.Registry.EventsAsync("acme", No)).Where(e => e.Kind == EventKinds.RefusedWithOrder).Select(e => (bool)e.Detail!["marked"]!));
    }

    public static TheoryData<string> Killed => ["says arrival", "takes arrival", "says copied", "takes copied", "says departure", "takes departure", "says taken", "takes taken", "says refused", "takes refused", "takes refused, never left", "says refused, of a return", "takes the refusal of two people"];

    /// <summary>
    /// Each record, said and taken: the store has it, and the service is killed before the row. The same call again ends exactly as
    /// if nothing had happened: the same row, the same events, the same store.
    /// </summary>
    [Theory]
    [MemberData(nameof(Killed))]
    public async Task KilledBetweenTheStoreAndTheRow_TheSameCallEndsAsIfNothingHadHappened(string step)
    {
        async Task<(string Row, string Events, string Store, string? Reason)> Play(bool kill)
        {
            var (a, b) = (new HubInMemory(Records.A), new HubInMemory(Records.B));
            a.Registry.Seed(Ready());
            (HubInMemory Hub, Func<Task<RegistryResult>> Call) at = default;
            Func<Task<RegistryResult>> Bring(HubInMemory from, HubInMemory to, string name) => () => to.Moves.ReceiveAsync(from.Store.Files[name], Omar, No);
            async Task Until(string what)
            {
                await Must(b.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-x", Records.A, 1, Records.Build, ""), Omar, No));
                b.Cluster.MadeThePair(b.Row!);
                if (what == "arrival") return;
                await Must(b.Moves.SayArrivalAsync("acme", null, Omar, No));
                if (what == "arrival said") return;
                await Carry(b, a, "acme/2/arrival");
                await Must(a.Moves.StopAsync("acme", 2, "", Omar, No));
                a.Cluster.RanAtTheSource(a.Row!, "data");
                if (what == "copied") return;
                await Must(a.Moves.SayCopiedAsync("acme", Records.B, 2, MadeIn.Stop(a.Row!.HubMove!.Stop), No));
                if (what == "copied said") return;
                await Carry(a, b, "acme/2/copied-1");
                b.Cluster.Loaded(b.Row!, "data");
                if (what == "departure") return;
                await Must(a.Moves.DepartAsync("acme", Records.B, 2, Omar, No));
                if (what == "departure said") return;
                await Carry(a, b, "acme/2/departure");
            }
            switch (step)
            {
                case "says arrival": await Until("arrival"); at = (b, () => b.Moves.SayArrivalAsync("acme", null, Omar, No)); break;
                case "takes arrival": await Until("arrival said"); at = (a, Bring(b, a, "acme/2/arrival")); break;
                case "says copied": await Until("copied"); at = (a, () => a.Moves.SayCopiedAsync("acme", Records.B, 2, MadeIn.Stop(1), No)); break;
                case "takes copied": await Until("copied said"); at = (b, Bring(a, b, "acme/2/copied-1")); break;
                case "says departure": await Until("departure"); at = (a, () => a.Moves.DepartAsync("acme", Records.B, 2, Omar, No)); break;
                case "takes departure": await Until("departure said"); at = (b, Bring(a, b, "acme/2/departure")); break;
                case "says taken": await Until(""); at = (b, () => b.Moves.AcceptAsync("acme", Omar, No)); break;
                case "takes taken": await Until(""); await Must(b.Moves.AcceptAsync("acme", Omar, No)); at = (a, Bring(b, a, "acme/2/taken")); break;
                case "says refused": await Until(""); at = (b, () => b.Moves.RefuseAsync("acme", Omar, No)); break;
                case "takes refused": await Until(""); await Must(b.Moves.RefuseAsync("acme", Omar, No)); at = (a, Bring(b, a, "acme/2/refused")); break;
                case "takes refused, never left":
                    await Until("departure");
                    await Must(b.Registry.SuspendAsync("acme", Rita, No));
                    await Must(b.Moves.RefuseAsync("acme", Omar, No));
                    at = (a, Bring(b, a, "acme/2/refused"));
                    break;
                case "says refused, of a return":
                    await Move(a, b);
                    await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Rita, No));
                    await Must(a.Moves.AgreeToReturnAsync("acme", Records.B, 2, Ada, No));
                    await Prepare(b, a);
                    at = (a, () => a.Moves.RefuseAsync("acme", Omar, No));
                    break;
                default:
                    await Until("");
                    at = (b, () => b.Moves.ReceiveAsync(WordSeal.Sign(Records.Emergency().Render(), HubInMemory.EmergencyKey), Omar, No));
                    break;
            }
            if (kill)
            {
                at.Hub.Store.LoseTheAnswer = true;
                await Assert.ThrowsAsync<RecordStoreException>(at.Call);
                at.Hub.Store.LoseTheAnswer = false;
            }
            var last = await at.Call();
            Assert.True(last.Kind == ResultKind.Accepted, $"{step}, killed {kill}: {last.Reason}");
            // Done is done: once more changes neither row nor events nor store. A step whose state is over says so.
            var (done, events, files) = (at.Hub.Row, (await at.Hub.Registry.EventsAsync("acme", No)).Count, at.Hub.Store.Files.Count);
            await at.Call();
            Assert.Equal((done, events, files), (at.Hub.Row, (await at.Hub.Registry.EventsAsync("acme", No)).Count, at.Hub.Store.Files.Count));
            var row = at.Hub.Row!;
            return ($"{row.State}/{row.Generation} {System.Text.Json.JsonSerializer.Serialize(row.HubMove is { } m ? m with { ArrivalKey = null } : null)}", string.Join(", ", (await at.Hub.Registry.EventsAsync("acme", No)).Select(e => e.Kind)),
                string.Join(", ", at.Hub.Store.Files.Keys), last.Reason);
        }

        Assert.Equal(await Play(false), await Play(true));
    }
}

using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.GitOps;
using TenantManager.Tests.Recovery;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Moves;

/// <summary>The findings of the fourth review of 2026-12-25.</summary>
public sealed class MoveFourthReviewTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly RecoveryScenario _s;
    private readonly InMemoryRecordStore _store = new();
    private string _hub = Records.A;
    private static readonly Audit Omar = new("omar", "t"), Rita = new("rita", "t"), Ada = new("ada", "t");
    private static readonly CancellationToken No = CancellationToken.None;

    public MoveFourthReviewTests(SignersFixture people)
    {
        _s = new RecoveryScenario(people)
        {
            NoMovesBy = null,
            Records = (papers, ct) => RecoveryCommand.Records(_store, Book, new PlacementOptions { StandardCluster = "pool-a", PremiumCluster = "pool-a" })(papers, ct),
        };
        _s.Tenant("globex", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
    }

    private MoveBook Book => new(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub)));
    public void Dispose() => _s.Dispose();
    private static string Sign(MoveRecord r) => WordSeal.Sign(r.Render(), HubInMemory.KeyOf(r.Signer));
    private void Store(params MoveRecord[] records) { foreach (var r in records) _store.Files[r.Name] = Sign(r); }
    private Tenant Acme => _s.RowOf("acme")!;
    private static async Task Must(Task<RegistryResult> t) { var r = await t; Assert.True(r.Kind == ResultKind.Accepted, r.Reason); }
    private Task<string?> Guard(string id = "acme") => new MoveGuard(_s.Registry, null, _store, Book).WhyNotAsync(id, No);

    private Task<string?> EveryId() => new MoveGuard(_s.Registry, null, _store, Book).WhyNotEveryIdAsync(No);

    private void TwoPeople(int generation, string order = "no-move")
    {
        _s.Order("acme", generation, order);
        _s.Order("acme", generation, order, by: "Carla");
    }

    private async Task<Entry> Recovered()
    {
        var list = await _s.Recover();
        Assert.All((await _s.Compare()).Entries, e => Assert.True(e.Row is null && e.File is null && e.Undecided is null && e.PutBack.Count == 0, $"{e.Id}: {e.Row} {e.File} {e.Undecided}"));
        Assert.Null(await Guard("globex"));
        return list.Entries.Single(e => e.Id == "acme");
    }

    // F1: the tenant came back and lives here as generation 3. Registry, Git and store come back from the days when the return was only prepared and the old copy was being removed.
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "ready/3")]
    [InlineData(false, null)]
    public async Task F1_ALivingTenantInDoubt_KeepsItsData(bool registry, string? list)
    {
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken());
        var hub = new HubInMemory(Records.A, _s.Registry, _store);
        _s.Tenant("acme", "departed/1", null, list: list, cluster: "active/3");
        _s.Database("acme", "present");
        _s.Registry.Seed(new Tenant("acme", "Tenant acme", "prod", "standard", "pool-a", TenantStates.Departed, 1, DateTimeOffset.UtcNow.AddHours(-1))
        { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), Stored = true, Taken = true, HasDeparted = true } });
        foreach (var who in new[] { Rita, Ada }) await Must(hub.Moves.AgreeToReturnAsync("acme", Records.B, 2, who, No));
        await Must(hub.Moves.ArriveAsync(new ArrivalPlan("acme", "Tenant acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, ""), Omar, No));
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));
        Assert.Contains("oldCopy: true", _s.FileOf("acme"));
        if (!registry) _s.Registry.Seed(new Tenant("acme", "Tenant acme", "prod", "standard", "pool-a", TenantStates.Departed, 1, DateTimeOffset.UtcNow.AddHours(-1))
        { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), Stored = true, Taken = true, HasDeparted = true } });

        Assert.NotNull((await Recovered()).Doubt);

        // Nothing in it asks for a removal, or says that nothing of the tenant is to be here.
        Assert.EndsWith("ring: \"standard\"\nlifecycle: \"suspended\"\n", _s.FileOf("acme"));
    }

    // F2: the departure was signed, and a person has the file with him. Registry and store come back older; the list knows that it left. Two people ask the other hub, honestly.
    [Fact]
    public async Task F2_ADepartureOnItsWay()
    {
        var (a, b) = (new HubInMemory(Records.A, _s.Registry, _store), new HubInMemory(Records.B));
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        await Must(b.Moves.ArriveAsync(new ArrivalPlan("acme", "Tenant acme", "prod", "standard", "customer", "standard", "pool-a", Records.A, 1, Records.Build, ""), Omar, No));
        b.Cluster.MadeThePair(b.Row!); await Must(b.Moves.SayArrivalAsync("acme", null, Omar, No));
        await Must(a.Moves.ReceiveAsync(b.Store.Files["acme/2/arrival"], Omar, No));
        await Must(a.Moves.StopAsync("acme", 2, "", Omar, No)); a.Cluster.RanAtTheSource(a.Row!, "data");
        await Must(a.Moves.SayCopiedAsync("acme", Records.B, 2, MadeIn.Stop(a.Row!.HubMove!.Stop), No));
        var copied = _store.Files.Keys.Single(k => k.Contains("copied"));
        await Must(b.Moves.ReceiveAsync(_store.Files[copied], Omar, No)); b.Cluster.Loaded(b.Row!, "data");
        var (row, papers) = (a.Row!, new Dictionary<string, string>(_s.Registry.Papers));
        await Must(a.Moves.DepartAsync("acme", Records.B, 2, Omar, No));
        var onItsWay = _store.Files["acme/2/departure"];
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(a.Row!)));
        // The disaster: registry and store of just before; Git is of now.
        _s.Registry.Seed(row); _s.Registry.Papers.Clear(); foreach (var p in papers) _s.Registry.Papers[p.Key] = p.Value; _store.Files.Remove("acme/2/departure");
        Assert.NotNull((await Recovered()).Doubt);
        Assert.DoesNotContain("acme/2/departure", b.Store.Files.Keys); // what the two people see at the other hub, truly
        TwoPeople(1);
        Assert.Contains("the other hub refuses that arrival first", (await Recovered()).Doubt);
        Assert.Equal(ResultKind.Conflict, (await _s.Registry.ResumeAsync("acme", Rita, No)).Kind);
        Assert.NotNull(await Guard());

        // So it refuses, and that is brought here. The late file is turned away.
        b.Cluster.ArrivalIsGone = b.Cluster.OldCopyIsGone = true;
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        _store.Files["acme/2/refused"] = b.Store.Files["acme/2/refused"];
        Assert.Null((await Recovered()).Doubt);
        Assert.Null(await Guard());
        await Must(_s.Registry.ResumeAsync("acme", Rita, No));
        Assert.Equal(ResultKind.Conflict, (await b.Moves.ReceiveAsync(onItsWay, Omar, No)).Kind);
        Assert.Equal(TenantStates.Refused, b.Row!.State);
    }

    /// <summary>The `refused` alone is not enough either: it can be of an earlier arrival, and the departure of a later one that this store lacks.</summary>
    [Fact]
    public async Task ARefusedArrival_WithoutTwoPeople_EndsNoDoubtAboutADeparture()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", list: "suspended/1", cluster: "suspended/1");
        _s.Known("acme", "departed", true);
        Store(Records.Arrival(), Records.Refused() with { Departure = MoveRecord.NoDeparture });
        Assert.NotNull((await Recovered()).Doubt);
        Store(Records.Arrival(3));
        TwoPeople(1);
        Assert.NotNull((await Recovered()).Doubt); // one more waits at the other hub
        Store(Records.Refused(3) with { Departure = MoveRecord.NoDeparture });
        Assert.Null((await Recovered()).Doubt);
    }

    /// <summary>Whether a late file does harm, for each kind of record.</summary>
    [Theory]
    [InlineData("acme/2/arrival", "arriving", true)]
    [InlineData("acme/2/arrival", "found", true)]
    [InlineData("acme/2/copied-1", "files", true)]
    [InlineData("acme/2/refused", "said", true)] // this hub refuses again
    [InlineData("acme/2/taken", "said", true)] // of the other hub: it stays closed here
    [InlineData("acme/2/taken", "lived", false)]
    [InlineData("acme/2/taken", "kept", false)]
    [InlineData("acme/2/departure", "left 1", false)]
    [InlineData("acme/*/departure", "left", false)]
    [InlineData("acme/*/records", "barred", false)]
    [InlineData("acme/*/records", "contradicted", false)]
    [InlineData("acme/2/of-a-later-version", "said", false)]
    public async Task WhatMayStillBeOnItsWay(string record, string seen, bool harmless)
    {
        Store(Records.Arrival());
        Assert.Equal(harmless, MoveWitness.IsHarmlessLate(new Need(record, seen), await MovesRead.ReadAsync(_store, Book, new PlacementOptions(), No)));
    }

    // F3: B refused, A has the refusal and has opened. Registry and store of B are of before; Git says `refused`.
    [Fact]
    public async Task F3_ARefusalThatOnlyGitAndTheOtherHubKnow()
    {
        _hub = Records.B;
        _s.Tenant("acme", "arriving/2", null, list: null, cluster: "suspended/2");
        _s.Registry.Seed(new Tenant("acme", "Tenant acme", "prod", "standard", "pool-a", TenantStates.Arriving, 2, DateTimeOffset.UtcNow) { HubMove = new HubMove { Hub = Records.A, HubGeneration = 1, Build = Records.Build, Stored = true, Paper = Records.Arrival().Render(), EncryptedColumns = "", Copied = Records.Copied().Result, CopiedStop = 1, Left = 1 } });
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        _s.Push("acme", "id: \"acme\"\nenv: \"prod\"\ngeneration: 2\ntier: \"standard\"\nclass: \"customer\"\ncluster: \"pool-a\"\nring: \"standard\"\nlifecycle: \"suspended\"\nmove: \"refused\"\n");

        Assert.Contains("acme/2/refused is not in the store", (await Recovered()).Doubt);
        var b = new HubInMemory(_hub, _s.Registry, _store); b.Cluster.Loaded(b.Row!, "data");
        Assert.Contains("only a comparison ends that", (await b.Moves.AcceptAsync("acme", Omar, No)).Reason);

        // Two people say that the other hub does not have it: this one refuses again, and a late one says the same.
        TwoPeople(2);
        var entry = await Recovered();
        Assert.Equal((null, TenantStates.Refused, false), (entry.Doubt, Acme.State, Acme.HubMove!.Stored));
        Assert.Contains("move: \"refused\"\narrivalChart:", _s.FileOf("acme")); // the service itself begins the removal
        Assert.DoesNotContain("oldCopy", _s.FileOf("acme"));
        Assert.True(Acme.HubMove.OldCopy);
        Assert.Contains("oldCopy: true", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));
        b.Cluster.OldCopyIsGone = b.Cluster.ArrivalIsGone = true;
        await Must(b.Moves.RefuseAsync("acme", Omar, No));
        Assert.Contains("acme/2/refused", _store.Files.Keys);
        Assert.Null(await Guard());
    }

    /// <summary>The row waits to store its refusal: nobody has it, and its file is no reason for a doubt.</summary>
    [Fact]
    public async Task ARowThatWaitsToStoreItsRefusal_IsInNoDoubt()
    {
        _hub = Records.B;
        _s.Tenant("acme", "refused/2", null, list: "refused/2", cluster: "suspended/2");
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Hub = Records.A, HubGeneration = 1, Build = Records.Build, OldCopy = true, Paper = Records.Refused().Render() } });
        Store(Records.Arrival());
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));

        var entry = await Recovered();

        Assert.Equal((null, VerdictKind.Refused), (entry.Doubt, entry.Verdict.Kind));
        Assert.Contains("oldCopy: true", _s.FileOf("acme")); // it was there already, and nobody doubts it
    }

    // F4: the only trace of an id is a file that cannot be believed. Two people bar the id, and nobody else waits for it.
    [Fact]
    public async Task F4_AnIdThatWasNeverUsedHere_IsBarred_AndTheRestIsFree()
    {
        _store.Files["acme/2/arrival"] = WordSeal.Sign(Records.Arrival().Render(), HubInMemory.KeyOf(Records.C));
        var first = (await _s.Compare()).Entries.Single(e => e.Id == "acme");
        Assert.Contains("two people order `never-here`", first.Doubt);
        Assert.NotNull(await EveryId());
        _s.Order("acme", 1, "never-here");
        Assert.Null((await _s.Compare()).Entries.Single(e => e.Id == "acme").Wanted); // one person is not enough
        _s.Order("acme", 1, "never-here", by: "Carla");

        Assert.Contains("barred for ever", (await Recovered()).Doubt);

        Assert.Equal((TenantStates.Deleted, null), (Acme.State, _s.FileOf("acme")));
        Assert.Null(await EveryId());
        _store.Files.Clear(); // for ever: also once the file is gone
        Store(Records.Arrival());
        Assert.Contains("barred for ever", (await Recovered()).Doubt);
        Assert.Contains("barred for ever", await Guard());
        Assert.Null(await EveryId());

        // Nor does the word of two people end it, and nobody is told that it does.
        _store.Files.Clear();
        TwoPeople(1);
        var still = (await Recovered()).Doubt;
        Assert.Contains("barred for ever", still);
        Assert.Contains("barred for ever", await Guard());
        Assert.DoesNotContain("no-move", still + await Guard());
        Assert.Contains("barred", Acme.HubMove!.Doubt);
    }

    /// <summary>For an id of which more is known, the same order bars nothing.</summary>
    [Fact]
    public async Task AnIdWithACopy_IsNotBarred()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        _store.Files["acme/2/arrival"] = "not a record";
        TwoPeople(1, "never-here");
        var entry = await Recovered();
        Assert.Contains(entry.Notes, n => n.Contains("does not count: more is known of this tenant"));
        Assert.Equal(TenantStates.Suspended, Acme.State);
        Assert.DoesNotContain("barred", Acme.HubMove!.Doubt);
    }

    /// <summary>Only a cluster has the generation, and the other hub knows the id: it is given up, and held.</summary>
    [Fact]
    public async Task AGenerationThatWasNeverHere_IsHeld()
    {
        _hub = Records.B;
        _s.Tenant("acme", cluster: "suspended/2");
        Assert.Contains("highest-generation answers 404", (await Recovered()).Doubt);
        TwoPeople(2, "never-here");
        var entry = await Recovered();
        Assert.Equal((null, VerdictKind.Held), (entry.Doubt, entry.Verdict.Kind));
    }

    /// <summary>The same for a tenant that never moved: Git, the list or the cluster still has it. An id that nobody knows is named on the list.</summary>
    [Theory]
    [InlineData("active/1", "ready/1", "active/1")]
    [InlineData("active/1", null, "active/1")]
    [InlineData(null, "ready/1", "active/1")]
    [InlineData(null, null, "active/1")]
    [InlineData(null, null, null)]
    public async Task AnOrderForAnIdWithoutARow_HoldsForATenantThatNeverMoved(string? file, string? list, string? cluster)
    {
        _s.Tenant("acme", null, file, list: list, cluster: cluster);
        await _s.Registry.CloseIdAsync("acme", Omar, No);

        var entry = await Recovered();

        Assert.Contains(entry.Notes, n => n.StartsWith("somebody ordered this id closed while it had no row", StringComparison.Ordinal));
        Assert.Equal(cluster is null ? null : TenantStates.Suspended, _s.RowOf("acme")?.State);
        Assert.DoesNotContain("active", _s.FileOf("acme") ?? "");
    }

    /// <summary>Somebody closed the id while it had no row. The comparison that finds the tenant closes it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOrderForAnIdWithoutARow_ClosesTheTenantThatIsFound(bool ordered)
    {
        _hub = Records.B;
        _s.Tenant("acme", null, "active/2", list: "ready/2", cluster: "active/2");
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken());
        if (ordered)
        {
            await _s.Registry.CloseIdAsync("acme", Omar, No);
        }

        await Recovered();

        Assert.Equal(ordered, Acme.State == TenantStates.Suspended);
        if (ordered)
        {
            await Must(_s.Registry.ResumeAsync("acme", Rita, No));
            _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));
            await Recovered();
            Assert.NotEqual(TenantStates.Suspended, Acme.State); // once, and not for ever
        }
    }
}

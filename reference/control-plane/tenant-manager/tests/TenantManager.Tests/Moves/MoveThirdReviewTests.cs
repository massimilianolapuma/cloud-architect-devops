using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.GitOps;
using TenantManager.Tests.Recovery;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Moves;

/// <summary>The findings of the third review of 2026-12-25, and D11: a doubt closes one tenant, never the hub.</summary>
public sealed class MoveThirdReviewTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly RecoveryScenario _s;
    private readonly InMemoryRecordStore _store = new();
    private string _hub = Records.A;
    private static readonly Audit Omar = new("omar", "t"), Rita = new("rita", "t");
    private static readonly CancellationToken No = CancellationToken.None;

    public MoveThirdReviewTests(SignersFixture people)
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
    private Task<string?> Guard(string id = "acme") => new MoveGuard(_s.Registry, null, _store, Book).WhyNotAsync(id, No);

    /// <summary>Compared, signed and written; then nothing more is to be written, and the other tenant goes on.</summary>
    private async Task<Entry> Recovered()
    {
        var list = await _s.Recover();
        Assert.All((await _s.Compare()).Entries, e => Assert.True(e.Row is null && e.File is null && e.Undecided is null && e.PutBack.Count == 0, $"{e.Id}: {e.Row} {e.File} {e.Undecided}"));
        Assert.Null(await Guard("globex"));
        Assert.Equal(TenantStates.Ready, _s.RowOf("globex")!.State);
        return list.Entries.Single(e => e.Id == "acme");
    }

    private static MoveRecord Emergency() => Records.Emergency();
    private static string SignEmergency() => WordSeal.Sign(Emergency().Render(), HubInMemory.EmergencyKey);

    private Tenant Accepted() => new("acme", "Tenant acme", "prod", "standard", "pool-a", TenantStates.Ready, 2, DateTimeOffset.UtcNow.AddHours(-1))
    { HubMove = new HubMove { Build = Records.Build, Copied = Records.Copied().Result, CopiedStop = 1, Left = 1 } };

    /// <summary>The other hub took what the list handed out, and gives it back.</summary>
    private async Task TheOtherHubTook(Entry entry) => _store.Files[entry.HandOut!.Name] = await entry.HandOut.FileAsync(No);

    // R1: the store lost `taken`, which the registry kept, and two people may have refused in the hub's place, by the README: into the target's store first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R1_AKeptTaken_IsNeverPutBackByItself(bool refusedMeanwhile)
    {
        _hub = Records.B;
        _s.Tenant("acme", "ready/2", null, list: null, cluster: "active/2");
        _s.Registry.Seed(Accepted());
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Accepted())));
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        _s.Registry.Papers["acme/2/taken"] = Sign(Records.Taken());

        var first = await Recovered();
        Assert.Contains("acme/2/taken is not in the store", first.Doubt);
        Assert.Contains(first.Notes, n => n.StartsWith("only the registry kept acme/2/taken, and it is not put back by itself. Two people ask the other hub", StringComparison.Ordinal));
        Assert.DoesNotContain("acme/2/taken", _store.Files.Keys);
        Assert.Equal(ResultKind.Conflict, (await _s.Registry.ResumeAsync("acme", Rita, No)).Kind);

        if (refusedMeanwhile)
        {
            // It is found: the arrival ends, also for a row that was accepted.
            _store.Files["acme/2/refused"] = SignEmergency();
            var ended = await Recovered();
            Assert.Equal((VerdictKind.Refused, null, TenantStates.Refused), (ended.Verdict.Kind, ended.Doubt, Acme.State));
            Assert.Contains("with everything that was written here if it was accepted", string.Join(" ", ended.Verdict.Reasons));
            Assert.DoesNotContain("acme/2/taken", _store.Files.Keys);
            return;
        }
        _s.Order("acme", 2, "no-move");
        _s.Order("acme", 2, "no-move", by: "Carla");
        var asked = await Recovered();
        Assert.NotNull(asked.Doubt); // it is handed out, and counts once the other hub has taken it
        Assert.DoesNotContain("acme/2/taken", _store.Files.Keys);
        Assert.Equal(_s.Registry.Papers["acme/2/taken"], await File.ReadAllTextAsync(Directory.GetFiles(_s.Repo.Root, "list-2*.acme-2-taken").Single()));
        await TheOtherHubTook(asked);
        var settled = await Recovered();
        Assert.Equal((null, TenantStates.Suspended), (settled.Doubt, Acme.State));
        Assert.Contains("acme/2/taken", _store.Files.Keys);
        Assert.Equal(ResultKind.Accepted, (await _s.Registry.ResumeAsync("acme", Rita, No)).Kind); // a person opens it
    }

    /// <summary>Two people have asked before the first comparison, and somebody opened it by name: it comes out closed all the same, and a person resumes it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatTwoPeopleSettled_IsClosed_UntilAPersonResumesIt(bool openedByName)
    {
        _hub = Records.B;
        _s.Tenant("acme", "ready/2", null, list: null, cluster: "active/2");
        _s.Registry.Seed(Accepted());
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Accepted())));
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        _s.Registry.Papers["acme/2/taken"] = Sign(Records.Taken());
        _s.Order("acme", 2, "no-move");
        _s.Order("acme", 2, "no-move", by: "Carla");
        if (openedByName)
        {
            _s.Order("acme", 2, "open");
        }

        await TheOtherHubTook(await Recovered());
        Assert.Null((await Recovered()).Doubt);

        Assert.Equal(TenantStates.Suspended, Acme.State);
        Assert.Contains("acme/2/taken", _store.Files.Keys);
    }

    /// <summary>A departure that no store has any more. Two people say that the other hub does not have it either: it did not happen, and the service goes on.</summary>
    [Fact]
    public async Task ADepartureThatNobodyHas_DidNotHappen_WhenTwoPeopleSaySo()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", list: "suspended/1", cluster: "suspended/1");
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, HasDeparted = true } });
        Assert.NotNull((await Recovered()).Doubt);
        _s.Order("acme", 1, "no-move");
        _s.Order("acme", 1, "no-move", by: "Carla");
        Assert.NotNull((await Recovered()).Doubt); // the file may be on its way: the other hub refuses the arrival first
        Store(Records.Arrival(), Records.Refused() with { Departure = MoveRecord.NoDeparture });

        Assert.Null((await Recovered()).Doubt);

        Assert.Equal((TenantStates.Suspended, new HubMove { Stop = 1 }), (Acme.State, Acme.HubMove));
        Assert.Null(await Guard());
        Assert.Equal(ResultKind.Accepted, (await _s.Registry.ResumeAsync("acme", Rita, No)).Kind);
    }

    // R2: what a comparison alone writes into a store that only grows: nothing.
    [Fact]
    public async Task R2_CompareAlone_WritesNothing_AndTheListNamesWhatWasKept()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival());
        _s.Registry.Papers["acme/2/departure"] = Sign(Records.Departure());
        _s.Registry.Papers["acme/2/copied-1"] = Sign(Records.Copied());

        var list = await _s.Compare();

        Assert.Contains("only the registry kept acme/2/copied-1, acme/2/departure: the writing of this list puts that back into the record store", list.Text);
        Assert.Equal(["acme/2/arrival"], _store.Files.Keys);
        Assert.Equal(TenantStates.Ready, Acme.State);
        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
        Assert.Equal(3, _store.Files.Count);
    }

    // R3: a return that was only prepared, known to the list, and an old copy whose namespace is gone or says no generation.
    [Theory]
    [InlineData("departed/1")]
    [InlineData(null)]
    public async Task R3_AnOldCopyThatSaysNoGeneration_IsNoSignOfAnArrival(string? state)
    {
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken());
        var row = new Tenant("acme", "Tenant acme", "prod", "standard", "pool-a", TenantStates.Departed, 1, DateTimeOffset.UtcNow.AddHours(-1))
        { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), Stored = true, Taken = true, HasDeparted = true } };
        _s.Tenant("acme", state, null, list: "arriving/3", cluster: null);
        _s.Database("acme", "present");
        if (state is not null) _s.Registry.Seed(row);
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        _s.Known("acme", "departed", true);

        var entry = await Recovered();

        Assert.Equal((VerdictKind.Departed, 1, null), (entry.Verdict.Kind, entry.Verdict.Generation, entry.Doubt));
        Assert.Null(await Guard());
    }

    // R4: `taken` signed, never carried; registry and store came back older, Git is newer. Nobody has the file any more.
    [Fact]
    public async Task R4_RegistryAndStoreOlder_GitNewer_ClosesThisOneTenant()
    {
        _hub = Records.B;
        _s.Tenant("acme", "arriving/2", null, list: null, cluster: "active/2");
        _s.Registry.Seed(Accepted() with { State = TenantStates.Arriving, HubMove = new HubMove { Hub = Records.A, HubGeneration = 1, Build = Records.Build, Stored = true, Paper = Records.Arrival().Render(), EncryptedColumns = "", Copied = Records.Copied().Result, CopiedStop = 1, Left = 1 } });
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Accepted())));
        Store(Records.Arrival(), Records.Copied(), Records.Departure());

        Assert.Contains("acme/2/taken is not in the store, and the tenant was seen to live here", (await Recovered()).Doubt);
        Assert.Contains("lifecycle: \"suspended\"", _s.FileOf("acme"));

        _s.Order("acme", 2, "no-move");
        _s.Order("acme", 2, "no-move", by: "Carla");
        var signed = await Recovered();
        Assert.Contains("only a comparison ends that", (await new HubInMemory(_hub, _s.Registry, _store).Moves.RefuseAsync("acme", Omar, No)).Reason);
        await TheOtherHubTook(signed);
        Assert.Null((await Recovered()).Doubt);
        Assert.Contains("acme/2/taken", _store.Files.Keys);
        Assert.Equal(TenantStates.Suspended, Acme.State);
        Assert.Null(await Guard());
    }

    // R5: the ring was changed, its file waits; then a record is unreadable, and a person suspends.
    [Fact]
    public async Task R5_ASuspensionBehindAPendingChange_OfTheSameTenant_IsWritten()
    {
        using var keys = new SigningKeyFixture(); using var repo = new GitTestRepo(keys);
        var registry = new InMemoryTenantRegistry(); var outbox = new FakeOutboxStore(); var store = new InMemoryRecordStore();
        OutboxProcessor Out() => new(registry, outbox, new GitCliWriter(repo.Options(), new FakePurgeLookup(), new GuardedHeads(registry, new MoveGuard(registry, null, store, new MoveBook(HubInMemory.OptionsOf("site-a"), new WordSeal("x"))))));
        registry.Seed(new Tenant("acme", "acme", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        registry.Seed(new Tenant("globex", "globex", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Onboard));
        await Out().ProcessPendingAsync(No);
        registry.Seed((await registry.GetAsync("acme", No))! with { Ring = "early" });
        outbox.Add(new OutboxItem(2, "acme", 1, OutboxKinds.ChangeRing));
        store.Files["acme/2/arrival"] = "not a record";
        Assert.Equal(ResultKind.Accepted, (await registry.SuspendAsync("acme", Omar, No)).Kind);
        outbox.Add(new OutboxItem(3, "acme", 1, OutboxKinds.Suspend));
        outbox.Add(new OutboxItem(4, "globex", 1, OutboxKinds.Onboard));

        Assert.Contains("is closed in", (await Assert.ThrowsAsync<UnknownHeadException>(() => Out().ProcessPendingAsync(No))).Message);
        Assert.Contains("ring: \"standard\"\nlifecycle: \"suspended\"", repo.FileAtHead("tenants/acme.yaml"));
        Assert.NotNull(repo.FileAtHead("tenants/globex.yaml")); // the others go on
        var commits = repo.Log().Length;
        await Assert.ThrowsAsync<UnknownHeadException>(() => Out().ProcessPendingAsync(No));
        Assert.Equal((commits, 2), (repo.Log().Length, outbox.Pending.Count)); // once, and the rest waits

        store.Files.Clear();
        await Out().ProcessPendingAsync(No);
        Assert.Contains("ring: \"early\"\nlifecycle: \"suspended\"", repo.FileAtHead("tenants/acme.yaml"));
        Assert.Empty(outbox.Pending);
    }

    // R6: it left, the other hub gave it back; registry and Git are of before; the one order that passes is given.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R6_GivenBack_TheRowLearnsTheStop(bool suspend)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Refused());
        Assert.NotNull(await Guard());
        if (suspend)
        {
            Assert.Equal(ResultKind.Accepted, (await _s.Registry.SuspendAsync("acme", Omar, No)).Kind);
            _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));
        }

        Assert.Null((await Recovered()).Doubt);

        Assert.Equal((TenantStates.Suspended, 1), (Acme.State, Acme.HubMove!.Stop));
        Assert.Null(await Guard());
    }

    // R7: it left, came back, and lives here as generation 3. Registry and Git are of before; the store is of now. A person closes the row of generation 1.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)] // the same without the order: it stays open
    public async Task R7_ASuspensionOfAnOlderLife_ClosesTheOneThatWins(bool known, bool suspend)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: known ? "ready/3" : "ready/1", cluster: "active/3");
        var files = Records.Copied(1, generation: 3, source: Records.B, target: Records.A, left: 2);
        var back = Records.Departure(3, Records.B, Records.A) with { Left = 2, Result = files.Result };
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A), files, back, Records.Taken(3, Records.B, Records.A) with { Departure = back.Digest });
        if (suspend)
        {
            Assert.Equal(ResultKind.Accepted, (await _s.Registry.SuspendAsync("acme", Omar, No)).Kind);
            _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)));
        }

        var entry = await Recovered();

        Assert.Null(entry.Doubt);
        Assert.Equal((suspend, 3), (Acme.State == TenantStates.Suspended, Acme.Generation));
        Assert.Equal(suspend, entry.Copies.Concat(entry.Verdict.Reasons).Any(r => r.Contains("an order for the id suspended/3")));
        Assert.Null(await Guard());
    }

    /// <summary>
    /// Every reason for a doubt is kept in the row. Also when what gave it is gone again and nobody has compared: one person does not open the
    /// tenant, and the service leaves it alone. Only a comparison that finds the records whole, or two people, ends it.
    /// </summary>
    [Theory]
    [InlineData("the store lacks a record that the row knows")]
    [InlineData("the store lacks a record that a file knows")]
    [InlineData("the store lacks a record that the list knows")]
    [InlineData("a file that the registry kept cannot be believed")]
    [InlineData("a file in the store cannot be believed")]
    [InlineData("the records contradict each other")]
    [InlineData("only a cluster has the generation")]
    public async Task NoReasonForADoubt_IsForgotten(string reason)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Action gone = () => Store(Records.Copied(), Records.Departure(), Records.Refused());
        Store(Records.Arrival());
        switch (reason)
        {
            case "the store lacks a record that the row knows":
                _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, HasDeparted = true } });
                break;
            case "the store lacks a record that a file knows":
                _s.Push("acme", RecoveryScenario.File("acme", "suspended", 1, move: "departed"));
                break;
            case "the store lacks a record that the list knows":
                _s.Known("acme", "departed", true);
                break;
            case "a file that the registry kept cannot be believed":
                _s.Registry.Papers["acme/2/departure"] = "not a record";
                gone += () => _s.Registry.Papers.Clear();
                break;
            case "a file in the store cannot be believed":
                _store.Files["acme/2/departure"] = "not a record";
                gone = () => _store.Files.Remove("acme/2/departure");
                break;
            case "the records contradict each other":
                Store(Records.Departure(), Records.Taken(), Records.Refused());
                gone = () => _store.Files.Remove("acme/2/taken");
                break;
            default:
                _s.Tenant("acme", cluster: "active/3");
                gone = () => Store(Records.Copied(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A));
                break;
        }

        Assert.NotNull((await Recovered()).Doubt);
        Assert.NotNull(Acme.HubMove!.Doubt);
        for (var after = 0; after < 2; after++)
        {
            Assert.Contains("only a comparison ends that", (await _s.Registry.ResumeAsync("acme", Rita, No)).Reason);
            Assert.Contains("acme is in doubt", await Guard());
            gone();
        }
        _s.Known("acme", "departed", false);

        Assert.Null((await Recovered()).Doubt);
        Assert.Null(Acme.HubMove?.Doubt);
        Assert.NotEqual(TenantStates.Ready, Acme.State);
        Assert.Null(await Guard());
    }

    /// <summary>Its offboarding is committed, the registry is of before, and a departure is missing: nothing of it is deleted while nobody knows where it is.</summary>
    [Fact]
    public async Task ADeletedTenantInDoubt_IsHeld()
    {
        _s.Tenant("acme", "suspended/1", offboard: 1);
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, HasDeparted = true } });

        Assert.Equal((VerdictKind.Held, true), ((await Recovered()) is var entry ? entry.Verdict.Kind : default, entry.Doubt is not null));

        Assert.Equal((TenantStates.Suspended, 1), (Acme.State, Acme.HeldPurge?.Generation));
        Assert.Null(_s.FileOf("acme") is { } file && file.Contains("purge") ? file : null);
    }

    /// <summary>Everything of a tenant is lost but a record: it gets a row, closed and without data, so that this hub knows its ids again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdThatOnlyTheRecordsKnow_GetsARow(bool contradictory)
    {
        Store(Records.Arrival());
        if (contradictory)
        {
            Store(Records.Departure(), Records.Taken(), Records.Refused());
        }
        Assert.NotNull(await new MoveGuard(_s.Registry, null, _store, Book).WhyNotEveryIdAsync(No));

        Assert.Equal(contradictory, (await Recovered()).Doubt is not null);

        Assert.Equal((TenantStates.Suspended, 1, TenantData.Unknown), (Acme.State, Acme.Generation, Acme.DataGone));
        Assert.NotEqual(ResultKind.Accepted, (await _s.Registry.ResumeAsync("acme", Rita, No)).Kind);
        Assert.Null(await new MoveGuard(_s.Registry, null, _store, Book).WhyNotEveryIdAsync(No));
    }

    /// <summary>The same order in the incident file, for a generation that does not count any more.</summary>
    [Fact]
    public async Task AnOrderInTheIncidentFile_ForAnOlderLife_ClosesTheOneThatWins()
    {
        _s.Tenant("acme", "ready/1", "active/3", list: "ready/3", cluster: "active/3");
        var back = Records.Departure(3, Records.B, Records.A) with { Left = 2 };
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A), back, Records.Taken(3, Records.B, Records.A) with { Departure = back.Digest });
        _s.Order("acme", 1, "suspend");

        Assert.Equal((VerdictKind.Suspended, 3), ((await Recovered()).Verdict.Kind, Acme.Generation));
    }
}

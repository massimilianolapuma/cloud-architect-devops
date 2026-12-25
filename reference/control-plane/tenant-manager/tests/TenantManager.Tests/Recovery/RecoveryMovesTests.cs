using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Moves;

namespace TenantManager.Tests.Recovery;

/// <summary>
/// N5: the comparison after a disaster reads the hub's own store of the records of its moves (ADR 0018; annex H of the
/// platform recovery). The registry, Git, the last known list and the cluster may all be older than a move, or lost.
/// In every scenario a second tenant, without any record, keeps what the ordinary table says.
/// </summary>
public sealed class RecoveryMovesTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly RecoveryScenario _s;
    private readonly InMemoryRecordStore _store = new();
    private string _hub = Records.A;

    public RecoveryMovesTests(SignersFixture people)
    {
        _s = new RecoveryScenario(people)
        {
            NoMovesBy = null,
            Records = ct => MovesRead.ReadAsync(_store, new MoveBook(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub))), new PlacementOptions { StandardCluster = "pool-a", PremiumCluster = "pool-a" }, ct),
        };
        _s.Tenant("globex", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
    }

    public void Dispose() => _s.Dispose();

    private void Store(params MoveRecord[] records)
    {
        foreach (var r in records)
        {
            _store.Files[r.Name] = WordSeal.Sign(r.Render(), r.ShutOut is null ? HubInMemory.KeyOf(r.Signer) : HubInMemory.EmergencyKey);
        }
    }

    private static Entry Of(Comparison c, string id = "acme") => c.Entries.Single(e => e.Id == id);

    private Tenant Acme => _s.RowOf("acme")!;

    /// <summary>Recovers, and looks that a second comparison finds nothing to write, that the other tenant is open, and that the file of this one is closed or gone.</summary>
    private async Task<Entry> Recovered()
    {
        var list = await _s.Recover();
        Assert.Equal(VerdictKind.Open, Of(list, "globex").Verdict.Kind);
        var again = await _s.Compare();
        Assert.All(again.Entries, e => Assert.True(e.Row is null && e.File is null && e.Undecided is null, $"{e.Id}: {e.Row} {e.File} {e.Undecided}"));
        return Of(list);
    }

    private async Task NotOnboarded()
    {
        var hub = new HubInMemory(_hub, _s.Registry, _store);
        Assert.NotNull((await hub.Moves.WhyNotOnboardAsync("acme", CancellationToken.None)).Why);
        var asked = await _s.Registry.OnboardAsync(new NewTenant("acme", "New", "prod", "standard", "pool-a", "customer", "standard") { IdListsSeen = 9 }, new Audit("omar", "t"), CancellationToken.None);
        Assert.Equal(ResultKind.Conflict, asked.Kind);
        Assert.Equal(ResultKind.Conflict, (await _s.Registry.ResumeAsync("acme", new Audit("omar", "t"), CancellationToken.None)).Kind);
        Assert.Null((await hub.Moves.WhyNotOnboardAsync("umbrella", CancellationToken.None)).Why); // a new id is onboarded
    }

    // ---- the id that left, and every copy that does not know it

    public static TheoryData<string, string?, string?, string?, string?, int> WhoDoesNotKnow => new()
    {
        // what, row, file, last known list, cluster, the generation that the row gets
        { "the registry is lost", null, "active/1", "ready/1", "active/1", 1 },
        { "everything but the records is lost", null, null, null, null, 1 },
        { "the registry is older than the departure", "ready/1", "active/1", "ready/1", "active/1", 1 },
        { "Git has a later generation", "ready/1", "active/5", "ready/1", "active/1", 5 },
        { "Git has it, and there is no row", null, "active/5", null, null, 5 },
        { "the cluster has a later generation", "ready/1", "active/1", "ready/1", "active/5", 5 },
        { "the registry has a later generation", "ready/7", "active/7", "ready/7", "active/7", 7 },
        { "the list has a later generation", null, null, "ready/3", null, 3 },
    };

    [Theory]
    [MemberData(nameof(WhoDoesNotKnow))]
    public async Task AStoredDeparture_ClosesTheId_WhateverTheOthersSay(string what, string? row, string? file, string? list, string? cluster, int generation)
    {
        Assert.NotEmpty(what);
        _s.Tenant("acme", row, file, list: list, cluster: cluster);
        _s.Order("acme", generation, "open"); // by name, and it does not count
        Store(Records.Arrival(9), Records.Copied(generation: 9), Records.Departure(9));

        var entry = await Recovered();

        Assert.Equal((VerdictKind.Departed, generation), (entry.Verdict.Kind, entry.Verdict.Generation));
        Assert.Contains("may be at site-b", string.Join(" ", entry.Verdict.Reasons));
        Assert.Contains("does not count: the tenant may be open at another hub", string.Join(" ", entry.Verdict.Reasons));
        Assert.Equal((TenantStates.Departed, generation, true, true, false, Records.B, 9), (Acme.State, Acme.Generation, Acme.HubMove!.HasDeparted, Acme.HubMove.Stored, Acme.HubMove.Taken, Acme.HubMove.Hub, Acme.HubMove.HubGeneration));
        Assert.Contains("lifecycle: \"suspended\"\nmove: \"departed\"\n", _s.FileOf("acme"));
        await NotOnboarded();
    }

    /// <summary>The same copies without a record: the ordinary table, and an opening by name counts.</summary>
    [Fact]
    public async Task WithoutARecord_TheSameTenantIsAsTheTableSays()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival()); // the target prepared, and the tenant never left

        Assert.Equal(VerdictKind.Open, (await Recovered()).Verdict.Kind);
        Assert.Null(Acme.HubMove);
    }

    /// <summary>Its copy here was purged before the disaster: deleted, and still not a new id. A return goes on above both numbers.</summary>
    [Theory]
    [InlineData("ready/1")]
    [InlineData("deleted/1")]
    [InlineData(null)]
    public async Task AnIdThatLeft_AndWasPurgedHere_StaysOneThatLeft(string? row)
    {
        _s.Tenant("acme", row, offboard: 1);
        Store(Records.Arrival(), Records.Departure(), Records.Taken());

        Assert.Equal(VerdictKind.Deleted, (await Recovered()).Verdict.Kind);
        Assert.Equal((TenantStates.Deleted, true), (Acme.State, Acme.HubMove!.HasDeparted));
        await NotOnboarded();
        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build);
        Assert.Equal(3, TenantRules.Arrive(Acme, plan, Records.A, DateTimeOffset.UtcNow).NewRow!.Generation);
    }

    // ---- the last known list

    /// <summary>A list from before it said who has left: absent is not a no, and the list of the comparison says so to those who sign.</summary>
    [Fact]
    public async Task AListThatDoesNotSayWhoLeft_IsNotANo()
    {
        _s.Tenant("acme", null, "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Departure());

        Assert.Contains("does not say which ids have left, which is not a no", (await _s.Compare()).Text);
        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);

        foreach (var id in new[] { "acme", "globex", "initech" })
        {
            _s.Known(id, "departed", id == "acme");
        }
        Assert.DoesNotContain("which is not a no", (await _s.Compare()).Text);
        Assert.Equal(VerdictKind.Departed, Of(await _s.Compare()).Verdict.Kind);
        _s.Known("acme", "departed", false); // it says no, and the record is there
        Assert.Equal(VerdictKind.Departed, Of(await _s.Compare()).Verdict.Kind);
        _s.Known("acme", "departed", "yes");
        await Refused("neither true nor false");
    }

    /// <summary>The list closes: it knows of a departure that the store lacks, so the store is not whole, and nobody can tell who else has left.</summary>
    [Fact]
    public async Task AListThatKnowsMoreThanTheStore_StopsTheComparison()
    {
        _s.Tenant("acme", null, "active/1", list: "ready/1", cluster: "active/1");
        _s.Known("acme", "departed", true);
        await Refused("is not whole, or not this hub's. It lacks what others know: acme: the last known list says that it has departed");

        Store(Records.Arrival(), Records.Departure());
        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
    }

    [Fact]
    public async Task TheListOfTheService_SaysWhoLeft()
    {
        _s.Tenant("acme", "ready/1", "active/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Departure());
        await _s.Recover();
        await _s.MakeKnownList();
        _s.Registry.Forget("acme");

        var list = await _s.Compare();

        Assert.Equal((VerdictKind.Departed, "last known list suspended/1"), (Of(list).Verdict.Kind, Of(list).Copies.Single(c => c.StartsWith("last known list"))));
        _store.Files.Clear();
        await Refused("the last known list says that it has departed");
    }

    // ---- a store that is not believed, or not there

    private async Task Refused(string why)
    {
        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Compare());
        Assert.Contains(why, refused.Message);
    }

    [Fact]
    public async Task ARecordThatIsForged_Changed_OrUnderAnotherName_StopsTheComparison()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        var right = Records.Refused();
        Store(Records.Arrival(), Records.Departure());
        foreach (var key in new[] { HubInMemory.KeyOf(Records.A), HubInMemory.KeyOf(Records.C), HubInMemory.EmergencyKey, new string('F', 40) })
        {
            _store.Files[right.Name] = WordSeal.Sign(right.Render(), key);
            await Refused("acme/2/refused in the store cannot be believed");
        }
        _store.Files[right.Name] = WordSeal.Sign(right.Render(), HubInMemory.KeyOf(Records.B)).Replace("closed: no", "closed: suspended");
        await Refused("cannot be believed");
        _store.Files[right.Name] = WordSeal.Sign(Records.Refused(3).Render(), HubInMemory.KeyOf(Records.B));
        await Refused("it is another record");
        _store.Files.Remove(right.Name);
        _store.Files["_ids/1"] = "not a list";
        await Refused("_ids/1 in the store cannot be believed");
        _store.Files.Remove("_ids/1");

        Store(right);
        Assert.Equal(VerdictKind.Suspended, (await Recovered()).Verdict.Kind); // the true one: it came back
    }

    [Fact]
    public async Task RecordsThatContradictEachOther_StopTheComparison()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Departure(), Records.Taken(), Records.Refused());
        await Refused("`taken` and `refused` are both there");
        _store.Files.Remove("acme/2/refused");
        Store(Records.Taken() with { Departure = Records.Hash });
        await Refused("not one to the departure");
        _store.Files.Remove("acme/2/departure");
        await Refused("not one to the departure");
    }

    /// <summary>An empty registry cannot know that its hub took part in a move. So it is asked every time: the store, or a person by name.</summary>
    [Fact]
    public async Task TheStoreIsAlwaysAskedFor_OrAPersonSaysThatThereIsNone()
    {
        _s.Tenant("acme", null, null, cluster: "active/1");
        _store.FailReads = true;
        await Refused("the records of the moves are not read: the store does not answer");
        _store.FailReads = false;
        var records = _s.Records;
        _s.Records = null;
        await Refused("no record store is configured");

        _s.NoMovesBy = "Bruno";
        Assert.Contains("records of moves: NONE, and Bruno says that this hub has taken part in no move", (await _s.Compare()).Text);
        await _s.Recover();
        Assert.Equal(TenantStates.Suspended, Acme.State);

        _s.Records = records; // the settings say that there is a store
        await Refused("Bruno says that this hub has taken part in no move, and its settings have a record store");
    }

    public static TheoryData<string> Witnesses => ["row", "departed row", "file", "rehearsal", "list", "state on the list"];

    [Theory]
    [MemberData(nameof(Witnesses))]
    public async Task NobodyCanSayThatThereWasNoMove_WhenACopyShowsOne(string witness)
    {
        _s.NoMovesBy = "Bruno";
        _s.Records = null;
        _s.Tenant("acme", "suspended/1", "suspended/1", list: "suspended/1", cluster: "suspended/1");
        await _s.Compare(); // nothing shows one yet
        var closed = Acme;
        switch (witness)
        {
            case "row": _s.Registry.Seed(closed with { HubMove = new HubMove { Stop = 1 } }); break;
            case "departed row": _s.Registry.Seed(closed with { State = TenantStates.Departed }); break;
            case "file": _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(closed) with { Move = "departing", Stop = 1 })); break;
            case "rehearsal": _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(closed) with { RehearsalRun = 1 })); break;
            case "list": _s.Known("acme", "departed", true); break;
            default: _s.Known("acme", "state", "departing"); break;
        }

        await Refused("say that it has: its record store is read");
    }

    /// <summary>What the row knows to be stored has to be there. An empty store, or the one of another day, is not this hub's.</summary>
    [Theory]
    [InlineData(TenantStates.Departed, "its `departure` is stored")]
    [InlineData(TenantStates.Arriving, "its `arrival` is stored")]
    [InlineData(TenantStates.Refused, "its `refused` is stored")]
    [InlineData(TenantStates.Deleted, "the id has departed")]
    public async Task AStoreThatLacksWhatTheRowKnows_StopsTheComparison(string state, string why)
    {
        _s.Tenant("acme", $"{state}/1", null);
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = "x", Stored = true, HasDeparted = true } });

        await Refused(why);
    }

    // ---- the other rows of annex H

    [Fact]
    public async Task Taken_ClosesForEver_AndTheCopyMayBePurgedByTwo()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Departure(), Records.Taken());

        var entry = await Recovered();

        Assert.Contains("closed for ever", string.Join(" ", entry.Verdict.Reasons));
        Assert.True(Acme.HubMove!.Taken);
        Assert.Equal(ResultKind.Accepted, TenantRules.AskCopyGraceEnd(Acme, 1, "rita", "x").Kind);
        await NotOnboarded();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refused_TheTenantIsBack_SuspendedUntilAPersonResumesIt(bool byTwoPeople)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        _s.Order("acme", 1, "open");
        Store(Records.Arrival(), Records.Departure(), byTwoPeople ? Records.Emergency() : Records.Refused());

        var entry = await Recovered();

        Assert.Equal((VerdictKind.Suspended, TenantStates.Suspended), (entry.Verdict.Kind, Acme.State));
        Assert.Contains("only the resume of a person who signs in opens it", string.Join(" ", entry.Verdict.Reasons));
        Assert.True(Acme.HubMove is null or { HasDeparted: false });
        Assert.Equal(ResultKind.Accepted, (await _s.Registry.ResumeAsync("acme", new Audit("omar", "t"), CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task Refused_WithAPurgeThatWaits_IsHeldAsTheTableSays()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", cluster: "suspended/1", purgeAfter: DateTimeOffset.UtcNow.AddDays(9));
        Store(Records.Arrival(), Records.Departure(), Records.Refused());

        Assert.Equal(VerdictKind.Held, (await Recovered()).Verdict.Kind);
    }

    /// <summary>At the target. Without a departure it is arriving, and with one too; nobody opens it by name.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "suspended/2")]
    public async Task AnArrivalWithoutAnAnswer_IsArriving_AndClosed(bool departed, string? file)
    {
        _hub = Records.B;
        _s.Tenant("acme", null, file, cluster: file);
        _s.Order("acme", 2, "open");
        Store([Records.Arrival(), Records.Copied(), .. departed ? new[] { Records.Departure(closed: ClosedMarks.Offboarding) } : []]);

        Assert.Equal((VerdictKind.Arriving, 2), ((await Recovered()).Verdict.Kind, Acme.Generation));

        Assert.Equal((TenantStates.Arriving, true, false, Records.A, Records.Build), (Acme.State, Acme.HubMove!.Stored, Acme.HubMove.Accepted, Acme.HubMove.Hub, Acme.HubMove.Build));
        Assert.Equal(departed ? ClosedMarks.Offboarding : ClosedMarks.Suspended, Acme.HubMove.Mark);
        Assert.Null(Acme.HubMove.Copied); // a `copied` changes nothing here: it is brought again
        Assert.Equal(ResultKind.Conflict, (await _s.Registry.ResumeAsync("acme", new Audit("omar", "t"), CancellationToken.None)).Kind);
        Assert.Equal(ResultKind.Accepted, TenantRules.TakeCopied(Acme, Records.Copied(), Records.B).Kind); // the move is taken up
        Assert.Equal(ResultKind.Accepted, TenantRules.Refuse(Acme, null, Records.B).Kind); // or ended
    }

    [Theory]
    [InlineData(null)]
    [InlineData("suspended/2")]
    public async Task AnArrivalThatWasRefused_HasEnded_WhoeverSignedIt(string? file)
    {
        _hub = Records.B;
        _s.Tenant("acme", null, file, cluster: file);
        Store(Records.Arrival(), Records.Departure(), Records.Emergency());

        Assert.Equal(VerdictKind.Refused, (await Recovered()).Verdict.Kind);

        Assert.Equal((TenantStates.Refused, true, false), (Acme.State, Acme.HubMove!.Stored, Acme.HubMove.ArrivalGone)); // its copy is seen gone before the next one
        Assert.Contains("move: \"refused\"\n", _s.FileOf("acme"));
        await NotOnboarded2();
    }

    /// <summary>At a target the right to onboard is not here in this scenario, so only the records are asked.</summary>
    private async Task NotOnboarded2() =>
        Assert.Equal(ResultKind.Conflict, (await _s.Registry.OnboardAsync(new NewTenant("acme", "New", "prod", "standard", "pool-a", "customer", "standard"), new Audit("omar", "t"), CancellationToken.None)).Kind);

    [Fact]
    public async Task TakenByThisHub_TheTableDecides_AndAnOlderRowOfAMoveIsForgotten()
    {
        _hub = Records.B;
        _s.Tenant("acme", null, "active/2", cluster: "active/2");
        Store(Records.Arrival(), Records.Departure(), Records.Taken());
        Assert.Equal((VerdictKind.Open, 2), ((await Recovered()).Verdict.Kind, Acme.Generation));

        _s.Registry.Seed(Acme with { State = TenantStates.Arriving, HubMove = new HubMove { Hub = Records.A, Build = Records.Build, Paper = Records.Arrival().Render(), Stored = true } });
        Assert.Equal(VerdictKind.Suspended, (await Recovered()).Verdict.Kind); // the row was not active: closed until a person opens it
        Assert.Null(Acme.HubMove);
    }

    [Fact]
    public async Task TakenByThisHub_AndNobodyElseKnowsIt_IsSuspendedUntilOpenedByName()
    {
        _hub = Records.B;
        Store(Records.Arrival(), Records.Departure(), Records.Taken());
        var entry = await Recovered();
        Assert.Equal((VerdictKind.Suspended, 2, "records of moves suspended/2"), (entry.Verdict.Kind, entry.Verdict.Generation, entry.Copies.Single(c => c.StartsWith("records"))));

        _s.Tenant("acme", cluster: "suspended/2");
        _s.Registry.Seed(Acme with { DataGone = null });
        _s.Order("acme", 2, "open");
        Assert.Equal(VerdictKind.Open, Of(await _s.Compare()).Verdict.Kind);
    }

    /// <summary>A `copied` with nothing after it changes no verdict, at either hub.</summary>
    [Theory]
    [InlineData(Records.A)]
    [InlineData(Records.B)]
    public async Task ACopied_ChangesNoVerdict(string hub)
    {
        _hub = hub;
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival());
        var without = Of(await _s.Compare()).Verdict;

        Store(Records.Copied(), Records.Copied(2), Records.CopiedInRehearsal());

        var with = Of(await _s.Compare()).Verdict;
        Assert.Equal((without.Kind, without.Generation), (with.Kind, with.Generation));
        Assert.Equal(without.Reasons, with.Reasons);
    }

    [Fact]
    public async Task ATenantThatCameBack_IsHere_AndOneThatLeftAgainIsNot()
    {
        _s.Tenant("acme", "ready/1", "active/3", list: "ready/3", cluster: "active/3");
        Store(Records.Arrival(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A), Records.Departure(3, Records.B, Records.A), Records.Taken(3, Records.B, Records.A));
        Assert.Equal((VerdictKind.Open, 3), ((await Recovered()).Verdict.Kind, Acme.Generation));
        Assert.True(Acme.HubMove is null or { HasDeparted: false });

        Store(Records.Arrival(4), Records.Departure(4) with { Left = 3 });
        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
        await NotOnboarded();
    }

    // ---- states that were never said

    [Fact]
    public async Task ARowThatWaitsToSayItsRecord_StaysAsItIs_Closed()
    {
        _s.Tenant("acme", "departed/1", "suspended/1", cluster: "suspended/1");
        Store(Records.Arrival());
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), HasDeparted = true } });

        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);

        Assert.Equal((false, Records.Departure().Render(), ClosedMarks.Suspended), (Acme.HubMove!.Stored, Acme.HubMove.Paper, Acme.HubMove.Mark)); // the same call goes on
        await NotOnboarded2();
    }

    /// <summary>"A row that says departing, without its record: closed." Not one of a move any more: the next stop has a number of its own.</summary>
    [Fact]
    public async Task ADepartingRow_IsSuspended()
    {
        _s.Tenant("acme", "departing/1", "suspended/1", cluster: "suspended/1");
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 4 } });

        Assert.Equal(VerdictKind.Suspended, (await Recovered()).Verdict.Kind);
        Assert.Equal((TenantStates.Suspended, 4), (Acme.State, Acme.HubMove!.Stop));
    }

    /// <summary>Only a key pair was made for it. As a suspended tenant a resume would open an empty one.</summary>
    [Theory]
    [InlineData("prepared")]
    [InlineData("refused")]
    public async Task AnArrivalThatWasOnlyPrepared_IsGivenUp_WhenTheRegistryIsLost(string word)
    {
        _hub = Records.B;
        var row = new Tenant("acme", "Acme", "prod", "standard", "pool-a", word == "prepared" ? TenantStates.Arriving : TenantStates.Refused, 2, DateTimeOffset.UtcNow) { HubMove = new HubMove { Hub = Records.A, Build = Records.Build } };
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));

        Assert.Equal((VerdictKind.Deleted, 2), ((await Recovered()).Verdict.Kind, Acme.Generation));
        Assert.Null(_s.FileOf("acme"));
    }

    [Fact]
    public async Task AFileThatSaysArriving_AndNoArrivalInTheStore_StopsTheComparison()
    {
        _hub = Records.B;
        var row = new Tenant("acme", "Acme", "prod", "standard", "pool-a", TenantStates.Arriving, 2, DateTimeOffset.UtcNow) { HubMove = new HubMove { Hub = Records.A, Build = Records.Build, Stored = true } };
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));

        await Refused("written after the `arrival` is stored");
        Store(Records.Arrival());
        Assert.Equal(VerdictKind.Arriving, (await Recovered()).Verdict.Kind);
    }
}

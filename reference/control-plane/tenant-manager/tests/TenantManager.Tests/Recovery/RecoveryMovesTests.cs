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
            Records = (papers, ct) => RecoveryCommand.Records(_store, new MoveBook(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub))), new PlacementOptions { StandardCluster = "pool-a", PremiumCluster = "pool-a" })(papers, ct),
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

    /// <summary>
    /// Nobody can tell where this tenant is, for that reason. The list is signed and written all the same: this one closed, with nothing of it
    /// deleted, and the service leaves it alone; the other one open, and the service goes on with it.
    /// </summary>
    private async Task<Entry> InDoubt(params string[] why)
    {
        var list = await _s.Recover();
        var entry = Of(list);
        Assert.All(why, w => Assert.Contains(w, entry.Doubt));
        Assert.Contains("two people settle it: acme\n", list.Text);
        Assert.Equal(VerdictKind.Open, Of(list, "globex").Verdict.Kind);
        Assert.True(TenantStates.IsOfMove(Acme.State) || Acme.State is TenantStates.Suspended or TenantStates.Deleted, Acme.State);
        Assert.DoesNotContain("lifecycle: \"active\"", _s.FileOf("acme") ?? "");
        Assert.All((await _s.Compare()).Entries, e => Assert.True(e.Row is null && e.File is null && e.Undecided is null, $"{e.Id}: {e.Row} {e.File} {e.Undecided}"));
        var guard = new MoveGuard(_s.Registry, null, _store, new MoveBook(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub))));
        Assert.Contains("acme is in doubt", await guard.WhyNotAsync("acme", CancellationToken.None));
        Assert.Null(await guard.WhyNotAsync("globex", CancellationToken.None));
        return entry;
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
    };

    /// <summary>An id that left lives here again only as an arrival. A copy that knows such a life shows that records are lost: where did it go then?</summary>
    [Theory]
    [InlineData("ready/1", "active/5", "ready/1", "active/1", "acme/5/arrival is not in the store, and that generation is here")]
    [InlineData(null, "active/5", null, null, "acme/5/arrival is not in the store, and that generation is here")]
    [InlineData("ready/1", "active/1", "ready/1", "active/5", "acme/5/arrival is not in the store, and that generation is here")]
    [InlineData("ready/7", "active/7", "ready/7", "active/7", "acme/7/taken is not in the store")]
    [InlineData(null, null, "ready/3", null, "acme/3/taken is not in the store")]
    public async Task ALaterLifeWithoutAnArrival_IsInDoubt(string? row, string? file, string? list, string? cluster, string who)
    {
        _s.Tenant("acme", row, file, list: list, cluster: cluster);
        Store(Records.Arrival(9), Records.Copied(generation: 9), Records.Departure(9));
        await InDoubt(who);
    }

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
        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "");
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

    /// <summary>The list closes: it knows of a departure that the store lacks.</summary>
    [Fact]
    public async Task AListThatKnowsMoreThanTheStore_IsADoubt()
    {
        _s.Tenant("acme", null, "active/1", list: "ready/1", cluster: "active/1");
        _s.Known("acme", "departed", true);
        await InDoubt("acme/*/departure is not in the store, and it was seen that the id had left", "The generation to name is 1");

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
        await InDoubt("it was seen that the id had left");
    }

    // ---- a store that is not believed, or not there

    private async Task Refused(string why)
    {
        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Compare());
        Assert.Contains(why, refused.Message);
    }

    [Fact]
    public async Task ARecordThatIsForged_Changed_OrUnderAnotherName_IsNotBelieved()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        var right = Records.Refused();
        Store(Records.Arrival(), Records.Departure());
        foreach (var key in new[] { HubInMemory.KeyOf(Records.A), HubInMemory.KeyOf(Records.C), HubInMemory.EmergencyKey, new string('F', 40) })
        {
            _store.Files[right.Name] = WordSeal.Sign(right.Render(), key);
            await InDoubt("acme/2/refused in the store cannot be believed");
        }
        _store.Files[right.Name] = WordSeal.Sign(right.Render(), HubInMemory.KeyOf(Records.B)).Replace("closed: no", "closed: suspended");
        await InDoubt("cannot be believed");
        _store.Files[right.Name] = WordSeal.Sign(Records.Refused(3).Render(), HubInMemory.KeyOf(Records.B));
        await InDoubt("it is another record");
        _store.Files.Remove(right.Name);
        _store.Files["_ids/1"] = "not a list";
        await Refused("_ids/1 in the store cannot be believed");
        _store.Files.Remove("_ids/1");

        Store(right);
        Assert.Equal(VerdictKind.Suspended, (await Recovered()).Verdict.Kind); // the true one: it came back
    }

    [Fact]
    public async Task RecordsThatContradictEachOther_AreADoubt()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Departure(), Records.Taken(), Records.Refused());
        await InDoubt("`taken` and `refused` are both there");
        _store.Files.Remove("acme/2/refused");
        Store(Records.Taken() with { Departure = Records.Hash });
        await InDoubt("not one to the departure");
        _store.Files.Remove("acme/2/departure");
        await InDoubt("not one to the departure");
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

    public static TheoryData<string> Witnesses => ["row", "departed row", "file", "stop of the past", "list", "state on the list"];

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
            case "file": _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(closed) with { Move = "departing", OfHubs = new(Stop: 1, Arrival: new(2, Records.Key)) })); break;
            case "stop of the past": _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(closed) with { OfHubs = new(Stop: 1) })); break;
            case "list": _s.Known("acme", "departed", true); break;
            default: _s.Known("acme", "state", "departing"); break;
        }

        await Refused("say that it has: its record store is read");
    }

    /// <summary>What the row knows to be stored has to be there. An empty store, or the one of another day, is not this hub's.</summary>
    [Theory]
    [InlineData(TenantStates.Departed, "acme/2/departure is not in the store, and it was seen that the id had left")]
    [InlineData(TenantStates.Arriving, "acme/1/arrival is not in the store, and that generation was seen arriving here")]
    [InlineData(TenantStates.Refused, "acme/1/refused is not in the store, and it was seen as stored")]
    [InlineData(TenantStates.Deleted, "acme/*/departure is not in the store, and it was seen that the id had left")]
    public async Task AStoreThatLacksWhatTheRowKnows_IsADoubt(string state, string why)
    {
        _s.Tenant("acme", $"{state}/1", null);
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Build = state == TenantStates.Arriving ? Records.Build : null, Paper = "x", Stored = true, HasDeparted = true } });

        await InDoubt(why);
        Assert.Equal(state, Acme.State); // it is closed as it is, and still says what it knew
        Assert.Null(_s.FileOf("acme") is { } file && file.Contains("oldCopy") ? file : null);
    }

    /// <summary>A return that never ended, and the registry is of before it: the tenant had departed, and is departed again if the return is refused.</summary>
    [Fact]
    public async Task AReturnWithoutAnAnswer_KnowsThatTheTenantHadDeparted()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        _s.Order("acme", 1, "open");
        Store(Records.Arrival(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A));

        Assert.Equal((VerdictKind.Arriving, 3), ((await Recovered()).Verdict.Kind, Acme.Generation));

        Assert.Equal((1, Records.B, 2, null), (Acme.HubMove!.Before!.Generation, Acme.HubMove.Before.Hub, Acme.HubMove.Before.HubGeneration, Acme.HubMove.Before.PurgeAfter));
    }

    // ---- the other rows of annex H

    [Fact]
    public async Task Taken_ClosesForEver_AndTwoMayAgreeToAReturn()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival(), Records.Departure(), Records.Taken());

        var entry = await Recovered();

        Assert.Contains("closed for ever", string.Join(" ", entry.Verdict.Reasons));
        Assert.True(Acme.HubMove!.Taken);
        Assert.Equal(ResultKind.Accepted, TenantRules.AgreeToReturn(Acme, Records.B, 2, "rita").Kind);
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
        _s.Tenant("acme", null, null, cluster: file);
        if (file is not null)
        {
            _s.Push("acme", GitCliWriter.Render(new TenantSpec("acme", "prod", 2, "standard", "customer", "pool-a", "standard", Lifecycle.Suspended, "arriving", new HubFields(ArrivalChart: Records.Build))));
        }
        _s.Order("acme", 2, "open");
        Store([Records.Arrival(), Records.Copied(), .. departed ? new[] { Records.Departure(closed: ClosedMarks.Offboarding) } : []]);

        Assert.Equal((VerdictKind.Arriving, 2), ((await Recovered()).Verdict.Kind, Acme.Generation));

        Assert.Equal((TenantStates.Arriving, true, false, Records.A, Records.Build), (Acme.State, Acme.HubMove!.Stored, Acme.HubMove.Accepted, Acme.HubMove.Hub, Acme.HubMove.Build));
        Assert.Equal(departed ? ClosedMarks.Offboarding : ClosedMarks.Suspended, Acme.HubMove.Mark);
        Assert.Null(Acme.HubMove.Copied); // a `copied` changes nothing here: it is brought again
        Assert.Equal(ResultKind.Conflict, (await _s.Registry.ResumeAsync("acme", new Audit("omar", "t"), CancellationToken.None)).Kind);
        // The move is taken up: only the columns are not in the records, and the same call says them again.
        Assert.Contains("which columns", TenantRules.TakeCopied(Acme, Records.Copied(), Records.B).Reason);
        var again = TenantRules.Arrive(Acme, new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-b", Records.A, 1, Records.Build, ""), Records.B, DateTimeOffset.UtcNow);
        Assert.Equal(ResultKind.Accepted, again.Kind);
        Assert.Equal(ResultKind.Accepted, TenantRules.TakeCopied(again.OnRow!(Acme), Records.Copied(), Records.B).Kind);
        Assert.Equal(ResultKind.Accepted, TenantRules.Refuse(Acme, null, Records.B).Kind); // or ended
    }

    [Theory]
    [InlineData(null)]
    [InlineData("suspended/2")]
    public async Task AnArrivalThatWasRefused_HasEnded_WhoeverSignedIt(string? cluster)
    {
        _hub = Records.B;
        _s.Tenant("acme", null, null, cluster: cluster);
        if (cluster is not null)
        {
            _s.Push("acme", GitCliWriter.Render(new TenantSpec("acme", "prod", 2, "standard", "customer", "pool-a", "standard", Lifecycle.Suspended, "refused", new HubFields(ArrivalChart: Records.Build))));
        }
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
        Store(Records.Arrival(), Records.Copied(), Records.Departure(), Records.Taken());
        Assert.Equal((VerdictKind.Open, 2), ((await Recovered()).Verdict.Kind, Acme.Generation));

        _s.Registry.Seed(Acme with { State = TenantStates.Arriving, HubMove = new HubMove { Hub = Records.A, Build = Records.Build, Paper = Records.Arrival().Render(), Stored = true } });
        Assert.Equal(VerdictKind.Suspended, (await Recovered()).Verdict.Kind); // the row was not active: closed until a person opens it
        // Of the move only what this life keeps: the build for its first release, the files that an acceptance names, and that nobody saw it open yet.
        Assert.Equal(new HubMove { Build = Records.Build, Copied = Records.Copied().Result, CopiedStop = 1, Left = 1, Accepting = true }, Acme.HubMove);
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
        Store([.. Whole(2, Records.A, Records.B, 1), .. Whole(3, Records.B, Records.A, 2)]);
        Assert.Equal((VerdictKind.Open, 3), ((await Recovered()).Verdict.Kind, Acme.Generation));
        Assert.True(Acme.HubMove is null or { HasDeparted: false });

        Store(Records.Arrival(4), Records.Departure(4) with { Left = 3 });
        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
        await NotOnboarded();
    }

    // ---- the order of the moves is not in the numbers that other hubs gave

    /// <summary>
    /// B knew the id, gave it 3 and refused. The tenant was back here, still 1. C gave it 2 and took it. The highest
    /// number belongs to the move that was refused; the tenant is open at C.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedMoveWithAHigherNumber_DoesNotBringBackATenantThatAnotherHubTook(bool answered)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        _s.Order("acme", 1, "open");
        MoveRecord[] first = [Records.Arrival(3), Records.Departure(3), Records.Refused(3)];
        MoveRecord[] second = [Records.Arrival(2, target: Records.C), Records.Departure(2, target: Records.C), .. answered ? new[] { Records.Taken(2, target: Records.C) } : []];
        foreach (var order in Orders([.. first, .. second]))
        {
            Assert.Equal((answered ? MovedTo.Taken : MovedTo.Elsewhere, Records.C), (MoveHistory.Of("acme", order, Records.A)!.To, MoveHistory.Of("acme", order, Records.A)!.Hub));
        }
        Store([.. first, .. second]);

        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
        Assert.Equal((Records.C, 2), (Acme.HubMove!.Hub, Acme.HubMove.HubGeneration));
        await NotOnboarded();

        // The right one beside it: without the second move the same records say that the tenant is back.
        Assert.Equal(MovedTo.Back, MoveHistory.Of("acme", first, Records.A)!.To);
    }

    /// <summary>Every order of a few records, and some orders of many.</summary>
    private static IEnumerable<MoveRecord[]> Orders(MoveRecord[] records)
    {
        var random = new Random(7);
        return Enumerable.Range(0, 60).Select(_ => records.OrderBy(_ => random.Next()).ToArray()).Prepend(records).Prepend(records.Reverse().ToArray());
    }

    private static MoveRecord[] Whole(int generation, string from, string to, int left) =>
        [Records.Arrival(generation, from, to), Records.Departure(generation, from, to) with { Left = left }, Records.Taken(generation, from, to) with { Departure = (Records.Departure(generation, from, to) with { Left = left }).Digest }];

    [Fact]
    public void AReturnAfterTwoMoves_AndARingOfThreeHubs_AreReadFromTheRecordsThemselves()
    {
        // A 1, B 2, C 3, A 4, B 5. A has the records of its own moves only.
        MoveRecord[] ring = [.. Whole(2, Records.A, Records.B, 1), .. Whole(4, Records.C, Records.A, 3)];
        foreach (var order in Orders(ring))
        {
            Assert.Equal((MovedTo.Here, 4, false), (MoveHistory.Of("acme", order, Records.A)!.To, MoveHistory.Of("acme", order, Records.A)!.Here, MoveHistory.Of("acme", order, Records.A)!.HasDeparted));
        }
        foreach (var order in Orders([.. ring, .. Whole(5, Records.A, Records.B, 4)]))
        {
            Assert.Equal((MovedTo.Taken, Records.B, 4), (MoveHistory.Of("acme", order, Records.A)!.To, MoveHistory.Of("acme", order, Records.A)!.Hub, MoveHistory.Of("acme", order, Records.A)!.Here));
        }
        // B: it came at 2, left as 2 to C, and came again at 5.
        MoveRecord[] atB = [.. Whole(2, Records.A, Records.B, 1), .. Whole(3, Records.B, Records.C, 2)];
        Assert.All(Orders(atB), o => Assert.Equal(MovedTo.Taken, MoveHistory.Of("acme", o, Records.B)!.To));
        Assert.All(Orders([.. atB, .. Whole(5, Records.A, Records.B, 4)]), o => Assert.Equal((MovedTo.Here, 5), (MoveHistory.Of("acme", o, Records.B)!.To, MoveHistory.Of("acme", o, Records.B)!.Here)));
    }

    public static TheoryData<string> NoOrder => ["a return from before the departure ended there", "two departures from one life", "it left again and never came back", "it left from an arrival that nobody took"];

    /// <summary>What the records do not show is not guessed.</summary>
    [Theory]
    [MemberData(nameof(NoOrder))]
    public async Task RecordsThatDoNotShowTheirOrder_AreADoubt(string what)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        var (records, why) = what switch
        {
            // It departed to B as 7. An arrival here from C, where it was 3, cannot be the way back from there.
            "a return from before the departure ended there" => (new[] { Whole(7, Records.A, Records.B, 1), Whole(4, Records.C, Records.A, 3) }.SelectMany(m => m).ToArray(), "do not show which was later"),
            "two departures from one life" => ([Records.Arrival(2), Records.Departure(2), Records.Arrival(3, target: Records.C), Records.Departure(3, target: Records.C)], "neither gave it back"),
            "it left again and never came back" => ([.. Whole(2, Records.A, Records.B, 1), .. Whole(6, Records.A, Records.C, 5)], "no record says that it came back"),
            _ => ([Records.Arrival(4, Records.C, Records.A), .. Whole(5, Records.A, Records.B, 4)], "was never taken"),
        };
        Store(records);

        await InDoubt(why);
    }

    // ---- the marks that the records carry

    public static TheoryData<string, string, string> CarriedMarks
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var (hub, record) in new[] { (Records.A, "departure"), (Records.A, "refused"), (Records.B, "departure"), (Records.B, "taken") })
            {
                foreach (var mark in new[] { ClosedMarks.None, ClosedMarks.Suspended, ClosedMarks.Offboarding })
                {
                    data.Add(hub, record, mark);
                }
            }
            return data;
        }
    }

    /// <summary>
    /// At the source the tenant came back, at the target it was taken. The order to close that any record of the move
    /// carries is still there after a recovery: an offboarding waits for a person, and one operator does not lift it.
    /// </summary>
    [Theory]
    [MemberData(nameof(CarriedMarks))]
    public async Task TheMarkOfEachRecord_ComesBackWithTheTenant(string hub, string record, string mark)
    {
        _hub = hub;
        var here = hub == Records.A ? 1 : 2;
        _s.Tenant("acme", null, $"active/{here}", cluster: $"active/{here}");
        var departure = Records.Departure(closed: record == "departure" ? mark : ClosedMarks.None);
        var answer = (hub == Records.A ? Records.Refused() : Records.Taken()) with { Departure = departure.Digest, Closed = record == "departure" ? ClosedMarks.None : mark };
        Store(Records.Arrival(), departure, answer);

        var entry = await Recovered();

        var expected = (mark, hub) switch
        {
            (ClosedMarks.Offboarding, _) => VerdictKind.Held,
            (ClosedMarks.None, Records.B) => VerdictKind.Open, // taken without a mark: the table decides
            _ => VerdictKind.Suspended,
        };
        Assert.Equal(expected, entry.Verdict.Kind);
        Assert.Equal(mark, Acme.HubMove?.Mark ?? ClosedMarks.None);
        var resumed = await _s.Registry.ResumeAsync("acme", new Audit("omar", "t"), CancellationToken.None);
        Assert.Equal(expected == VerdictKind.Suspended ? ResultKind.Accepted : ResultKind.Conflict, resumed.Kind);
        if (mark != ClosedMarks.None)
        {
            Assert.Contains($"its `{record}` says `closed: {mark}`", string.Join(" ", entry.Verdict.Reasons));
        }
        if (mark == ClosedMarks.Offboarding)
        {
            Assert.Contains("a whole grace period counts from the confirmation", (await _s.Compare()).Text);
        }
    }

    /// <summary>The date of an offboarding that two people approved at the target, while the tenant was arriving, is kept where the row still has it.</summary>
    [Fact]
    public async Task AnOffboardingApprovedWhileArriving_KeepsItsDate()
    {
        _hub = Records.B;
        var date = new DateTimeOffset(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);
        _s.Tenant("acme", "arriving/2", "suspended/2", cluster: "suspended/2");
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Hub = Records.A, Build = Records.Build, Paper = Records.Arrival().Render(), Stored = true, Mark = ClosedMarks.Offboarding, PurgeAfter = date } });
        Store(Records.Arrival(), Records.Departure(), Records.Taken() with { Closed = ClosedMarks.Offboarding });

        Assert.Equal(VerdictKind.Held, (await Recovered()).Verdict.Kind);
        Assert.Equal((date, ClosedMarks.Offboarding), (Acme.PurgeNotBefore, Acme.HubMove!.Mark));
    }

    /// <summary>The row accepted, and the service was killed before `taken` was stored. The acceptance goes on; a refusal would delete what was accepted.</summary>
    [Fact]
    public async Task AnAcceptanceThatIsNotStoredYet_GoesOn_AndIsNeverRefused()
    {
        _hub = Records.B;
        _s.Tenant("acme", "arriving/2", null, cluster: "suspended/2");
        Store(Records.Arrival(), Records.Copied(), Records.Departure());
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Hub = Records.A, HubGeneration = 1, Build = Records.Build, Copied = Records.Copied().Result, CopiedStop = 1, Left = 1, EncryptedColumns = "", Accepted = true, Paper = Records.Taken().Render() } });

        Assert.Equal(VerdictKind.Arriving, (await Recovered()).Verdict.Kind);

        Assert.True(Acme.HubMove!.Accepted);
        Assert.Contains("only a second move", TenantRules.Refuse(Acme, null, Records.B).Reason);
        var hub = new HubInMemory(_hub, _s.Registry, _store);
        Assert.Equal(ResultKind.Accepted, (await hub.Moves.AcceptAsync("acme", new Audit("omar", "t"), CancellationToken.None)).Kind);
        Assert.Contains("acme/2/taken", _store.Files.Keys);
        Assert.Equal(TenantStates.Suspended, Acme.State); // a person opens it
    }

    // ---- a store that came back older

    /// <summary>No name shows that a record is missing. The head that the registry or the last known list saw does; a person says when it is whole again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStoreWithoutTheHeadThatOthersSaw_StopsTheComparison_UntilAPersonSaysThatItIsWhole(bool registryKnows)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        Store(Records.Arrival());
        _s.Registry.RecordStoreHead = registryKnows ? "abc" : null;
        _s.RecordStoreOfTheList = registryKnows ? null : "abc";

        await Refused($"{(registryKnows ? "this registry" : "the last known list")} saw it at abc");
        _s.NoMovesBy = "Bruno";
        await Refused("saw a record store, at abc: it is read");
        _s.NoMovesBy = null;

        _s.StoreBy = ["Bruno", "bruno "];
        await Refused("two people say so by name");
        _s.StoreBy = ["Bruno", "Carla"];
        Assert.Contains("OLDER than others knew it, and Bruno and Carla say", (await _s.Recover()).Text);
        Assert.NotEqual("abc", _s.Registry.RecordStoreHead); // a normal instance goes on from this store
        _s.RecordStoreOfTheList = null;
        Assert.DoesNotContain("OLDER", (await _s.Compare()).Text); // nothing is missing: the names say nothing
    }

    /// <summary>The way out: the signed file from the other hub. Only the right signature counts, and nothing opens.</summary>
    [Fact]
    public async Task ARecordThatWasLost_IsBroughtBack()
    {
        _s.Tenant("acme", "ready/1", null, list: "ready/1", cluster: "suspended/1");
        _s.Push("acme", RecoveryScenario.File("acme", "suspended", 1, move: "departed"));
        await InDoubt("acme/*/departure is not in the store");
        var book = new MoveBook(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub)));
        string Write(string name, string text)
        {
            var path = Path.Combine(_s.Repo.Root, name);
            File.WriteAllText(path, text);
            return path;
        }
        string Signed(MoveRecord record, string? by = null) => WordSeal.Sign(record.Render(), HubInMemory.KeyOf(by ?? record.Signer));
        var good = new[] { Records.Arrival(), Records.Copied(), Records.Departure() }.Select((r, i) => Write($"r{i}", Signed(r))).ToList();
        var output = new StringWriter();
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => RecoveryCommand.AddRecordsAsync([.. good, Write("bad", Signed(Records.Taken(), Records.A))], _store, book, output, CancellationToken.None));
        Assert.Empty(_store.Files); // all are looked at first

        await RecoveryCommand.AddRecordsAsync(good, _store, book, output, CancellationToken.None);

        Assert.Equal("OK acme/2/arrival\nOK acme/2/copied-1\nOK acme/2/departure\n", output.ToString().ReplaceLineEndings("\n"));
        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
    }

    // ---- what only a cluster knows

    /// <summary>A refused arrival leaves a namespace too. Suspended by the table, a resume would open it while the tenant lives at the other hub.</summary>
    [Fact]
    public async Task ALaterGenerationThatOnlyTheClusterKnows_WaitsForTwoPeople()
    {
        _hub = Records.B;
        _s.Tenant("acme", cluster: "suspended/2");
        await InDoubt("nobody can tell whether it came from another hub");
        _s.Order("acme", 2, "suspend"); // closing it by name does not answer that
        await InDoubt("nobody can tell");
        _s.Order("acme", 2, "no-move");
        _s.Order("acme", 2, "no-move", by: " bruno");
        await InDoubt("Bruno said so, and a second person has to");
        _s.Order("acme", 2, "no-move", by: "Carla");
        var entry = await Recovered();
        Assert.Equal((VerdictKind.Suspended, null, null), (entry.Verdict.Kind, entry.Doubt, Acme.HubMove));
        Assert.Contains("Bruno and Carla say that they asked the other hub", string.Join(" ", entry.Notes));
    }

    // ---- states that were never said

    [Fact]
    public async Task ARowThatWaitsToSayItsRecord_StaysAsItIs_Closed()
    {
        _s.Tenant("acme", "departed/1", "suspended/1", cluster: "suspended/1");
        Store(Records.Arrival());
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 1, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), HasDeparted = true, ArrivalGeneration = 2, ArrivalKey = Records.Key, EncryptedColumns = "" } });

        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);
        Assert.Contains("move: \"departing\"\n", _s.FileOf("acme")); // a file that says `departed` shows that the record was stored

        Assert.Equal((false, Records.Departure().Render(), ClosedMarks.Suspended), (Acme.HubMove!.Stored, Acme.HubMove.Paper, Acme.HubMove.Mark)); // the same call goes on
        await NotOnboarded2();
    }

    /// <summary>
    /// A refusal that the row has and no record says yet, over a shared server from before the removal: what was seen gone
    /// may be there again. Without this the refusal would be signed, and the copy would stay with nobody to name it.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)] // a return that was only prepared: the copy of the life before
    [InlineData(false, false)] // it never had a database: only the pair is looked for again
    public async Task ARefusalThatIsNotSigned_HasItsDatabaseRemovedAgain(bool arrived, bool seenGone)
    {
        _hub = Records.B;
        var before = !arrived && seenGone ? new DepartedBefore(1, Records.A, 2, "departure", 3, ClosedMarks.None, null) : null;
        var generation = before is null ? 2 : 3;
        _s.Tenant("acme", $"refused/{generation}", null);
        if (arrived)
        {
            Store(Records.Arrival());
        }
        if (before is not null)
        {
            Store(FromHere(Records.Arrival()), FromHere(Records.Departure()));
        }
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Hub = Records.A, HubGeneration = generation - 1, Paper = Records.Refused(generation).Render(), ArrivalGone = seenGone, Before = before } });

        Assert.Equal(VerdictKind.Refused, (await Recovered()).Verdict.Kind);

        var row = Acme.HubMove!;
        Assert.Equal((false, arrived || before is not null, false, arrived ? Records.Build : null), (row.Stored, row.OldCopy, row.ArrivalGone, row.Build));
        Assert.Contains("move: \"refused\"\n", _s.FileOf("acme"));
        Assert.DoesNotContain("oldCopy", _s.FileOf("acme")); // the service itself begins the removal, not a list
        Assert.Equal(row.OldCopy, GitCliWriter.Render(OutboxProcessor.SpecOf(Acme)).Contains("move: \"refused\"\noldCopy: true\n"));
        var hub = new HubInMemory(_hub, _s.Registry, _store);
        (hub.Cluster.OldCopyIsGone, hub.Cluster.ArrivalIsGone) = (false, false);
        Assert.Equal(ResultKind.Conflict, (await hub.Moves.RefuseAsync("acme", new Audit("omar", "t"), CancellationToken.None)).Kind);
        Assert.False(_store.Files.ContainsKey($"acme/{generation}/refused"));
    }

    /// <summary>The same for a return that waits to say its `arrival`: no database is made over the copy that came back with the server.</summary>
    [Fact]
    public async Task AReturnWhoseArrivalIsNotStored_LooksForItsOldCopyAgain()
    {
        _hub = Records.B;
        _s.Tenant("acme", "arriving/3", null);
        Store(FromHere(Records.Arrival()), FromHere(Records.Departure()));
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Hub = Records.A, HubGeneration = 2, Build = Records.Build, EncryptedColumns = "", Paper = Records.Arrival(3).Render(), Before = new DepartedBefore(1, Records.A, 2, "departure", 3, ClosedMarks.None, null) } });

        Assert.Equal(VerdictKind.Arriving, (await Recovered()).Verdict.Kind);
        Assert.Equal((true, null), (Acme.HubMove!.OldCopy, Acme.HubMove.Paper));
        Assert.EndsWith("move: \"prepared\"\n", _s.FileOf("acme"));
        Assert.EndsWith("move: \"prepared\"\noldCopy: true\nstop: 3\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Acme))); // the service itself begins the removal, not a list
        var hub = new HubInMemory(_hub, _s.Registry, _store);
        hub.Cluster.OldCopyIsGone = false;
        Assert.Contains("not gone", (await hub.Moves.SayArrivalAsync("acme", null, new Audit("omar", "t"), CancellationToken.None)).Reason);
        Assert.False(_store.Files.ContainsKey("acme/3/arrival"));
    }

    /// <summary>The records of a move from this hub (B) to A, which came before the one that is tested.</summary>
    private static MoveRecord FromHere(MoveRecord record) => record with { Source = Records.B, Target = Records.A };

    /// <summary>"A row that says departing, without its record: closed." Not one of a move any more: the next stop has a number of its own.</summary>
    [Fact]
    public async Task ADepartingRow_IsSuspended()
    {
        _s.Tenant("acme", "departing/1", "suspended/1", cluster: "suspended/1");
        _s.Registry.Seed(Acme with { HubMove = new HubMove { Stop = 4, ArrivalGeneration = 2 } });
        await InDoubt("the tenant was seen stopped for it");
        Store(Records.Arrival());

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
        var row = new Tenant("acme", "Acme", "prod", "standard", "pool-a", word == "prepared" ? TenantStates.Arriving : TenantStates.Refused, 2, DateTimeOffset.UtcNow) { HubMove = new HubMove { Hub = Records.A, Build = word == "prepared" ? Records.Build : null } };
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));

        if (word == "refused")
        {
            // Its `refused` may be at the other hub, or on its way. Two people look.
            await InDoubt("acme/2/refused is not in the store");
            _s.Order("acme", 2, "no-move");
            _s.Order("acme", 2, "no-move", by: "Carla");
        }
        Assert.Equal((VerdictKind.Deleted, 2), ((await Recovered()).Verdict.Kind, Acme.Generation));
        Assert.Null(_s.FileOf("acme"));
    }

    [Fact]
    public async Task AFileThatSaysArriving_AndNoArrivalInTheStore_IsADoubt()
    {
        _hub = Records.B;
        var row = new Tenant("acme", "Acme", "prod", "standard", "pool-a", TenantStates.Arriving, 2, DateTimeOffset.UtcNow) { HubMove = new HubMove { Hub = Records.A, Build = Records.Build, Stored = true } };
        _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));

        await InDoubt("acme/2/arrival is not in the store, and that generation was seen arriving here");
        Store(Records.Arrival());
        Assert.Equal(VerdictKind.Arriving, (await Recovered()).Verdict.Kind);
    }

    // ---- the logins of the releases (ADR 0014, S2 and S3)

    private static LoginList L(params string[] entries) => [.. entries];

    /// <summary>A departed tenant whose copy is here: its logins are named by its closed file, with the one that only the cluster knows.</summary>
    [Fact]
    public async Task ADepartedTenant_KeepsTheLoginsOfItsCopy()
    {
        _s.Tenant("acme", "ready/1", cluster: "suspended/1");
        _s.Registry.Seed(Acme with { Logins = L("1.7") });
        _s.Login("acme", "1.7");
        _s.Login("acme", "1.8");
        Store(Records.Arrival(), Records.Copied(), Records.Departure());

        Assert.Equal(VerdictKind.Departed, (await Recovered()).Verdict.Kind);

        Assert.Equal((L("1.7"), L("1.8")), (Acme.Logins, Acme.LoginsLeave));
        Assert.Contains("move: \"departed\"\nlogins: [\"1.7\"]\nloginsLeave: [\"1.8\"]\nloginsRequest: ", _s.FileOf("acme"));
    }

    /// <summary>
    /// A return whose `arrival` is not stored: the old copy goes with its own logins, one of which only the cluster knows. The list that the
    /// arrival brought stays in the row. The registry is of then, or it is from before the return, and only the records know of that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReturn_KeepsTheLoginsOfBothLives(bool rowIsOfNow)
    {
        if (rowIsOfNow)
        {
            _hub = Records.B;
            Store(FromHere(Records.Arrival()), FromHere(Records.Departure()));
            _s.Tenant("acme", "arriving/3", cluster: "suspended/1");
            _s.Registry.Seed(Acme with
            {
                Logins = L("1.8", "1.7"),
                HubMove = new HubMove { Hub = Records.A, HubGeneration = 2, Build = Records.Build, EncryptedColumns = "", Paper = Records.Arrival(3).Render(), OldCopy = true, Before = new DepartedBefore(1, Records.A, 2, "departure", 3, ClosedMarks.None, null) { Logins = L("1.5") } },
            });
        }
        else
        {
            _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
            _s.Registry.Seed(Acme with { Logins = L("1.5") });
            Store(Records.Arrival(), Records.Departure(), Records.Taken(), Records.Arrival(3, Records.B, Records.A));
        }
        _s.Login("acme", "1.5");
        _s.Login("acme", "1.4");

        var entry = await Recovered();

        Assert.Equal((VerdictKind.Arriving, 3), (entry.Verdict.Kind, entry.Verdict.Generation));
        Assert.Equal(L("1.5"), Acme.HubMove!.Before!.Logins);
        Assert.Equal(LoginsRequests.OfIncident(_s.Incident, "acme", L("1.5"), Acme.HubMove.Before.LoginsLeave), Acme.HubMove.Before.LoginsRequest);
        Assert.Equal(LoginsRequests.OfIncident(_s.Incident, "acme", Acme.Logins!, Acme.LoginsLeave), Acme.LoginsRequest);
        var spec = OutboxProcessor.SpecOf(Acme);
        if (rowIsOfNow)
        {
            Assert.Equal(L("1.8", "1.7"), Acme.Logins);
            Assert.Equal((TenantRules.Prepared, L("1.5"), L("1.4")), (spec.Move!, spec.Logins, spec.LoginsLeave));
            Assert.DoesNotContain("logins", _s.FileOf("acme")); // the service itself begins the removal, not a list, and so nothing of that copy is in the file yet
        }
        else
        {
            // Its `arrival` is stored, so the copy of before was seen gone once. What the cluster has is named all the same.
            Assert.Equal((TenantStates.Arriving, L("owner"), L("1.5", "1.4")), (spec.Move!, spec.Logins, spec.LoginsLeave));
        }
    }

    private string RequestIn(string file) => TenantFile.Parse("tenants/acme.yaml", file).LoginsRequest ?? "none";

    /// <summary>
    /// In doubt the file that is there changes in nothing else. But it closes no login that it does not name, so the one that lives is named. Its lists
    /// have a value then, whether they had one or not, and the one of the row: a file that is made of lines keeps none by itself.
    /// </summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("1.7", "0a0a0a0a")]
    [InlineData("1.7", null)]
    [InlineData("1.8", "0a0a0a0a")]
    public async Task ATenantInDoubt_IsClosed_WithEveryLoginThatLives(string? named, string? request)
    {
        _s.Tenant("acme", "ready/1", "active/5", list: "ready/1", cluster: "active/1");
        if (named is not null)
        {
            _s.Push("acme", RecoveryScenario.File("acme", "active", 5) + $"logins: [\"{named}\"]\n" + (request is null ? "" : $"loginsRequest: \"{request}\"\n"));
        }
        _s.Login("acme", "1.8");
        Store(Records.Arrival(9), Records.Copied(generation: 9), Records.Departure(9));

        await InDoubt("acme/5/arrival is not in the store");

        LoginList stay = L(named ?? "owner"), leave = named == "1.8" ? [] : L("1.8");
        var file = _s.FileOf("acme")!;
        Assert.Contains("lifecycle: \"suspended\"\n", file);
        Assert.Contains($"logins: {stay.InFile}\n{(leave.Count > 0 ? $"loginsLeave: {leave.InFile}\n" : "")}loginsRequest: ", file);
        Assert.Equal((stay, leave), (Acme.Logins, Acme.LoginsLeave));
        Assert.Equal((LoginsRequests.OfIncident(_s.Incident, "acme", stay, leave), Acme.LoginsRequest), (RequestIn(file), RequestIn(file)));
    }
}

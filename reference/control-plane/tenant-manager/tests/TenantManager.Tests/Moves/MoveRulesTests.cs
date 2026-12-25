using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;

namespace TenantManager.Tests.Moves;

/// <summary>
/// N3: the rules of a move, without service, store or signature. One test for each row of the design's table
/// "Who enforces what", as far as a rule of the service says it, and every order in every state.
/// </summary>
public sealed class MoveRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    private static readonly (string, string)[] NoEvents = [];
    private static readonly ArrivalPlan Plan = new("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-b", Records.A, 1, Records.Build, "public.orders.card");

    private static Tenant Ready(int generation = 1) => new("acme", "Acme test", "prod", "standard", "pool-a", TenantStates.Ready, generation, Now);

    private static Tenant Do(Tenant? row, Decision decision)
    {
        Assert.True(decision.Kind == ResultKind.Accepted, decision.Reason);
        return decision.NewRow ?? TenantRules.Apply(row!, decision, null, Now);
    }

    private static string Refused(Decision decision)
    {
        Assert.Equal(ResultKind.Conflict, decision.Kind);
        return decision.Reason!;
    }

    /// <summary>The Job at the source of one stop. It gives a line only when it saw everything closed; that is the Job's own test.</summary>
    private static MoveJob OutJob(int stop = 1, int generation = 1, string data = "data", string mode = MoveJobModes.Out, bool succeeded = true, string tenant = "acme") =>
        new($"move-{tenant}--{mode}-{stop}", tenant, generation, mode, stop, succeeded, new(Line: Records.Line(data, mode == MoveJobModes.Rehearsal ? null : stop, generation, tenant)));

    private static MoveJob InJob(int generation = 2, string data = "data", bool? open = true, string mode = MoveJobModes.In, string? source = null, int? stop = 1) =>
        new($"move-acme--{mode}-{generation}", "acme", generation, mode, stop, true, new(Source: source ?? Records.Copied().Result, Lists: Records.ListsOf(data), FieldsOpen: open, Erasures: Records.Erased));

    private static MoveJob PairJob(int generation = 2, string? key = null) => new("move-acme--pair", "acme", generation, MoveJobModes.Pair, null, true, new(PublicKey: key ?? Records.Key));

    private static Decision Stop(Tenant? row, IReadOnlyList<(string, string)> events, int atLeast = 1) =>
        TenantRules.StopForMove(row, events, Records.Arrival((row?.Generation ?? 1) + 1), "public.orders.card", Records.A, atLeast);

    private static Decision Rehearse(Tenant? row, int atLeast = 1) => TenantRules.StartRehearsal(row, Records.Arrival((row?.Generation ?? 1) + 1), "public.orders.card", Records.A, atLeast);

    /// <summary>The acceptance names the load that it accepts, and for a tenant accepted while closed it runs much later.</summary>
    [Fact]
    public void TheFilesOfTheArrival_StayInTheFile_ForTheLifeOfThatGeneration()
    {
        static HubFields Of(Tenant row) => OutboxProcessor.SpecOf(row).OfHubs!;
        var open = Stored(Accepted());
        var files = Of(open).Copied;
        Assert.NotNull(files);
        var ready = open.MoveTo(TenantStates.Ready, null, Now);
        var stopped = Do(ready, Stop(ready, NoEvents));
        foreach (var row in new[] { ready, Do(ready, TenantRules.Suspend(ready)), stopped, Do(stopped, TenantRules.CallOffMove(stopped)) })
        {
            Assert.Equal((files, Records.Build), (Of(row).Copied, Of(row).ArrivalChart));
            GitCliWriter.Render(OutboxProcessor.SpecOf(row));
        }
        Assert.Null(Of(RefusedRow()).Copied);
    }

    /// <summary>A row that a later version wrote is read. No write of this one drops what it cannot read.</summary>
    [Fact]
    public void AFieldOfALaterVersion_IsReadOver_AndNeverDropped()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new HubMove { Stop = 4, Mark = ClosedMarks.Suspended, Before = new DepartedBefore(1, Records.B, 2, "x", 1, ClosedMarks.None, null) }))!.AsObject();
        json["LaterField"] = 7;
        json["Before"]!["Other"] = "y";
        var read = System.Text.Json.JsonSerializer.Deserialize<HubMove>(json.ToJsonString())!;
        Assert.Equal((4, ClosedMarks.Suspended), (read.Stop, read.Mark));
        Assert.Null(HubMove.WouldDrop(read, read with { Stop = 5 }));
        Assert.Contains("LaterField\":7", System.Text.Json.JsonSerializer.Serialize(read with { Stop = 5 }));
        Assert.Null(HubMove.WouldDrop(read with { Before = null }, (read with { Before = null }).Rest())); // an order to close is taken after a rollback too
        Assert.Contains("drop them: Before.Other", HubMove.WouldDrop(read, read.Rest()));
        Assert.Contains("drop them: Before.Other, LaterField", HubMove.WouldDrop(read, new HubMove()));
        Assert.Contains("Before.Other", HubMove.WouldDrop(read, read with { Before = null }));
        Assert.NotNull(HubMove.WouldDrop(read, null));
        Assert.Null(HubMove.WouldDrop(new HubMove { Stop = 1 }, null));
    }

    /// <summary>Settings alone do not give a hub the right to onboard: the full list of the former hub does.</summary>
    [Fact]
    public void AfterAPair_NobodyOnboards_BeforeTheListOfTheFormerHubIsHere()
    {
        string? Why(string id, params IdList[] lists) => TenantRules.WhyNotOnboard(null, id, lists, Records.B, Records.B, [Records.A]);
        Assert.Contains("the full list of the ids of site-a is not here", Why("new"));
        var its = new IdList(1, Records.A, Records.B, ["acme"]);
        Assert.Null(Why("new", its));
        Assert.Contains("on the list of site-a", Why("acme", its));
        Assert.Contains("gives it back", Why("new", its, new IdList(2, Records.B, Records.A, ["acme", "globex"])));
    }

    [Fact]
    public void AnArrivalThatWasOnlyPrepared_IsRefusedWithoutAChart()
    {
        var prepared = Do(null, TenantRules.Arrive(null, Plan, Records.B, Now));
        Assert.Null(OutboxProcessor.SpecOf(Do(prepared, TenantRules.Refuse(prepared, null, Records.B))).OfHubs);
        Assert.Equal(Records.Build, OutboxProcessor.SpecOf(RefusedRow()).OfHubs!.ArrivalChart);
    }

    /// <summary>A Job that refuses says why. The answer shows it, and whatever else stands there does not count.</summary>
    [Fact]
    public void AJobThatRefused_IsNoResult_AndItsReasonIsShown()
    {
        MoveJob No(MoveJob job, bool succeeded) => job with { Succeeded = succeeded, Result = job.Result! with { Refused = "2 sessions left" } };
        foreach (var succeeded in new[] { true, false })
        {
            Assert.EndsWith("has succeeded for stop 1 of generation 1. Refused by move-acme--out-1: 2 sessions left", Say(Departing(), MadeIn.Stop(1), jobs: [No(OutJob(), succeeded)]).Refused!.Reason);
            Assert.EndsWith(": 2 sessions left", Refused(Accept(WithFiles(), jobs: [No(InJob(), succeeded)])));
            Assert.EndsWith(": 2 sessions left", Refused(TenantRules.GiveArrivalKey(Do(null, TenantRules.Arrive(null, Plan, Records.B, Now)), [No(PairJob(2), succeeded)], null, Records.B)));
        }
        Do(WithFiles(), Accept(WithFiles(), jobs: [No(InJob(), false), InJob()])); // a later one that succeeded counts
    }

    // ---- the rows of a move that goes well, each made by the rules themselves

    private static Tenant Departing(string mark = ClosedMarks.None)
    {
        var row = Do(Ready(), Stop(Ready(), NoEvents));
        return mark == ClosedMarks.None ? row : Do(row, TenantRules.Suspend(row));
    }

    private static Decision Depart(Tenant row, MoveRecord? arrival = null, MoveJob[]? jobs = null, MoveRecord? copied = null, (string, string)[]? events = null) =>
        TenantRules.Depart(row, events ?? NoEvents, arrival ?? Records.Arrival(), copied ?? Records.Copied(), jobs ?? [OutJob()], Records.Build, Records.A);

    private static Tenant Departed(string mark = ClosedMarks.None) => Do(Departing(mark), Depart(Departing(mark)));

    private static MoveRecord DepartureOf(Tenant departed) => MoveRecord.Parse(departed.HubMove!.Paper!);

    private static Tenant DepartedAndTaken()
    {
        var row = Departed();
        return Do(row, TenantRules.TakenArrived(row, Records.Taken() with { Departure = DepartureOf(row).Digest }, null, Records.A));
    }

    private static Tenant Prepared() => Do(null, TenantRules.Arrive(null, Plan, Records.B, Now));

    private static Tenant Stored(Tenant row) => Do(row, TenantRules.RecordStored(row, row.HubMove!.Paper!, Now));

    private static Tenant Arriving()
    {
        var row = Prepared();
        return Stored(Do(row, TenantRules.GiveArrivalKey(row, [PairJob()], null, Records.B)));
    }

    private static Tenant WithFiles(Tenant? arriving = null, MoveRecord? copied = null) => Do(arriving ?? Arriving(), TenantRules.TakeCopied(arriving ?? Arriving(), copied ?? Records.Copied(), Records.B));

    private static Decision Accept(Tenant row, MoveRecord? departure = null, MoveRecord? refusal = null, MoveJob[]? jobs = null, MoveJob[]? erasures = null) =>
        TenantRules.Accept(row, departure ?? DepartureOf(Departed()), refusal, [.. jobs ?? [InJob()], .. erasures ?? [Listed(), Listed(Records.Copied(2).Result)]], Records.B);

    private static MoveJob Listed(string? source = null, bool? added = true, int generation = 2, string? erased = "", int? stop = null) =>
        new("move-acme--erasures-1", "acme", generation, MoveJobModes.Erasures, stop ?? (source == Records.Copied(2).Result ? 2 : 1), true, new(Source: source ?? Records.Copied().Result, Erasures: erased is "" ? Records.Erased : erased, ErasuresAdded: added));

    private static Tenant Accepted(Tenant? arriving = null) => Do(WithFiles(arriving), Accept(WithFiles(arriving)));

    private static Tenant RefusedRow() => Do(Arriving(), TenantRules.Refuse(Arriving(), null, Records.B));

    [Fact]
    public void TheWholeWay()
    {
        var source = Departed();
        Assert.Equal((TenantStates.Departed, 1, 2, Records.B), (source.State, source.Generation, source.HubMove!.HubGeneration, source.HubMove.Hub));
        var departure = DepartureOf(source);
        Assert.Equal((1, Records.Build, Records.ListsOf()), (departure.Left, departure.Build, departure.Lists));
        Assert.Equal((Records.Copied().Result, "standard", "customer", "standard"), (departure.Result, departure.Tier, departure.Class, departure.Ring));

        var accepted = Accepted();
        Assert.Equal(TenantStates.Arriving, accepted.State); // until `taken` is stored
        var open = Stored(accepted);
        Assert.Equal((TenantStates.Provisioning, 2, Records.Build), (open.State, open.Generation, open.HubMove!.Build));
        Assert.Equal(departure.Digest, MoveRecord.Parse(accepted.HubMove!.Paper!).Departure);
    }

    // ---- "A departure is signed only for a tenant that is stopped, with lists made in this stop; never while it is being offboarded, or marked data gone"

    [Fact]
    public void Departure_OnlyOfAStoppedTenant()
    {
        foreach (var row in new[] { Ready(), Ready() with { State = TenantStates.Suspended }, Departed(), Arriving(), RefusedRow(), Ready() with { State = TenantStates.Deleted } })
        {
            Refused(Depart(row));
        }
        Assert.Equal(ResultKind.NotFound, TenantRules.Depart(null, NoEvents, Records.Arrival(), Records.Copied(), [OutJob()], Records.Build, Records.A).Kind);
        Do(Departing(), Depart(Departing()));
    }

    [Fact]
    public void Departure_OnlyWithTheListsOfThisStop()
    {
        var called = Do(Departing(), TenantRules.CallOffMove(Departing())) with { State = TenantStates.Ready };
        var again = Do(called, Stop(called, NoEvents));
        Assert.Equal(2, again.HubMove!.Stop);

        Assert.Contains("no Job", Refused(Depart(again, jobs: [OutJob(stop: 1)]))); // a resume threw them away
        Assert.Contains("is of stop 1", Refused(Depart(again, jobs: [OutJob(stop: 2)]))); // and the `copied` of that stop with them
        Do(again, Depart(again, jobs: [OutJob(stop: 1, data: "older"), OutJob(stop: 2)], copied: Records.Copied(2)));
        foreach (var other in new[] { OutJob(generation: 2), OutJob(tenant: "acme-move"), OutJob(succeeded: false), OutJob(mode: MoveJobModes.Rehearsal), OutJob(mode: MoveJobModes.In), OutJob() with { Number = null }, OutJob() with { Mode = null } })
        {
            Assert.Contains("no Job", Refused(Depart(Departing(), jobs: [other])));
        }
        Assert.Contains("no Job", Refused(Depart(Departing(), jobs: [])));
        Assert.Contains("different results", Refused(Depart(Departing(), jobs: [OutJob(), OutJob(data: "other")])));
    }

    /// <summary>The Job fails while a Pod or a session is left, and then there is no line. A line that cannot be read, or that is of something else than its label, is none.</summary>
    [Fact]
    public void Lists_CountOnly_FromAWholeLineOfThisStop()
    {
        Assert.Contains("cannot be read", Refused(Depart(Departing(), jobs: [OutJob() with { Result = null }])));
        Assert.Contains("cannot be read", Refused(Depart(Departing(), jobs: [OutJob() with { Result = new(Line: "OK") }])));
        foreach (var line in new[] { Records.Line(stop: 2), Records.Line(stop: null), Records.Line(generation: 2), Records.Line(tenant: "globex") })
        {
            Assert.Contains("something else", Refused(Depart(Departing(), jobs: [OutJob() with { Result = new(Line: line) }])));
        }
    }

    // ---- `copied`: which files the target may open. It gives no right

    private static (MoveRecord? Record, Decision? Refused) Say(Tenant? row, MadeIn madeIn, MoveJob[]? jobs = null, MoveRecord? arrival = null) =>
        TenantRules.CopiedOf(row, madeIn, arrival ?? Records.Arrival(), jobs ?? [OutJob()], Records.A);

    [Fact]
    public void Copied_OfAStop_OnlyOfThisStop_AndWithItsJob()
    {
        Assert.Equal(Records.Copied(), Say(Departing(), MadeIn.Stop(1)).Record);
        Assert.Equal(ClosedMarks.Suspended, Say(Departing(ClosedMarks.Suspended), MadeIn.Stop(1)).Record!.Closed);

        var again = Do(Ready() with { HubMove = new HubMove { Stop = 1 } }, Stop(Ready() with { HubMove = new HubMove { Stop = 1 } }, NoEvents));
        Assert.Contains("not in stop 1", Refused(Say(again, MadeIn.Stop(1)).Refused!)); // a new stop made it worthless
        Assert.Contains("no Job", Refused(Say(again, MadeIn.Stop(2)).Refused!));
        Assert.Equal(2, Say(again, MadeIn.Stop(2), [OutJob(), OutJob(2)]).Record!.MadeIn!.Number);
        foreach (var row in new[] { Ready(), Ready() with { HubMove = new HubMove { Stop = 1 } }, Departed(), Arriving(), RefusedRow() })
        {
            Refused(Say(row, MadeIn.Stop(1)).Refused!); // called off, or gone
        }
        Assert.Contains("no Job", Refused(Say(Departing(), MadeIn.Stop(1), [OutJob(mode: MoveJobModes.Rehearsal)]).Refused!)); // of a rehearsal, at a stop
        Assert.Contains("something else", Refused(Say(Departing(), MadeIn.Stop(1), [OutJob() with { Result = new(Line: Records.Line(stop: null)) }]).Refused!));
        Assert.Contains("rehearsed with a tenant that is ready", Refused(Say(Departing(), MadeIn.RehearsalRun(1), [OutJob(mode: MoveJobModes.Rehearsal)]).Refused!));
        Refused(TenantRules.CopiedOf(Departing(), MadeIn.Stop(1), null, [OutJob()], Records.A).Refused!);
        Refused(Say(Departing(), MadeIn.Stop(1), arrival: Records.Arrival(source: Records.C)).Refused!);
        Refused(Say(Departing() with { Generation = 2 }, MadeIn.Stop(1), [OutJob(generation: 2)]).Refused!);
        Refused(Say(Departing() with { DataGone = TenantData.Unknown }, MadeIn.Stop(1)).Refused!);
        Assert.Equal(ResultKind.NotFound, Say(null, MadeIn.Stop(1)).Refused!.Kind);
    }

    [Fact]
    public void Copied_OfARehearsal_WhileTheTenantWorks_AndCountedApart()
    {
        var row = Do(Ready(), Rehearse(Ready()));
        Assert.Equal((TenantStates.Ready, 0, 1), (row.State, row.HubMove!.Stop, row.HubMove.Rehearsal));
        MoveJob[] jobs = [OutJob(mode: MoveJobModes.Rehearsal)];
        Assert.Equal(Records.CopiedInRehearsal(), Say(row, MadeIn.RehearsalRun(1), jobs).Record);
        Refused(Say(row, MadeIn.RehearsalRun(2), jobs).Refused!);
        Refused(Say(Ready(), MadeIn.RehearsalRun(1), jobs).Refused!); // none runs
        Assert.Contains("no Job", Refused(Say(row, MadeIn.RehearsalRun(1), [OutJob()]).Refused!)); // the result of a stop, for a rehearsal
        Assert.Contains("something else", Refused(Say(row, MadeIn.RehearsalRun(1), [jobs[0] with { Result = new(Line: Records.Line()) }]).Refused!));
        Assert.Contains("not in stop", Refused(Say(row, MadeIn.Stop(1), jobs).Refused!));

        var second = Do(row, Rehearse(row));
        Refused(Say(second, MadeIn.RehearsalRun(1), jobs).Refused!);
        Assert.Equal((1, 2, false), (Do(second, Stop(second, NoEvents)).HubMove! is var stopped ? (stopped.Stop, stopped.Rehearsal, stopped.Rehearsing) : default));
        Refused(TenantRules.EndRehearsal(Ready()));
        Assert.False(Do(row, TenantRules.EndRehearsal(row)).HubMove!.Rehearsing);

        foreach (var other in new[] { Ready() with { State = TenantStates.Suspended }, Ready() with { DataGone = TenantData.Gone }, Departing(), Departed(), Arriving(), RefusedRow(), Ready() with { State = TenantStates.Provisioning } })
        {
            Refused(Rehearse(other));
        }
    }

    [Fact]
    public void Copied_AtTheTarget_ForThisArrival_TheHighestStop_AndNothingOpens()
    {
        var row = WithFiles();
        Assert.Equal((TenantStates.Arriving, Records.Copied().Result, 1, 1), (row.State, row.HubMove!.Copied, row.HubMove.CopiedStop, row.HubMove.Left));
        Assert.Equal("arriving", OutboxProcessor.SpecOf(row).Move);
        foreach (var other in new[]
        {
            Records.Copied(source: Records.C), Records.Copied(target: Records.C), Records.Copied(generation: 3), Records.Copied() with { Tenant = "acme-move" }, Records.Copied() with { Env = "test" },
            Records.Departure(), Records.Copied() with { Result = null }, Records.Copied() with { MadeIn = null }, Records.Copied() with { Left = null },
        })
        {
            Refused(TenantRules.TakeCopied(Arriving(), other, Records.B));
        }
        foreach (var other in new[] { Prepared(), Accepted(), RefusedRow(), Ready(2), Departed(), Stored(Accepted()) })
        {
            Refused(TenantRules.TakeCopied(other, Records.Copied(), Records.B));
        }
        var later = WithFiles(row, Records.Copied(3, "later"));
        Assert.Equal((Records.Copied(3, "later").Result, 3), (later.HubMove!.Copied, later.HubMove.CopiedStop));
        Assert.Contains("not later", Refused(TenantRules.TakeCopied(later, Records.Copied(2), Records.B)));
        Assert.Contains("not later", Refused(TenantRules.TakeCopied(row, Records.Copied(1, "other"), Records.B)));
        Assert.Contains("generation 1", Refused(TenantRules.TakeCopied(row, Records.Copied(4) with { Left = 9 }, Records.B)));
    }

    [Fact]
    public void Copied_OfARehearsal_HasAPlaceOfItsOwn_AndNeverServesTheAcceptance()
    {
        var row = WithFiles(copied: Records.CopiedInRehearsal(5));
        Assert.Equal((null, Records.CopiedInRehearsal().Result, 5), (row.HubMove!.Copied, row.HubMove.RehearsalCopied, row.HubMove.RehearsalRun));
        var rehearsed = DepartureOf(Departed()) with { Result = Records.CopiedInRehearsal().Result };
        Assert.Contains("no `copied` of a stop", Refused(Accept(row, rehearsed, jobs: [InJob(source: rehearsed.Result)])));
        var both = WithFiles(row);
        Assert.Equal((1, 5), (both.HubMove!.CopiedStop, both.HubMove.RehearsalRun));
        Assert.Contains("names other files", Refused(Accept(both, rehearsed, jobs: [InJob(source: rehearsed.Result)])));
        Do(both, Accept(both));
        Refused(TenantRules.TakeCopied(both, Records.CopiedInRehearsal(4), Records.B));
        Assert.Contains("is of rehearsal 1", Refused(Depart(Departing(), copied: Records.CopiedInRehearsal())));
    }

    [Fact]
    public void Departure_OnlyWithTheCopiedOfThisStop()
    {
        Assert.Contains("no `copied`", Refused(TenantRules.Depart(Departing(), NoEvents, Records.Arrival(), null, [OutJob()], Records.Build, Records.A)));
        foreach (var other in new[]
        {
            Records.Copied(2), Records.Copied(data: "other"), Records.Copied(left: 2) with { Generation = 2 }, Records.Copied(generation: 3), Records.Copied(target: Records.C),
            Records.Copied(source: Records.C), Records.Copied() with { Tenant = "acme-move" }, Records.Departure(),
        })
        {
            Refused(Depart(Departing(), copied: other));
        }
    }

    [Fact]
    public void Departure_NotOfATenantThatIsBeingOffboarded_OrWhoseDataIsGone()
    {
        Refused(Depart(Departing() with { HubMove = Departing().HubMove! with { Mark = ClosedMarks.Offboarding } }));
        Refused(Depart(Departing() with { PurgeAfter = Now }));
        foreach (var data in new[] { TenantData.Gone, TenantData.Unknown })
        {
            Refused(Depart(Departing() with { DataGone = data }));
            Refused(Stop(Ready() with { State = TenantStates.Suspended, DataGone = data }, [(EventKinds.Suspended, "omar")]));
        }
    }

    [Fact]
    public void Stop_FromReadyOrASuspensionByAnOperator_AndFromNothingElse()
    {
        var suspended = Ready() with { State = TenantStates.Suspended };
        (string, string)[] byOperator = [(EventKinds.Suspended, "omar")];
        Assert.Equal(ClosedMarks.Suspended, Do(suspended, Stop(suspended, byOperator)).HubMove!.Mark);
        Refused(Stop(suspended, [(EventKinds.OffboardingApproved, "rita")]));
        Refused(Stop(suspended with { PurgeAfter = Now }, byOperator));
        Refused(Stop(suspended with { HeldPurge = new(1, Now, "x") }, byOperator));
        Refused(Stop(suspended with { MovePhase = MovePhases.Retire }, byOperator));
        foreach (var state in new[] { TenantStates.Provisioning, TenantStates.Failed, TenantStates.Migrating, TenantStates.Deleting, TenantStates.Deleted })
        {
            Refused(Stop(Ready() with { State = state }, NoEvents));
        }
        foreach (var row in new[] { Departing(), Departed(), Arriving(), RefusedRow() })
        {
            Refused(Stop(row, NoEvents));
        }
        Assert.Equal(ResultKind.NotFound, Stop(null, NoEvents).Kind);
    }

    // ---- what a rule of this hub knows and no record carries

    /// <summary>At this hub the person who recorded a restore does not open the tenant. The target would not know who that is.</summary>
    [Fact]
    public void ATenantWhoseRestoreNobodyElseConfirmed_DoesNotMove()
    {
        var row = Ready() with { State = TenantStates.Suspended };
        (string, string)[] restored = [(EventKinds.DataRestored, "rita"), (EventKinds.PurgeWithdrawn, "ada")];
        var why = Refused(Stop(row, restored));
        Assert.Contains("rita recorded a restore", why);
        Assert.Contains("another person resumes it here first", why);
        Refused(Stop(row, [(EventKinds.Suspended, "omar"), (EventKinds.Resumed, "omar"), .. restored])); // not seen ready again: rita is still kept from opening it here

        Do(Ready(), Stop(Ready(), [(EventKinds.Ready, "tenant-manager"), (EventKinds.Resumed, "omar"), .. restored]));
        Do(row, Stop(row, [(EventKinds.Suspended, "omar"), (EventKinds.Ready, "tenant-manager"), (EventKinds.Resumed, "omar"), .. restored]));
    }

    [Fact]
    public void AnOpenRequestOfOnePerson_IsAnsweredBeforeTheTenantLeaves()
    {
        (string, string)[] asked = [(EventKinds.OffboardingRequested, "rita")];
        Assert.Contains("rita asked to offboard", Refused(Stop(Ready(), asked)));
        Assert.Contains("rita asked to offboard", Refused(Depart(Departing(), events: asked)));
        Assert.Equal(EventKinds.OffboardingRequestWithdrawn, TenantRules.WithdrawOffboardingRequest(Ready(), asked).EventKind);
        Refused(TenantRules.WithdrawOffboardingRequest(Ready(), NoEvents));

        (string, string)[] withdrawn = [(EventKinds.OffboardingRequestWithdrawn, "ada"), .. asked];
        Assert.Null(TenantRules.OpenRequestSubject(Ready(), withdrawn));
        Do(Ready(), Stop(Ready(), withdrawn));
        Do(Departing(), Depart(Departing(), events: withdrawn));
    }

    // ---- "A resume, or a call-off, throws the lists away. After the signature only `refused` brings the tenant back"

    [Fact]
    public void AfterTheSignature_OnlyTheRefusalOfThisMove_BringsTheTenantBack()
    {
        var row = Departed();
        var refusal = Records.Refused();
        Refused(TenantRules.CallOffMove(row));
        Assert.Contains("only a refusal", Refused(TenantRules.Resume(row, NoEvents, "omar")));
        Refused(TenantRules.TakeBack(row, null, null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, Records.Taken(), null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, Records.Refused(target: Records.C), null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, Records.Refused(source: Records.C), null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, Records.Refused(generation: 3), null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, refusal with { Env = "test" }, null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, refusal with { Tenant = "acme-move" }, null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, refusal with { Departure = Records.Hash }, null, Records.A, Now));
        Refused(TenantRules.TakeBack(row, refusal, Records.Taken(), Records.A, Now)); // both answers: closed, and asked about
        Refused(TenantRules.TakeBack(DepartedAndTaken(), refusal, null, Records.A, Now));
        foreach (var other in new[] { Ready(), Departing(), Arriving(), RefusedRow() })
        {
            Refused(TenantRules.TakeBack(other, refusal, null, Records.A, Now));
        }

        foreach (var right in new[] { refusal, refusal with { Departure = DepartureOf(row).Digest }, Records.Emergency() })
        {
            var back = Do(row, TenantRules.TakeBack(row, right, null, Records.A, Now));
            Assert.Equal((TenantStates.Suspended, 1, false), (back.State, back.Generation, back.HubMove!.HasDeparted));
            Assert.Equal(TenantStates.Provisioning, Do(back, TenantRules.Resume(back, [(EventKinds.TakenBack, "omar")], "rita")).State);
        }
    }

    // ---- "The departure goes to the hub and generation of a stored `arrival`, above the source's own"

    [Fact]
    public void Departure_OnlyForAnArrivalOfThisTenantAtAHigherGeneration()
    {
        Assert.Contains("no `arrival`", Refused(TenantRules.Depart(Departing(), NoEvents, null, Records.Copied(), [OutJob()], Records.Build, Records.A)));
        var row = Do(Ready(2), Stop(Ready(2), NoEvents));
        Assert.Contains("not above", Refused(Depart(row, jobs: [OutJob(generation: 2)])));
        Do(row, Depart(row, Records.Arrival(3), [OutJob(generation: 2)], Records.Copied(generation: 3, left: 2)));
        Refused(Depart(Departing(), Records.Arrival(source: Records.C)));
        Refused(Depart(Departing(), Records.Arrival(id: "acme-move")));
        Refused(Depart(Departing(), Records.Arrival() with { Env = "test" }));
        Refused(Depart(Departing(), Records.Departure()));
        Assert.Contains("which build", Refused(TenantRules.Depart(Departing(), NoEvents, Records.Arrival(), Records.Copied(), [OutJob()], null, Records.A)));
    }

    // ---- "The target accepts only a departure for itself, for the generation, build and lists that it has, once every encrypted field opens with its own key"

    [Fact]
    public void Acceptance_OnlyOfThisDeparture()
    {
        var right = DepartureOf(Departed());
        Assert.Contains("no `departure`", Refused(TenantRules.Accept(WithFiles(), null, null, [InJob(), Listed()], Records.B)));
        foreach (var other in new[]
        {
            right with { Target = Records.C }, right with { Source = Records.C }, right with { Generation = 3 }, right with { Tenant = "acme-move" }, right with { Env = "test" },
            right with { Build = Records.OtherBuild }, right with { Build = null }, right with { Lists = Records.Hash }, right with { Lists = null }, Records.Arrival(),
            right with { Result = Records.Hash }, right with { Result = null }, right with { Left = 9 }, right with { Tier = "premium", Ring = "premium" }, right with { Class = "internal" },
        })
        {
            Refused(Accept(WithFiles(), other));
        }
        Do(WithFiles(), Accept(WithFiles(), right));
        Assert.Equal("early", Do(WithFiles(), Accept(WithFiles(), right with { Ring = "early" })).Ring); // the ring may have changed since the arrival: the signed one counts
    }

    [Fact]
    public void Acceptance_OnlyWithTheListsOfTheLoadedData_AndFieldsThatOpen()
    {
        Assert.Contains("not those of the departure", Refused(Accept(WithFiles(), jobs: [InJob(data: "other")])));
        Assert.Contains("encrypted field", Refused(Accept(WithFiles(), jobs: [InJob(open: false)])));
        Assert.Contains("encrypted field", Refused(Accept(WithFiles(), jobs: [InJob(open: null)])));
        Assert.Contains("different lists", Refused(Accept(WithFiles(), jobs: [InJob(), InJob(data: "other")])));
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [])));
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [InJob(generation: 3), InJob(mode: MoveJobModes.Rehearsal), InJob(mode: MoveJobModes.Out)])));
    }

    /// <summary>A Job that loaded other files, or does not say which, made no lists for this acceptance.</summary>
    [Fact]
    public void Acceptance_OnlyOfTheFilesThatTheLastCopiedNames()
    {
        Assert.Contains("no `copied` of a stop", Refused(Accept(Arriving())));
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [InJob(source: Records.Hash)])));
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [InJob(stop: 2)]))); // the same files, and the Job of another stop
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [InJob(stop: null)])));
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [InJob() with { Result = new(Lists: Records.ListsOf(), FieldsOpen: true) }])));
        var later = WithFiles(WithFiles(), Records.Copied(2));
        Assert.Contains("names other files", Refused(Accept(later))); // the departure of stop 1, and the files of stop 2
        var departure = DepartureOf(Departed()) with { Result = Records.Copied(2).Result };
        Assert.Contains("no Job", Refused(Accept(later, departure))); // the Job here still speaks of the files of stop 1
        Do(later, Accept(later, departure, jobs: [InJob(), InJob(source: Records.Copied(2).Result, stop: 2)]));
    }

    // ---- "No product before `taken` is stored: until then the file says `arriving`"

    [Fact]
    public void UntilTakenIsStored_TheFileSaysArriving_AndNothingIsMadeBeforeArrivalIs()
    {
        // Before that only the key pair of the move is made, from a file that says so.
        var prepared = Prepared();
        var keyed = Do(prepared, TenantRules.GiveArrivalKey(prepared, [PairJob()], null, Records.B));
        foreach (var row in new[] { prepared, keyed })
        {
            Assert.EndsWith("lifecycle: \"active\"\nmove: \"prepared\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        }
        const string columns = "encryptedColumns: \"public.orders.card\"\n";
        static string Hex(MoveRecord copied) => copied.Result!["sha256:".Length..];
        Assert.EndsWith($"move: \"arriving\"\narrivalChart: \"{Records.Build}\"\n{columns}", GitCliWriter.Render(OutboxProcessor.SpecOf(Arriving())));
        foreach (var row in new[] { WithFiles(), Accepted() })
        {
            Assert.EndsWith($"move: \"arriving\"\narrivalChart: \"{Records.Build}\"\ncopied: {{\"result\": \"{Hex(Records.Copied())}\", \"generation\": 1, \"stop\": 1}}\n{columns}", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        }
        Assert.EndsWith($"rehearsal: {{\"result\": \"{Hex(Records.CopiedInRehearsal())}\", \"generation\": 1, \"stop\": 2}}\n{columns}", GitCliWriter.Render(OutboxProcessor.SpecOf(WithFiles(copied: Records.CopiedInRehearsal(2)))));
        Assert.EndsWith($"lifecycle: \"active\"\narrivalChart: \"{Records.Build}\"\ncopied: {{\"result\": \"{Hex(Records.Copied())}\", \"generation\": 1, \"stop\": 1}}\naccepting: true\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Stored(Accepted()))));
        Refused(TenantRules.RecordStored(Accepted(), Records.Taken(3).Render(), Now)); // another paper than the row's
        Refused(TenantRules.RecordStored(Ready(), Records.Taken().Render(), Now));
        Refused(TenantRules.RecordStored(prepared, "", Now));
        Refused(Accept(keyed)); // `arrival` is not stored
    }

    /// <summary>The key is the one that the Job says it made. A caller may name it, and then it has to be the same.</summary>
    [Fact]
    public void TheKeyOfAnArrival_ComesFromTheJobThatMadeIt()
    {
        var other = Records.NewKey(4096);
        Decision Give(string? named, params MoveJob[] jobs) => TenantRules.GiveArrivalKey(Prepared(), jobs, named, Records.B);
        Assert.Contains("no key pair yet", Refused(Give(Records.Key)));
        Assert.Contains("no key pair yet", Refused(Give(null, PairJob(generation: 3), PairJob() with { Succeeded = false }, PairJob() with { Mode = MoveJobModes.In })));
        Assert.Contains("not the one that OpenBao holds", Refused(Give(other, PairJob())));
        Assert.Contains("more than one pair", Refused(Give(null, PairJob(), PairJob(key: other))));
        Refused(Give(null, PairJob() with { Result = null }));
        Refused(Give(null, PairJob(key: Records.NewKey(2048))));
        Assert.Equal(Records.Key, MoveRecord.Parse(Do(Prepared(), Give(Records.Key, PairJob(), PairJob())).HubMove!.Paper!).Key);
        Assert.True(TenantRules.IsPrepared(Prepared(), Plan));
        Assert.False(TenantRules.IsPrepared(Prepared(), Plan with { SourceGeneration = 2 }));
        Assert.False(TenantRules.IsPrepared(Arriving(), Plan));
        Refused(TenantRules.GiveArrivalKey(Arriving(), [PairJob()], null, Records.B));
    }

    // ---- "No arrival over a living tenant; no onboarding of an id on the list; none at all at the source after it"

    [Fact]
    public void Arrival_NeverOverALivingTenant()
    {
        foreach (var state in new[] { TenantStates.Provisioning, TenantStates.Ready, TenantStates.Failed, TenantStates.Migrating, TenantStates.Suspended, TenantStates.Deleting })
        {
            Refused(TenantRules.Arrive(Ready() with { State = state }, Plan, Records.B, Now));
        }
        Refused(TenantRules.Arrive(Departing(), Plan, Records.B, Now));
        Refused(TenantRules.Arrive(Departed(), Plan, Records.B, Now));
        Refused(TenantRules.Arrive(Arriving(), Plan, Records.B, Now));
        Refused(TenantRules.Arrive(Accepted(), Plan, Records.B, Now));
        Refused(TenantRules.Arrive(null, Plan with { From = Records.B }, Records.B, Now));
        Refused(TenantRules.Arrive(null, Plan with { SourceGeneration = 0 }, Records.B, Now));
        Refused(TenantRules.Arrive(null, Plan with { SourceGeneration = int.MaxValue }, Records.B, Now));
        Refused(TenantRules.Arrive(null, Plan with { Build = "1.2.3" }, Records.B, Now));
        Refused(TenantRules.Arrive(null, Plan with { Ring = "internal" }, Records.B, Now));
    }

    [Fact]
    public void TheGeneration_IsAboveBothHubs()
    {
        var deleted = Ready(7) with { State = TenantStates.Deleted };
        Assert.Equal(8, Do(null, TenantRules.Arrive(deleted, Plan with { SourceGeneration = 3 }, Records.B, Now)).Generation);
        Assert.Equal(10, Do(null, TenantRules.Arrive(deleted, Plan with { SourceGeneration = 9 }, Records.B, Now)).Generation);
    }

    /// <summary>The database of the old copy has the name that the new one needs. Two people agree to lose it, for one arrival, and it is seen gone before the new one is made.</summary>
    [Fact]
    public void AReturn_RemovesTheOldCopy_WhenTwoOffboardersAgreedToThisVeryArrival()
    {
        var back = Plan with { From = Records.B, SourceGeneration = 2 };
        var row = DepartedAndTaken();
        Assert.Contains("two different offboarders agree", Refused(TenantRules.Arrive(row, back, Records.A, Now)));
        var asks = TenantRules.AgreeToReturn(row, Records.B, 2, "rita");
        Assert.Contains("not about the tenant, which is at site-b", asks.Reason);
        Assert.Contains("lost also if the return is refused later", asks.Reason);
        var asked = Do(row, asks);
        Refused(TenantRules.Arrive(asked, back, Records.A, Now));
        Assert.Equal(ResultKind.SameSubject, TenantRules.AgreeToReturn(asked, Records.B, 2, "rita").Kind);
        Assert.Equal(EventKinds.ReturnAsked, TenantRules.AgreeToReturn(asked, Records.B, 3, "ada").EventKind); // to another arrival: a first one again
        var agreed = Do(asked, TenantRules.AgreeToReturn(asked, Records.B, 2, "ada"));
        Refused(TenantRules.AgreeToReturn(agreed, Records.B, 2, "omar"));
        Refused(TenantRules.Arrive(agreed, back with { SourceGeneration = 3 }, Records.A, Now));
        Refused(TenantRules.Arrive(agreed, back with { From = Records.C }, Records.A, Now));

        var prepared = Do(null, TenantRules.Arrive(agreed, back, Records.A, Now));
        Assert.Equal((3, true, true), (prepared.Generation, prepared.HubMove!.OldCopy, prepared.HubMove.HasDeparted));
        Assert.Contains("the old copy is not seen gone", Refused(TenantRules.GiveArrivalKey(prepared, [PairJob(3)], null, Records.A)));
        Refused(TenantRules.OldCopySeenGone(prepared, false));
        Refused(TenantRules.OldCopySeenGone(prepared, null));
        Assert.EndsWith("move: \"prepared\"\noldCopy: true\nstop: 1\n", GitCliWriter.Render(OutboxProcessor.SpecOf(prepared)));
        // Given up before: the removal goes on in the refused row, and nothing of the rest counts before it.
        var given = Do(prepared, TenantRules.Refuse(prepared, null, Records.A));
        Assert.EndsWith("move: \"refused\"\noldCopy: true\nstop: 1\n", GitCliWriter.Render(OutboxProcessor.SpecOf(given)));
        Assert.Contains("goes on until it is seen gone", Refused(TenantRules.ArrivalSeenGone(given, true)));
        given = Do(given, TenantRules.OldCopySeenGone(given, true));
        Assert.EndsWith("move: \"refused\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(given)));
        given = Do(given, TenantRules.ArrivalSeenGone(given, true));
        given = Do(given, TenantRules.RecordStored(given, given.HubMove!.Paper!, Now));
        Assert.Equal((TenantStates.Departed, true), (given.State, given.HubMove!.CopyGone));
        Assert.Equal(OutboxKinds.Move, TenantRules.OldCopySeenGone(prepared, true).OutboxKind); // the file changes in the same step
        var free = Do(prepared, TenantRules.OldCopySeenGone(prepared, true));
        Assert.EndsWith("move: \"prepared\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(free)));
        Do(free, TenantRules.Refuse(free, null, Records.A));
        Do(free, TenantRules.GiveArrivalKey(free, [PairJob(3)], null, Records.A));
        Refused(TenantRules.OldCopySeenGone(free, true));
        // Once the ordinary purge is over nobody has to agree.
        Do(null, TenantRules.Arrive(DepartedAndTaken().MoveTo(TenantStates.Deleted, null, Now), back, Records.A, Now));
    }

    /// <summary>A return that ends with a refusal: departed as before, with the date of its purge, and without the copy.</summary>
    [Theory]
    [InlineData(true)] // its own refusal: seen gone first, then stored
    [InlineData(false)] // two people signed it: stored first, then seen gone
    public void AReturnThatIsRefused_LeavesTheTenantDeparted_WithItsPurgeDate(bool own)
    {
        var row = DepartedAndTaken();
        row = Do(row, TenantRules.ApproveOffboarding(row, "rita", "ada", 30, Now));
        row = Do(row, TenantRules.AgreeToReturn(row, Records.B, 2, "rita"));
        row = Do(row, TenantRules.AgreeToReturn(row, Records.B, 2, "ada"));
        var arriving = Do(null, TenantRules.Arrive(row, Plan with { From = Records.B, SourceGeneration = 2 }, Records.A, Now));
        arriving = Do(arriving, TenantRules.OldCopySeenGone(arriving, true));
        Tenant refused;
        if (own)
        {
            refused = Do(arriving, TenantRules.Refuse(arriving, null, Records.A));
            refused = Do(refused, TenantRules.ArrivalSeenGone(refused, true));
            Assert.Equal(TenantStates.Refused, refused.State);
            refused = Do(refused, TenantRules.RecordStored(refused, refused.HubMove!.Paper!, Now));
        }
        else
        {
            refused = Do(arriving, TenantRules.EndArrival(arriving, Records.Emergency(3, Records.B, Records.A), Records.A));
            Assert.Equal(TenantStates.Refused, refused.State);
            refused = Do(refused, TenantRules.ArrivalSeenGone(refused, true));
        }

        Assert.Equal((TenantStates.Departed, 1, Now.AddDays(30), true, true), (refused.State, refused.Generation, refused.HubMove!.PurgeAfter, refused.HubMove.Taken, refused.HubMove.CopyGone));
        Assert.Equal(row.HubMove!.Paper, refused.HubMove.Paper);
        Do(refused, TenantRules.StartPurgeAfterMove(refused, Now.AddDays(30)));
        Refused(TenantRules.AgreeToReturn(refused, Records.B, 2, "rita")); // there is nothing left to lose
        Do(null, TenantRules.Arrive(refused, Plan with { From = Records.B, SourceGeneration = 3 }, Records.A, Now));
    }

    [Fact]
    public void ReturnsAreAgreedTo_ForNoOtherTenant()
    {
        foreach (var row in new[] { Ready(), Ready() with { State = TenantStates.Suspended, PurgeAfter = Now.AddDays(30) }, Departing(), Departed(), Arriving(), RefusedRow() })
        {
            Refused(TenantRules.AgreeToReturn(row, Records.B, 2, "rita"));
        }
        Assert.Equal(ResultKind.NotFound, TenantRules.AgreeToReturn(null, Records.B, 2, "rita").Kind);
    }

    /// <summary>An order that closes the tenant ends its rehearsal in the same decision, so its file is one that the chart always renders.</summary>
    [Fact]
    public void EveryOrder_EndsARehearsal()
    {
        var rehearsed = Do(Ready(), Rehearse(Ready()));
        Assert.Contains("rehearsal: {\"stop\": 1}", GitCliWriter.Render(OutboxProcessor.SpecOf(rehearsed)));
        foreach (var decision in new[] { TenantRules.Suspend(rehearsed), TenantRules.ApproveOffboarding(rehearsed, "rita", "ada", 30, Now), Stop(rehearsed, NoEvents) })
        {
            var closed = Do(rehearsed, decision);
            Assert.False(closed.HubMove!.Rehearsing);
            Assert.DoesNotContain("rehearsal", GitCliWriter.Render(OutboxProcessor.SpecOf(closed)));
        }
        Assert.True(Do(rehearsed, TenantRules.ChangeRing(rehearsed, Rings.Early)).HubMove!.Rehearsing); // no order to close

        var atTarget = WithFiles(copied: Records.CopiedInRehearsal(5));
        foreach (var decision in new[] { TenantRules.Suspend(atTarget), TenantRules.ApproveOffboarding(atTarget, "rita", "ada", 30, Now), TenantRules.Refuse(atTarget, null, Records.B), TenantRules.TakeCopied(atTarget, Records.Copied(), Records.B), TenantRules.EndRehearsal(atTarget) })
        {
            var after = Do(atTarget, decision);
            Assert.Null(after.HubMove!.RehearsalCopied);
            Assert.True(after.HubMove.CopiedStop is null || TenantRules.TakeCopied(after, Records.CopiedInRehearsal(9), Records.B).Reason!.Contains("one database for both"));
            Assert.DoesNotContain("rehearsal", GitCliWriter.Render(OutboxProcessor.SpecOf(after)));
        }
    }

    /// <summary>Accepted while closed: the acceptance ends at the first resume, so the tenant does not move on before that.</summary>
    [Fact]
    public void ATenantAcceptedWhileClosed_IsOpenedOnce_BeforeItMovesOn()
    {
        var arriving = WithFiles(Do(Arriving(), TenantRules.Suspend(Arriving())));
        var closed = Stored(Do(arriving, Accept(arriving)));
        Assert.Equal((TenantStates.Suspended, true), (closed.State, closed.HubMove!.Accepting));
        (string, string)[] events = [(EventKinds.ArrivalOpened, "omar")];
        Assert.Contains("resume it once", Refused(Stop(closed, events)));
        Assert.Contains($"arrivalChart: \"{Records.Build}\"", GitCliWriter.Render(OutboxProcessor.SpecOf(closed)));

        var resumed = Do(closed, TenantRules.Resume(closed, events, "omar"));
        Assert.True(resumed.HubMove!.Accepting); // asked for, and not seen yet
        var ready = resumed.MoveTo(TenantStates.Ready, null, Now);
        Assert.False(ready.HubMove!.Accepting);
        Assert.Equal(Records.Build, ready.HubMove.Build); // for the life of this generation
        Do(ready, Stop(ready, NoEvents));
        var openedAtOnce = Stored(Accepted());
        // A Job that failed or refused leaves the field; only one that succeeded takes it out, and a purge has none.
        Assert.True(OutboxProcessor.SpecOf(openedAtOnce).OfHubs!.Accepting);
        Assert.True(OutboxProcessor.SpecOf(openedAtOnce.MoveTo(TenantStates.Failed, null, Now)).OfHubs!.Accepting);
        Assert.True(OutboxProcessor.SpecOf(Do(openedAtOnce, TenantRules.Suspend(openedAtOnce))).OfHubs!.Accepting);
        Assert.False(OutboxProcessor.SpecOf(openedAtOnce.MoveTo(TenantStates.Ready, null, Now)).OfHubs!.Accepting);
        Assert.False(OutboxProcessor.SpecOf(openedAtOnce.MoveTo(TenantStates.Deleting, null, Now)).OfHubs!.Accepting);
        Assert.False(openedAtOnce.MoveTo(TenantStates.Ready, null, Now).HubMove!.Accepting);
    }

    [Fact]
    public void AcceptanceNeedsTheErasuresOfTheSource_AndAStopItsArrivalAndItsColumns()
    {
        // Two results, of this very stop: the load alone is not enough, nor is what the load says of erasures.
        foreach (var said in new MoveJob[][] { [], [Listed(added: null)], [Listed(added: false)], [Listed(Records.Copied(2).Result)], [Listed(generation: 3)], [Listed(stop: 2)], [Listed() with { Succeeded = false }], [Listed(erased: null)], [Listed(erased: Records.Hash)], [Listed(erased: "x")], [Listed() with { Result = Listed().Result! with { Source = null } }], [InJob() with { Result = InJob().Result! with { ErasuresAdded = true } }] })
        {
            Assert.Contains("bring erased people back", Refused(Accept(WithFiles(), erasures: said)));
        }
        foreach (var erased in new[] { null, "", "x" }) // `in` does not say, or cannot be read: also when the other one says the same
        {
            Assert.Contains("which erasures it wrote out", Refused(Accept(WithFiles(), jobs: [InJob() with { Result = InJob().Result! with { Erasures = erased } }], erasures: [Listed() with { Result = Listed().Result! with { Erasures = erased } }])));
        }
        Do(WithFiles(), Accept(WithFiles(), erasures: [Listed(erased: Records.Hash), Listed()])); // made again, and now it is the same file

        Assert.Contains("no `arrival`", Refused(TenantRules.StopForMove(Ready(), NoEvents, null, "", Records.A)));
        Assert.Contains("nobody said", Refused(TenantRules.StopForMove(Ready(), NoEvents, Records.Arrival(), null, Records.A)));
        foreach (var columns in new[] { "orders", "public.orders", "public.orders.card,", "public.orders.card;x", "Public.orders.card", "a.b.c\n" })
        {
            Refused(TenantRules.StopForMove(Ready(), NoEvents, Records.Arrival(), columns, Records.A));
        }
        Do(Ready(), TenantRules.StopForMove(Ready(), NoEvents, Records.Arrival(), "", Records.A));
        Refused(TenantRules.StopForMove(Ready() with { Tier = Tiers.Premium, Ring = Rings.Premium }, NoEvents, Records.Arrival(), "", Records.A));
        // Its files are sealed for the key of that arrival, and open for no other.
        Assert.Contains("sealed for that one", Refused(Depart(Departing(), Records.Arrival(3), copied: Records.Copied(generation: 3))));
        Assert.Contains("sealed for that one", Refused(Say(Departing(), MadeIn.Stop(1), arrival: Records.Arrival() with { Key = Records.NewKey(4096) }).Refused!));
        Assert.Contains("which columns are encrypted", Refused(TenantRules.TakeCopied(Arriving() with { HubMove = Arriving().HubMove! with { EncryptedColumns = null } }, Records.Copied(), Records.B)));
    }

    /// <summary>A number is stored for good, so a slip or a hostile target must not use them all.</summary>
    [Fact]
    public void ANumberOfAnArrival_IsAboveTheHighest_AndNotFarAbove()
    {
        Assert.NotNull(TenantRules.WhyNotThisNumber(3, 3));
        Assert.Null(TenantRules.WhyNotThisNumber(4, 3));
        Assert.Null(TenantRules.WhyNotThisNumber(3 + TenantRules.MaxStep + 1, 3));
        var why = TenantRules.WhyNotThisNumber(3 + TenantRules.MaxStep + 2, 3)!;
        Assert.Contains("generation 1005", why);
        Assert.Contains("above 3", why);
        // The highest that an honest target can come to from the highest here passes at the source.
        var far = Do(null, TenantRules.Arrive(null, Plan with { SourceGeneration = TenantRules.MaxStep }, Records.B, Now));
        Assert.Null(TenantRules.WhyNotThisNumber(far.Generation, 0));
        Refused(TenantRules.Arrive(null, Plan with { SourceGeneration = TenantRules.MaxStep + 1 }, Records.B, Now));
    }

    [Fact]
    public void AStop_WithoutANumberLeft_DoesNotStopTheTenant()
    {
        var row = Ready() with { HubMove = new HubMove { Stop = 999_999_999, Rehearsal = 999_999_999 } };
        Assert.Contains("no number is left", Refused(Stop(row, NoEvents)));
        Assert.Contains("no number is left", Refused(Rehearse(row)));
        Do(Ready(), Stop(Ready(), NoEvents, 999_999_999));
    }

    [Fact]
    public void Onboarding_IsWithOneHub_AndNeverOfAnIdOfTheOther()
    {
        IdList first = new(1, Records.A, Records.B, ["acme", "globex"]), back = new(2, Records.B, Records.A, ["initech"]);
        string? Why(string hub, string id, Tenant? row, params IdList[] lists) => TenantRules.WhyNotOnboard(row, id, lists, hub, Records.A);

        Assert.Null(Why(Records.A, "initech", null));
        Assert.Contains("no list", Why(Records.B, "initech", null)); // a target that was given no list does not take that for an empty one
        Assert.NotNull(Why(Records.A, "initech", null, first));
        Assert.Null(Why(Records.B, "initech", null, first));
        Assert.Contains("on the list", Why(Records.B, "acme", null, first));
        Assert.Null(Why(Records.B, "acme", Ready(2) with { State = TenantStates.Deleted, HubMove = new HubMove { Copied = Records.Copied().Result } }, first)); // it arrived, and was deleted here
        Assert.Contains("on the list", Why(Records.B, "acme", Ready(2) with { State = TenantStates.Deleted }, first)); // only prepared, and given up
        Assert.Null(Why(Records.A, "acme", Ready() with { State = TenantStates.Deleted }, first, back with { Ids = ["acme", "initech"] })); // its own: the other list only gives it back
        Assert.Null(Why(Records.A, "umbrella", null, first, back)); // the waves were called off
        Assert.Contains("on the list", Why(Records.A, "initech", null, first, back));
        Assert.NotNull(Why(Records.B, "umbrella", null, first, back));
        Assert.Contains("do not follow", Why(Records.A, "umbrella", null, back));
        Assert.Contains("do not follow", Why(Records.B, "umbrella", null, first with { Source = Records.B, Target = Records.A }));
        Assert.Contains("departed", Why(Records.A, "acme", DepartedAndTaken() with { State = TenantStates.Deleted }));
    }

    // ---- "`refused` only while arriving, never with `taken`. Before it accepts, and before it stores `taken`, a `refused` for that generation, whoever signed it, ends the arrival"

    [Fact]
    public void Refusal_OnlyWhileArriving_AndNotOnceAccepted()
    {
        foreach (var row in new[] { Ready(), Departing(), Departed(), Accepted(), Stored(Accepted()), RefusedRow() })
        {
            Refused(TenantRules.Refuse(row, null, Records.B));
        }
        var departure = DepartureOf(Departed());
        var refused = Do(Arriving(), TenantRules.Refuse(Arriving(), departure, Records.B));
        Assert.Equal(departure.Digest, MoveRecord.Parse(refused.HubMove!.Paper!).Departure);
        Assert.Equal(MoveRecord.NoDeparture, MoveRecord.Parse(RefusedRow().HubMove!.Paper!).Departure);
        Refused(TenantRules.Refuse(Arriving(), departure with { Generation = 3 }, Records.B));
    }

    [Fact]
    public void ARefusalInTheStore_EndsTheArrival_WhoeverSignedIt()
    {
        foreach (var refusal in new[] { Records.Refused(), Records.Emergency() })
        {
            Assert.Contains("has ended", Refused(Accept(WithFiles(), refusal: refusal)));
            foreach (var row in new[] { Arriving(), Accepted(), RefusedRow(), Prepared() })
            {
                var ended = Do(row, TenantRules.EndArrival(row, refusal, Records.B));
                Assert.Equal((TenantStates.Refused, true, false), (ended.State, ended.HubMove!.Stored, ended.HubMove.Accepted));
                // Its copy may be there still, also when somebody else signed the refusal.
                Assert.Contains("nobody has seen yet", Refused(TenantRules.Arrive(ended, Plan, Records.B, Now)));
                if (ended.HubMove.OldCopy)
                {
                    ended = Do(ended, TenantRules.OldCopySeenGone(ended, true));
                }
                Refused(TenantRules.ArrivalSeenGone(ended, null));
                Refused(TenantRules.ArrivalSeenGone(ended, false));
                Do(null, TenantRules.Arrive(Do(ended, TenantRules.ArrivalSeenGone(ended, true)), Plan, Records.B, Now));
            }
        }
        Refused(TenantRules.EndArrival(Arriving(), Records.Refused(3), Records.B));
        Refused(TenantRules.EndArrival(Stored(Accepted()), Records.Emergency(), Records.B));
        Refused(TenantRules.EndArrival(Ready(2), Records.Emergency(), Records.B));
    }

    /// <summary>
    /// D5d. A refused arrival that had a database: the file has it removed, says so until that is seen, and names no chart
    /// afterwards, or the chart would make an empty one. Only then the end of the pair counts.
    /// </summary>
    [Fact]
    public void ARefusedArrival_WithADatabase_HasItRemovedFirst()
    {
        static string File(Tenant row) => GitCliWriter.Render(OutboxProcessor.SpecOf(row));
        foreach (var refuse in new Func<Tenant, Decision>[] { t => TenantRules.Refuse(t, null, Records.B), t => TenantRules.EndArrival(t, Records.Emergency(), Records.B) })
        {
            var given = Do(WithFiles(), refuse(WithFiles()));
            Assert.EndsWith($"move: \"refused\"\noldCopy: true\nstop: 1\narrivalChart: \"{Records.Build}\"\n", File(given));
            Assert.Contains("removal of the database goes on", Refused(TenantRules.ArrivalSeenGone(given, true)));
            Refused(TenantRules.OldCopySeenGone(given, false));
            Refused(TenantRules.OldCopySeenGone(given, null));
            // The refusal comes back from the store while the removal runs: nothing is forgotten.
            Assert.True(Do(given, TenantRules.EndArrival(given with { HubMove = given.HubMove! with { Stored = false } }, Records.Refused(), Records.B)).HubMove!.OldCopy);
            var gone = Do(given, TenantRules.OldCopySeenGone(given, true));
            Assert.Equal(OutboxKinds.Move, TenantRules.OldCopySeenGone(given, true).OutboxKind);
            Assert.EndsWith("move: \"refused\"\n", File(gone));
            Assert.True(Do(gone, TenantRules.ArrivalSeenGone(gone, true)).HubMove!.ArrivalGone);
            // Brought again after that: it does not begin once more.
            Assert.False(Do(gone, TenantRules.EndArrival(gone with { HubMove = gone.HubMove! with { Stored = false } }, Records.Refused(), Records.B)).HubMove!.OldCopy);
        }
        var prepared = Do(Prepared(), TenantRules.Refuse(Prepared(), null, Records.B));
        Assert.False(prepared.HubMove!.OldCopy); // it had none
        Assert.EndsWith("move: \"refused\"\n", File(prepared));
    }

    // ---- "The answer to one move is stored before the next move of that tenant begins"

    [Fact]
    public void TheNextMove_WaitsForTheAnswerToTheLast()
    {
        Assert.Contains("not in the store yet", Refused(TenantRules.Arrive(RefusedRow(), Plan, Records.B, Now)));
        var refused = Stored(RefusedRow());
        Refused(TenantRules.Arrive(refused, Plan, Records.B, Now));
        refused = Do(refused, TenantRules.OldCopySeenGone(refused, true));
        Assert.Equal(3, Do(null, TenantRules.Arrive(Do(refused, TenantRules.ArrivalSeenGone(refused, true)), Plan, Records.B, Now)).Generation);
        Refused(TenantRules.ArrivalSeenGone(Arriving(), true));
        Assert.Contains("no answer", Refused(TenantRules.Arrive(Departed(), Plan with { From = Records.B }, Records.A, Now)));
        Refused(Stop(Accepted(), NoEvents)); // `taken` is not stored
    }

    // ---- the purge at the source

    [Fact]
    public void TheCopyAtTheSource_IsPurged_OnlyWithTaken_AndTwoPeople()
    {
        Refused(TenantRules.StartPurgeAfterMove(Departed(), Now));
        Refused(TenantRules.StartPurgeAfterMove(Departed() with { HubMove = Departed().HubMove! with { PurgeAfter = Now } }, Now)); // a date, and no `taken`
        var row = DepartedAndTaken();
        Assert.Contains("two offboarders", Refused(TenantRules.StartPurgeAfterMove(row, Now)));
        Assert.Equal(ResultKind.Accepted, TenantRules.RequestOffboarding(row, null).Kind);
        var approved = Do(row, TenantRules.ApproveOffboarding(row, "rita", "ada", 30, Now));
        Assert.Equal(TenantStates.Departed, approved.State);
        Refused(TenantRules.StartPurgeAfterMove(approved, Now.AddDays(29)));
        var deleting = Do(approved, TenantRules.StartPurgeAfterMove(approved, Now.AddDays(30)));
        Assert.Equal((TenantStates.Deleting, true), (deleting.State, deleting.HubMove!.HasDeparted));
        Assert.True(deleting.MoveTo(TenantStates.Deleted, null, Now).HubMove!.HasDeparted);
        Refused(TenantRules.StartPurgeAfterMove(Ready(), Now));
    }

    [Fact]
    public void Taken_OnlyForThisDeparture_AndALowerMarkIsAnAlert()
    {
        var row = Departed();
        var right = Records.Taken() with { Departure = DepartureOf(row).Digest };
        foreach (var other in new[] { right with { Departure = Records.Hash }, right with { Generation = 3 }, right with { Target = Records.C }, right with { Tenant = "acme-move" }, right with { Env = "test" } })
        {
            Refused(TenantRules.TakenArrived(row, other, null, Records.A));
        }
        Refused(TenantRules.TakenArrived(row, right, Records.Refused(), Records.A));
        Refused(TenantRules.TakenArrived(Ready(), right, null, Records.A));
        Assert.Equal(EventKinds.TakenReceived, TenantRules.TakenArrived(row, right, null, Records.A).EventKind);

        var ordered = TenantRules.Apply(row, TenantRules.Suspend(row), null, Now);
        Assert.Equal(EventKinds.TakenWithLowerMark, TenantRules.TakenArrived(ordered, right, null, Records.A).EventKind);
        Assert.Equal(EventKinds.TakenReceived, TenantRules.TakenArrived(ordered, right with { Closed = ClosedMarks.Suspended }, null, Records.A).EventKind);
    }

    // ---- orders to close, in every state

    [Fact]
    public void ASuspension_IsTakenInEveryState_AndSaysWhereItIsNotInForce()
    {
        foreach (var row in new[] { Departing(), Prepared(), Arriving(), Accepted() })
        {
            var closed = Do(row, TenantRules.Suspend(row));
            Assert.Equal((row.State, ClosedMarks.Suspended), (closed.State, closed.HubMove!.Mark));
            Refused(TenantRules.Suspend(closed));
        }
        // Also once `taken` is here: the tenant is open at the other hub, and this one cannot close it.
        foreach (var (row, hub) in new[] { (Departed(), Records.B), (DepartedAndTaken(), Records.B), (RefusedRow(), Records.A), (Stored(RefusedRow()), Records.A) })
        {
            var decision = TenantRules.Suspend(row);
            Assert.Equal((ResultKind.NotInForce, true), (decision.Kind, decision.Writes));
            Assert.Contains("not in force", decision.Reason);
            Assert.Contains(hub, decision.Reason);
            Assert.Equal(EventKinds.SuspensionNotInForce, decision.EventKind); // no reader of the events takes it for a suspension
            var written = TenantRules.Apply(row, decision, null, Now);
            Assert.Equal((row.State, ClosedMarks.Suspended), (written.State, written.HubMove!.Mark));
            Assert.Equal(row.HubMove!.Paper, written.HubMove.Paper); // what was signed does not change
        }
    }

    [Fact]
    public void AnOffboarding_BeforeTheSignature_EndsTheMoveAtTheSource()
    {
        Assert.Equal(ResultKind.Accepted, TenantRules.RequestOffboarding(Departing(), null).Kind);
        Assert.Equal(ResultKind.SameSubject, TenantRules.ApproveOffboarding(Departing(), "rita", "rita", 30, Now).Kind);
        var ended = Do(Departing(), TenantRules.ApproveOffboarding(Departing(), "rita", "ada", 30, Now));
        Assert.Equal((TenantStates.Suspended, Now.AddDays(30)), (ended.State, ended.PurgeAfter));
        Refused(Depart(ended));
        Refused(Stop(ended, [(EventKinds.OffboardingApproved, "ada")]));
    }

    [Fact]
    public void AnOffboarding_AtTheTarget_GoesOnAfterTheAcceptance_WithItsDate()
    {
        foreach (var row in new[] { Arriving(), Accepted() })
        {
            Assert.Equal(ResultKind.Accepted, TenantRules.RequestOffboarding(row, null).Kind);
            var ordered = Do(row, TenantRules.ApproveOffboarding(row, "rita", "ada", 30, Now));
            Assert.Equal(TenantStates.Arriving, ordered.State);
            Refused(TenantRules.RequestOffboarding(ordered, null));
            var opened = Stored(ordered.HubMove!.Accepted ? ordered : Accepted(ordered));
            Assert.Equal((TenantStates.Suspended, Now.AddDays(30), null), (opened.State, opened.PurgeAfter, opened.HeldPurge));
            Refused(TenantRules.Resume(opened, [(EventKinds.ArrivalOpened, "omar"), (EventKinds.OffboardingApproved, "ada")], "omar"));
        }
    }

    [Fact]
    public void AnOffboarding_WhereTheTenantIsNot_IsWrittenDown_AndWaitsForAPersonAfterAReturn()
    {
        var row = Departed();
        Assert.Equal(ResultKind.NotInForce, TenantRules.RequestOffboarding(row, null).Kind);
        var decision = TenantRules.ApproveOffboarding(row, "rita", "ada", 30, Now);
        Assert.Equal(ResultKind.NotInForce, decision.Kind);
        var ordered = TenantRules.Apply(row, decision, null, Now);

        var back = Do(ordered, TenantRules.TakeBack(ordered, Records.Refused(), null, Records.A, Now));
        Assert.Equal((TenantStates.Suspended, ClosedMarks.Offboarding, 1), (back.State, back.HubMove!.Mark, back.HeldPurge!.Generation));
        Refused(TenantRules.Resume(back, [(EventKinds.TakenBack, "omar")], "rita"));
        Assert.Equal(ResultKind.NotInForce, TenantRules.ApproveOffboarding(RefusedRow(), "rita", "ada", 30, Now).Kind);
    }

    /// <summary>In every state of a move, what an order to close answers. Accepted only where the tenant is, or will open, or for the copy, in words.</summary>
    [Fact]
    public void NoState_AcceptsAnOrderThatIsNotInForce()
    {
        (string Name, Tenant Row, bool Here)[] states =
        [
            ("departing", Departing(), true), ("departed", Departed(), false), ("departed, record stored", Stored(Departed()), false), ("departed, taken", DepartedAndTaken(), false),
            ("prepared", Prepared(), true), ("arriving", Arriving(), true), ("arriving, with files", WithFiles(), true), ("accepted", Accepted(), true),
            ("refused", RefusedRow(), false), ("refused, stored", Stored(RefusedRow()), false),
        ];
        foreach (var (name, row, here) in states)
        {
            var copy = name == "departed, taken";
            Decision[] orders = [TenantRules.Suspend(row), TenantRules.RequestOffboarding(row, null), TenantRules.ApproveOffboarding(row, "rita", "ada", 30, Now)];
            foreach (var (order, n) in orders.Select((o, n) => (o, n)))
            {
                var aboutTheCopy = copy && n > 0;
                Assert.True(order.Kind == (here || aboutTheCopy ? ResultKind.Accepted : ResultKind.NotInForce), $"{name}, order {n}: {order.Kind}");
                Assert.Equal(!here && !aboutTheCopy, order.EventKind!.EndsWith("-not-in-force", StringComparison.Ordinal));
                if (aboutTheCopy)
                {
                    Assert.Contains("about the copy that is left here, not about the tenant, which is at site-b", order.Reason);
                }
                else if (here && row.State == TenantStates.Arriving)
                {
                    Assert.Contains("it may be open there: order it there too", order.Reason);
                }
            }
        }
    }

    /// <summary>A request for the tenant is never approved as one for the copy, nor the other way round.</summary>
    [Fact]
    public void ARequest_IsApprovedOnlyForWhatItWasMade()
    {
        (string, string)[] before = [(EventKinds.OffboardingRequestedNotInForce, "rita"), (EventKinds.Departed, "omar"), (EventKinds.OffboardingRequested, "old")];
        Assert.Equal("rita", TenantRules.OpenRequestSubject(Departed(), before));
        Assert.Null(TenantRules.OpenRequestSubject(DepartedAndTaken(), [(EventKinds.TakenReceived, "omar"), .. before]));
        Assert.Equal("ada", TenantRules.OpenRequestSubject(DepartedAndTaken(), [(EventKinds.OffboardingRequested, "ada"), (EventKinds.TakenReceived, "omar"), .. before]));
        Assert.Null(TenantRules.OpenRequestSubject(Departed(), before[1..]));
        Assert.Null(TenantRules.OpenRequestSubject(RefusedRow(), [(EventKinds.ArrivalRefused, "omar"), (EventKinds.OffboardingRequested, "rita")]));
    }

    [Theory] // the mark of the departure, the mark of the target's row, and what opens
    [InlineData(ClosedMarks.None, ClosedMarks.None, TenantStates.Provisioning)]
    [InlineData(ClosedMarks.Suspended, ClosedMarks.None, TenantStates.Suspended)]
    [InlineData(ClosedMarks.None, ClosedMarks.Suspended, TenantStates.Suspended)]
    [InlineData(ClosedMarks.Offboarding, ClosedMarks.Suspended, TenantStates.Suspended)]
    public void ATenantOpensClosed_IfTheRecordOrTheRowSaysSo(string departure, string row, string state)
    {
        var arriving = row == ClosedMarks.None ? Arriving() : Do(Arriving(), TenantRules.Suspend(Arriving()));
        arriving = WithFiles(arriving);
        var accepted = Do(arriving, Accept(arriving, DepartureOf(Departed()) with { Closed = departure }));
        var highest = ClosedMarks.Highest(departure, row);
        Assert.Equal(highest, MoveRecord.Parse(accepted.HubMove!.Paper!).Closed); // `taken` carries it back

        var opened = Stored(accepted);

        Assert.Equal(state, opened.State);
        Assert.Equal(highest == ClosedMarks.Offboarding, opened.HeldPurge is not null); // its date is not known here: a person confirms
        Assert.Equal(highest, opened.HubMove?.Mark ?? ClosedMarks.None);
        if (highest == ClosedMarks.Suspended)
        {
            Assert.Equal(TenantStates.Provisioning, Do(opened, TenantRules.Resume(opened, [(EventKinds.ArrivalOpened, "omar")], "omar")).State);
        }
    }

    [Fact]
    public void ARefusal_CarriesTheMarkBack_AndTheSourceAddsItsOwn()
    {
        var arriving = Do(Arriving(), TenantRules.Suspend(Arriving()));
        var refused = Do(arriving, TenantRules.Refuse(arriving, null, Records.B));
        var paper = MoveRecord.Parse(refused.HubMove!.Paper!);
        Assert.Equal(ClosedMarks.Suspended, paper.Closed);

        string Shown(Tenant row, MoveRecord refusal) => Do(row, TenantRules.TakeBack(row, refusal, null, Records.A, Now)).HubMove!.Mark;
        Assert.Equal(ClosedMarks.None, Shown(Departed(), Records.Refused())); // suspended, and nobody ordered it
        Assert.Equal(ClosedMarks.Suspended, Shown(Departed(), paper));
        Assert.Equal(ClosedMarks.Suspended, Shown(Departed(ClosedMarks.Suspended), Records.Refused()));
    }

    [Fact]
    public void CallingOff_LeavesTheTenantClosed_IfSomebodyOrderedIt()
    {
        Assert.Equal(TenantStates.Provisioning, Do(Departing(), TenantRules.CallOffMove(Departing())).State);
        var ordered = Departing(ClosedMarks.Suspended);
        Assert.Equal(TenantStates.Suspended, Do(ordered, TenantRules.CallOffMove(ordered)).State);
        var gone = Departing() with { DataGone = TenantData.Gone };
        Assert.Equal(TenantStates.Suspended, Do(gone, TenantRules.CallOffMove(gone)).State);
        foreach (var row in new[] { Ready(), Arriving(), RefusedRow() })
        {
            Refused(TenantRules.CallOffMove(row));
        }
    }

    [Fact]
    public void NoOtherRequest_ChangesATenantInAMove()
    {
        foreach (var row in new[] { Departing(), Departed(), DepartedAndTaken(), Prepared(), Arriving(), Accepted(), RefusedRow() })
        {
            Refused(TenantRules.Resume(row, [(EventKinds.Suspended, "omar")], "omar"));
            Refused(TenantRules.ChangeTier(row, Tiers.Premium, row.Cluster));
            Refused(TenantRules.ChangeRing(row, Rings.Early));
            Refused(TenantRules.ChangeCluster(row));
            Refused(TenantRules.ConfirmPurge(row, row.Generation, NoEvents, 0, Now));
            Refused(TenantRules.RequestPurgeWithdrawal(row, row.Generation, NoEvents, "rita"));
            Refused(TenantRules.RecordDataRestore(row with { DataGone = TenantData.Gone }, row.Generation));
        }
    }

    [Fact]
    public void TheFile_OfEachState_IsClosed_AndSaysWhichStop()
    {
        string File(Tenant row) => GitCliWriter.Render(OutboxProcessor.SpecOf(row));
        var arrival = $"arrival: {{\"generation\": 2, \"publicKey\": \"{Records.Key}\"}}\nencryptedColumns: \"public.orders.card\"\n";
        Assert.EndsWith($"lifecycle: \"active\"\nmove: \"departing\"\nstop: 1\n{arrival}", File(Departing()));
        Assert.EndsWith($"lifecycle: \"suspended\"\nmove: \"departing\"\nstop: 1\n{arrival}", File(Departing(ClosedMarks.Suspended)));
        Assert.EndsWith("lifecycle: \"suspended\"\nmove: \"departed\"\nstop: 1\n", File(Stored(Departed())));
        Assert.Equal(File(Departing()), File(Departed())); // until the departure is stored nobody reads that it left
        Assert.EndsWith($"lifecycle: \"suspended\"\nmove: \"refused\"\noldCopy: true\narrivalChart: \"{Records.Build}\"\n", File(RefusedRow()));
        Assert.EndsWith("lifecycle: \"active\"\nstop: 1\n", File(Do(Departing(), TenantRules.CallOffMove(Departing())))); // the password of that stop is still to be taken back
        Assert.Equal("tenant(acme): move departing", GitCliWriter.Message("acme", File(Departing()), File(Ready())));
        Assert.Equal("tenant(acme): move departed", GitCliWriter.Message("acme", File(Stored(Departed())), File(Departed())));
        Assert.Equal("tenant(acme): move ended", GitCliWriter.Message("acme", File(Ready()), File(Departing())));
        Assert.Equal("tenant(acme): move ended", GitCliWriter.Message("acme", File(Ready() with { State = TenantStates.Suspended }), File(Departed())));
        Assert.Equal("tenant(acme): move arriving", GitCliWriter.Message("acme", File(Arriving()), null));
        Assert.Equal("tenant(acme): purge", GitCliWriter.Message("acme", File(Ready() with { State = TenantStates.Deleting }), File(Departed())));
        Assert.EndsWith($"lifecycle: \"active\"\narrival: {{\"generation\": 2, \"publicKey\": \"{Records.Key}\"}}\nrehearsal: {{\"stop\": 1}}\nencryptedColumns: \"public.orders.card\"\n", File(Do(Ready(), Rehearse(Ready()))));
        TenantSpec stop = OutboxProcessor.SpecOf(Departing()), files = OutboxProcessor.SpecOf(WithFiles()), rehearsed = OutboxProcessor.SpecOf(Do(Ready(), Rehearse(Ready())));
        var hex = new string('c', 64);
        foreach (var bad in new[]
        {
            OutboxProcessor.SpecOf(RefusedRow()) with { OfHubs = new(OldCopy: true) }, OutboxProcessor.SpecOf(RefusedRow()) with { Move = TenantRules.Prepared },
            files with { OfHubs = files.OfHubs! with { OldCopy = true } }, stop with { Move = null, OfHubs = new(OldCopy: true) }, stop with { Move = TenantRules.Prepared, OfHubs = new(OldCopy: true) },
            stop with { Lifecycle = Lifecycle.Purge }, stop with { OfHubs = null }, stop with { OfHubs = stop.OfHubs! with { Stop = 0 } }, stop with { OfHubs = stop.OfHubs! with { Arrival = null } },
            stop with { OfHubs = stop.OfHubs! with { Copied = new(hex, 1, 1) } }, stop with { OfHubs = stop.OfHubs! with { Rehearsal = new(null, null, 1) } }, stop with { OfHubs = stop.OfHubs! with { EncryptedColumns = "x" } },
            stop with { Tier = "premium", Ring = "premium" }, OutboxProcessor.SpecOf(Stored(Departed())) with { Lifecycle = Lifecycle.Active },
            files with { OfHubs = files.OfHubs! with { ArrivalChart = null } }, files with { OfHubs = files.OfHubs! with { Copied = new("abc", 1, 1) } }, files with { OfHubs = files.OfHubs! with { Copied = new(hex, null, 1) } },
            files with { OfHubs = files.OfHubs! with { Rehearsal = files.OfHubs.Copied } }, rehearsed with { Lifecycle = Lifecycle.Suspended }, rehearsed with { OfHubs = rehearsed.OfHubs! with { Rehearsal = new(null, 1, 1) } },
        })
        {
            Assert.Throws<ArgumentException>(() => GitCliWriter.Render(bad));
        }
    }
}

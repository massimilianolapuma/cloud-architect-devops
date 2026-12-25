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
    private static readonly ArrivalPlan Plan = new("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-b", Records.A, 1, Records.Build);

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

    private static MoveJob InJob(int generation = 2, string data = "data", bool? open = true, string mode = MoveJobModes.In, string? source = null) =>
        new($"move-acme--{mode}-{generation}", "acme", generation, mode, null, true, new(Source: source ?? Records.Copied().Result, Lists: Records.ListsOf(data), FieldsOpen: open));

    private static MoveJob PairJob(int generation = 2, string? key = null) => new("move-acme--pair", "acme", generation, MoveJobModes.Pair, null, true, new(PublicKey: key ?? Records.Key));

    // ---- the rows of a move that goes well, each made by the rules themselves

    private static Tenant Departing(string mark = ClosedMarks.None)
    {
        var row = Do(Ready(), TenantRules.StopForMove(Ready(), NoEvents));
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

    private static Decision Accept(Tenant row, MoveRecord? departure = null, MoveRecord? refusal = null, MoveJob[]? jobs = null) =>
        TenantRules.Accept(row, departure ?? DepartureOf(Departed()), refusal, jobs ?? [InJob()], Records.B);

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
        Assert.Equal((TenantStates.Provisioning, 2, null), (open.State, open.Generation, open.HubMove));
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
        var again = Do(called, TenantRules.StopForMove(called, NoEvents));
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

    private static (MoveRecord? Record, Decision? Refused) Say(Tenant? row, MadeIn madeIn, MoveJob[]? jobs = null, MoveRecord? arrival = null, (string, string)[]? events = null) =>
        TenantRules.CopiedOf(row, events ?? NoEvents, madeIn, arrival ?? Records.Arrival(), jobs ?? [OutJob()], Records.A);

    [Fact]
    public void Copied_OfAStop_OnlyOfThisStop_AndWithItsJob()
    {
        Assert.Equal(Records.Copied(), Say(Departing(), MadeIn.Stop(1)).Record);
        Assert.Equal(ClosedMarks.Suspended, Say(Departing(ClosedMarks.Suspended), MadeIn.Stop(1)).Record!.Closed);

        var again = Do(Ready() with { HubMove = new HubMove { Stop = 1 } }, TenantRules.StopForMove(Ready() with { HubMove = new HubMove { Stop = 1 } }, NoEvents));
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
        Refused(TenantRules.CopiedOf(Departing(), NoEvents, MadeIn.Stop(1), null, [OutJob()], Records.A).Refused!);
        Refused(Say(Departing(), MadeIn.Stop(1), arrival: Records.Arrival(source: Records.C)).Refused!);
        Refused(Say(Departing() with { Generation = 2 }, MadeIn.Stop(1), [OutJob(generation: 2)]).Refused!);
        Refused(Say(Departing() with { DataGone = TenantData.Unknown }, MadeIn.Stop(1)).Refused!);
        Assert.Equal(ResultKind.NotFound, Say(null, MadeIn.Stop(1)).Refused!.Kind);
    }

    [Fact]
    public void Copied_OfARehearsal_WhileTheTenantWorks_AndCountedApart()
    {
        var row = Do(Ready(), TenantRules.StartRehearsal(Ready(), NoEvents));
        Assert.Equal((TenantStates.Ready, 0, 1), (row.State, row.HubMove!.Stop, row.HubMove.Rehearsal));
        MoveJob[] jobs = [OutJob(mode: MoveJobModes.Rehearsal)];
        Assert.Equal(Records.CopiedInRehearsal(), Say(row, MadeIn.RehearsalRun(1), jobs).Record);
        Refused(Say(row, MadeIn.RehearsalRun(2), jobs).Refused!);
        Refused(Say(Ready(), MadeIn.RehearsalRun(1), jobs).Refused!); // none runs
        Assert.Contains("no Job", Refused(Say(row, MadeIn.RehearsalRun(1), [OutJob()]).Refused!)); // the result of a stop, for a rehearsal
        Assert.Contains("something else", Refused(Say(row, MadeIn.RehearsalRun(1), [jobs[0] with { Result = new(Line: Records.Line()) }]).Refused!));
        Assert.Contains("not in stop", Refused(Say(row, MadeIn.Stop(1), jobs).Refused!));

        var second = Do(row, TenantRules.StartRehearsal(row, NoEvents));
        Refused(Say(second, MadeIn.RehearsalRun(1), jobs).Refused!);
        Assert.Equal((1, 2, false), (Do(second, TenantRules.StopForMove(second, NoEvents)).HubMove! is var stopped ? (stopped.Stop, stopped.Rehearsal, stopped.Rehearsing) : default));
        Refused(TenantRules.EndRehearsal(Ready()));
        Assert.False(Do(row, TenantRules.EndRehearsal(row)).HubMove!.Rehearsing);

        var suspended = Ready() with { State = TenantStates.Suspended };
        Do(suspended, TenantRules.StartRehearsal(suspended, [(EventKinds.Suspended, "omar")]));
        Refused(TenantRules.StartRehearsal(suspended, [(EventKinds.OffboardingApproved, "rita")]));
        Refused(TenantRules.StartRehearsal(suspended with { DataGone = TenantData.Gone }, [(EventKinds.Suspended, "omar")]));
        foreach (var other in new[] { Departing(), Departed(), Arriving(), RefusedRow(), Ready() with { State = TenantStates.Provisioning } })
        {
            Refused(TenantRules.StartRehearsal(other, NoEvents));
        }
    }

    [Fact]
    public void Copied_AtTheTarget_ForThisArrival_TheHighestStop_AndNothingOpens()
    {
        var row = WithFiles();
        Assert.Equal((TenantStates.Arriving, Records.Copied().Result, 1, 1), (row.State, row.HubMove!.Copied, row.HubMove.CopiedStop, row.HubMove.Left));
        Assert.Equal(Lifecycle.Suspended, OutboxProcessor.SpecOf(row).Lifecycle);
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
            Refused(TenantRules.StopForMove(Ready() with { State = TenantStates.Suspended, DataGone = data }, [(EventKinds.Suspended, "omar")]));
        }
    }

    [Fact]
    public void Stop_FromReadyOrASuspensionByAnOperator_AndFromNothingElse()
    {
        var suspended = Ready() with { State = TenantStates.Suspended };
        (string, string)[] byOperator = [(EventKinds.Suspended, "omar")];
        Assert.Equal(ClosedMarks.Suspended, Do(suspended, TenantRules.StopForMove(suspended, byOperator)).HubMove!.Mark);
        Refused(TenantRules.StopForMove(suspended, [(EventKinds.OffboardingApproved, "rita")]));
        Refused(TenantRules.StopForMove(suspended with { PurgeAfter = Now }, byOperator));
        Refused(TenantRules.StopForMove(suspended with { HeldPurge = new(1, Now, "x") }, byOperator));
        Refused(TenantRules.StopForMove(suspended with { MovePhase = MovePhases.Retire }, byOperator));
        foreach (var state in new[] { TenantStates.Provisioning, TenantStates.Failed, TenantStates.Migrating, TenantStates.Deleting, TenantStates.Deleted })
        {
            Refused(TenantRules.StopForMove(Ready() with { State = state }, NoEvents));
        }
        foreach (var row in new[] { Departing(), Departed(), Arriving(), RefusedRow() })
        {
            Refused(TenantRules.StopForMove(row, NoEvents));
        }
        Assert.Equal(ResultKind.NotFound, TenantRules.StopForMove(null, NoEvents).Kind);
    }

    // ---- what a rule of this hub knows and no record carries

    /// <summary>At this hub the person who recorded a restore does not open the tenant. The target would not know who that is.</summary>
    [Fact]
    public void ATenantWhoseRestoreNobodyElseConfirmed_DoesNotMove()
    {
        var row = Ready() with { State = TenantStates.Suspended };
        (string, string)[] restored = [(EventKinds.DataRestored, "rita"), (EventKinds.PurgeWithdrawn, "ada")];
        var why = Refused(TenantRules.StopForMove(row, restored));
        Assert.Contains("rita recorded a restore", why);
        Assert.Contains("another person resumes it here first", why);
        Refused(TenantRules.StopForMove(row, [(EventKinds.Suspended, "omar"), (EventKinds.Resumed, "omar"), .. restored])); // not seen ready again: rita is still kept from opening it here

        Do(Ready(), TenantRules.StopForMove(Ready(), [(EventKinds.Ready, "tenant-manager"), (EventKinds.Resumed, "omar"), .. restored]));
        Do(row, TenantRules.StopForMove(row, [(EventKinds.Suspended, "omar"), (EventKinds.Ready, "tenant-manager"), (EventKinds.Resumed, "omar"), .. restored]));
    }

    [Fact]
    public void AnOpenRequestOfOnePerson_IsAnsweredBeforeTheTenantLeaves()
    {
        (string, string)[] asked = [(EventKinds.OffboardingRequested, "rita")];
        Assert.Contains("rita asked to offboard", Refused(TenantRules.StopForMove(Ready(), asked)));
        Assert.Contains("rita asked to offboard", Refused(Depart(Departing(), events: asked)));
        Assert.Equal(EventKinds.OffboardingRequestWithdrawn, TenantRules.WithdrawOffboardingRequest(Ready(), asked).EventKind);
        Refused(TenantRules.WithdrawOffboardingRequest(Ready(), NoEvents));

        (string, string)[] withdrawn = [(EventKinds.OffboardingRequestWithdrawn, "ada"), .. asked];
        Assert.Null(TenantRules.OpenRequestSubject(Ready(), withdrawn));
        Do(Ready(), TenantRules.StopForMove(Ready(), withdrawn));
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
        var row = Departing() with { Generation = 2 };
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
        Assert.Contains("no `departure`", Refused(TenantRules.Accept(WithFiles(), null, null, [InJob()], Records.B)));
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
        Assert.Contains("no Job", Refused(Accept(WithFiles(), jobs: [InJob() with { Result = new(Lists: Records.ListsOf(), FieldsOpen: true) }])));
        var later = WithFiles(WithFiles(), Records.Copied(2));
        Assert.Contains("names other files", Refused(Accept(later))); // the departure of stop 1, and the files of stop 2
        var departure = DepartureOf(Departed()) with { Result = Records.Copied(2).Result };
        Assert.Contains("no Job", Refused(Accept(later, departure))); // the Job here still speaks of the files of stop 1
        Do(later, Accept(later, departure, jobs: [InJob(), InJob(source: Records.Copied(2).Result)]));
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
            Assert.EndsWith($"lifecycle: \"suspended\"\nmove: \"prepared\"\nchart: \"{Records.Build}\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        }
        Assert.EndsWith($"lifecycle: \"suspended\"\nmove: \"arriving\"\nchart: \"{Records.Build}\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Arriving())));
        foreach (var row in new[] { WithFiles(), Accepted() })
        {
            Assert.EndsWith($"move: \"arriving\"\nchart: \"{Records.Build}\"\nsourceGeneration: 1\ncopied: \"{Records.Copied().Result}\"\nsourceStop: 1\n", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        }
        Assert.EndsWith($"sourceGeneration: 1\nrehearsal: \"{Records.CopiedInRehearsal().Result}\"\nrehearsalRun: 2\n", GitCliWriter.Render(OutboxProcessor.SpecOf(WithFiles(copied: Records.CopiedInRehearsal(2)))));
        Assert.EndsWith("lifecycle: \"active\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Stored(Accepted()))));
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

    /// <summary>The database of the copy has the name that the new one needs, and nobody would delete it any more.</summary>
    [Fact]
    public void AReturn_WaitsUntilTheOldCopyIsPurged_AndSeenGone()
    {
        var back = Plan with { From = Records.B, SourceGeneration = 2 };
        var row = DepartedAndTaken();
        Assert.Contains("not purged", Refused(TenantRules.Arrive(row, back, Records.A, Now)));

        Assert.Contains("nobody asked", Refused(TenantRules.EndCopyGrace(row, 1, "ada", Now)));
        var asked = Do(row, TenantRules.AskCopyGraceEnd(row, 1, "rita", "the tenant returns, ticket 9"));
        Refused(TenantRules.AskCopyGraceEnd(asked, 1, "ada", "again"));
        Assert.Equal(ResultKind.SameSubject, TenantRules.EndCopyGrace(asked, 1, "rita", Now).Kind);
        Refused(TenantRules.EndCopyGrace(asked, 2, "ada", Now));
        var ends = TenantRules.EndCopyGrace(asked, 1, "ada", Now);
        Assert.Contains("not about the tenant, which is at site-b", ends.Reason);
        Assert.Equal(("rita", "the tenant returns, ticket 9"), ((string?)ends.Detail!["askedBy"], (string?)ends.Detail["reason"]));
        var ended = Do(asked, ends);
        Refused(TenantRules.Arrive(ended, back, Records.A, Now)); // the date has come, and the copy is still there
        var deleting = Do(ended, TenantRules.StartPurgeAfterMove(ended, Now));
        Refused(TenantRules.Arrive(deleting, back, Records.A, Now));
        Assert.Equal(3, Do(null, TenantRules.Arrive(deleting.MoveTo(TenantStates.Deleted, null, Now), back, Records.A, Now)).Generation);
    }

    [Fact]
    public void TheGraceOfACopy_EndsForNoOtherTenant()
    {
        foreach (var row in new[] { Ready(), Ready() with { State = TenantStates.Suspended, PurgeAfter = Now.AddDays(30) }, Departing(), Departed(), Arriving(), RefusedRow() })
        {
            Refused(TenantRules.AskCopyGraceEnd(row, row.Generation, "rita", "x"));
            Refused(TenantRules.EndCopyGrace(row, row.Generation, "ada", Now));
        }
        Assert.Equal(ResultKind.NotFound, TenantRules.AskCopyGraceEnd(null, 1, "rita", "x").Kind);
        Refused(TenantRules.AskCopyGraceEnd(DepartedAndTaken(), 2, "rita", "x"));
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
        Assert.Contains("no number is left", Refused(TenantRules.StopForMove(row, NoEvents)));
        Assert.Contains("no number is left", Refused(TenantRules.StartRehearsal(row, NoEvents)));
        Do(Ready(), TenantRules.StopForMove(Ready(), NoEvents, 999_999_999));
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
        Assert.Null(Why(Records.B, "acme", Ready(2) with { State = TenantStates.Deleted }, first)); // it arrived, and was deleted here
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
                Refused(TenantRules.ArrivalSeenGone(ended, null));
                Refused(TenantRules.ArrivalSeenGone(ended, false));
                Do(null, TenantRules.Arrive(Do(ended, TenantRules.ArrivalSeenGone(ended, true)), Plan, Records.B, Now));
            }
        }
        Refused(TenantRules.EndArrival(Arriving(), Records.Refused(3), Records.B));
        Refused(TenantRules.EndArrival(Stored(Accepted()), Records.Emergency(), Records.B));
        Refused(TenantRules.EndArrival(Ready(2), Records.Emergency(), Records.B));
    }

    // ---- "The answer to one move is stored before the next move of that tenant begins"

    [Fact]
    public void TheNextMove_WaitsForTheAnswerToTheLast()
    {
        Assert.Contains("not in the store yet", Refused(TenantRules.Arrive(RefusedRow(), Plan, Records.B, Now)));
        var refused = Stored(RefusedRow());
        Refused(TenantRules.Arrive(refused, Plan, Records.B, Now));
        Assert.Equal(3, Do(null, TenantRules.Arrive(Do(refused, TenantRules.ArrivalSeenGone(refused, true)), Plan, Records.B, Now)).Generation);
        Refused(TenantRules.ArrivalSeenGone(Arriving(), true));
        Assert.Contains("no answer", Refused(TenantRules.Arrive(Departed(), Plan with { From = Records.B }, Records.A, Now)));
        Refused(TenantRules.StopForMove(Accepted(), NoEvents)); // `taken` is not stored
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
        Refused(TenantRules.StopForMove(ended, [(EventKinds.OffboardingApproved, "ada")]));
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
        Assert.EndsWith("lifecycle: \"suspended\"\nmove: \"departing\"\nstop: 1\n", File(Departing()));
        Assert.EndsWith("lifecycle: \"suspended\"\nmove: \"departed\"\nstop: 1\n", File(Departed()));
        Assert.EndsWith("lifecycle: \"suspended\"\nmove: \"refused\"\n", File(RefusedRow()));
        Assert.Equal("tenant(acme): move departing", GitCliWriter.Message("acme", File(Departing()), File(Ready())));
        Assert.Equal("tenant(acme): move departed", GitCliWriter.Message("acme", File(Departed()), File(Departing())));
        Assert.Equal("tenant(acme): move ended", GitCliWriter.Message("acme", File(Ready()), File(Departing())));
        Assert.Equal("tenant(acme): move ended", GitCliWriter.Message("acme", File(Ready() with { State = TenantStates.Suspended }), File(Departed())));
        Assert.Equal("tenant(acme): move arriving", GitCliWriter.Message("acme", File(Arriving()), null));
        Assert.Equal("tenant(acme): purge", GitCliWriter.Message("acme", File(Ready() with { State = TenantStates.Deleting }), File(Departed())));
        Assert.EndsWith("lifecycle: \"active\"\nrehearsalRun: 1\n", File(Do(Ready(), TenantRules.StartRehearsal(Ready(), NoEvents))));
        var spec = OutboxProcessor.SpecOf(Departing());
        foreach (var bad in new[] { spec with { Lifecycle = Lifecycle.Active }, spec with { Stop = null }, spec with { Stop = 0 }, spec with { Chart = Records.Build }, spec with { Move = null }, spec with { Move = "arriving" }, spec with { RehearsalRun = 1 }, spec with { Files = new(1, Records.Hash, 1, null, null) },
            OutboxProcessor.SpecOf(WithFiles()) with { Files = new(1, Records.Hash, null, null, null) }, OutboxProcessor.SpecOf(WithFiles()) with { Files = new(1, null, null, null, null) } })
        {
            Assert.Throws<ArgumentException>(() => GitCliWriter.Render(bad));
        }
    }
}

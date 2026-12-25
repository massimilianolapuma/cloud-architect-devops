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

    private static MoveJobResult Closed(string data = "", int? pods = 0, int? sessions = 0, bool? logins = true) =>
        new(pods, sessions, logins, null, data.Length > 0 ? data : Records.Hash, Records.OtherHash);

    private static MoveJob OutJob(int stop = 1, int generation = 1, string mode = MoveJobModes.Out, bool succeeded = true, MoveJobResult? result = null, string tenant = "acme") =>
        new($"move-{tenant}--{mode}-{stop}", tenant, generation, mode, stop, succeeded, result ?? Closed());

    private static MoveJob InJob(int generation = 2, string data = "", bool? open = true, string mode = MoveJobModes.In) =>
        new($"move-acme--{mode}-{generation}", "acme", generation, mode, null, true, new(null, null, null, open, data.Length > 0 ? data : Records.Hash, Records.OtherHash));

    // ---- the rows of a move that goes well, each made by the rules themselves

    private static Tenant Departing(string mark = ClosedMarks.None)
    {
        var row = Do(Ready(), TenantRules.StopForMove(Ready(), NoEvents));
        return mark == ClosedMarks.None ? row : Do(row, TenantRules.Suspend(row));
    }

    private static Decision Depart(Tenant row, MoveRecord? arrival = null, MoveJob[]? jobs = null) =>
        TenantRules.Depart(row, arrival ?? Records.Arrival(), jobs ?? [OutJob()], Records.Build, Records.A);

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
        return Stored(Do(row, TenantRules.GiveArrivalKey(row, Records.Key, Records.B)));
    }

    private static Decision Accept(Tenant row, MoveRecord? departure = null, MoveRecord? refusal = null, MoveJob[]? jobs = null) =>
        TenantRules.Accept(row, departure ?? DepartureOf(Departed()), refusal, jobs ?? [InJob()], Records.B);

    private static Tenant Accepted(Tenant? arriving = null) => Do(arriving ?? Arriving(), Accept(arriving ?? Arriving()));

    private static Tenant RefusedRow() => Do(Arriving(), TenantRules.Refuse(Arriving(), null, Records.B));

    [Fact]
    public void TheWholeWay()
    {
        var source = Departed();
        Assert.Equal((TenantStates.Departed, 1, 2, Records.B), (source.State, source.Generation, source.HubMove!.HubGeneration, source.HubMove.Hub));
        var departure = DepartureOf(source);
        Assert.Equal((1, Records.Build, TenantRules.HashOfLists(Records.Hash, Records.OtherHash)), (departure.Left, departure.Build, departure.Lists));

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
        Assert.Equal(ResultKind.NotFound, TenantRules.Depart(null, Records.Arrival(), [OutJob()], Records.Build, Records.A).Kind);
        Do(Departing(), Depart(Departing()));
    }

    [Fact]
    public void Departure_OnlyWithTheListsOfThisStop()
    {
        var called = Do(Departing(), TenantRules.CallOffMove(Departing())) with { State = TenantStates.Ready };
        var again = Do(called, TenantRules.StopForMove(called, NoEvents));
        Assert.Equal(2, again.HubMove!.Stop);

        Assert.Contains("no Job", Refused(Depart(again, jobs: [OutJob(stop: 1)]))); // a resume threw them away
        Do(again, Depart(again, jobs: [OutJob(stop: 1, result: Closed(Records.OtherHash)), OutJob(stop: 2)]));
        foreach (var other in new[] { OutJob(generation: 2), OutJob(tenant: "acme-move"), OutJob(succeeded: false), OutJob(mode: MoveJobModes.Rehearsal), OutJob(mode: MoveJobModes.In), OutJob() with { Stop = null }, OutJob() with { Mode = null } })
        {
            Assert.Contains("no Job", Refused(Depart(Departing(), jobs: [other])));
        }
        Assert.Contains("no Job", Refused(Depart(Departing(), jobs: [])));
        Assert.Contains("different lists", Refused(Depart(Departing(), jobs: [OutJob(), OutJob(result: Closed(Records.OtherHash))])));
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

    /// <summary>The Job fails when something is open. The service reads what it says too, and an answer that is missing is not a zero.</summary>
    [Fact]
    public void Lists_CountOnly_IfTheJobSawNoPod_NoSession_AndClosedLogins()
    {
        foreach (var result in new[] { Closed(pods: 1), Closed(pods: null), Closed(sessions: 1), Closed(sessions: null), Closed(logins: false), Closed(logins: null) })
        {
            Assert.Contains("all was closed", Refused(Depart(Departing(), jobs: [OutJob(result: result)])));
        }
        foreach (var result in new[] { Closed("sha256:short"), Closed() with { DataList = null }, Closed() with { KeysList = null } })
        {
            Assert.Contains("cannot be read", Refused(Depart(Departing(), jobs: [OutJob(result: result)])));
        }
        Assert.Contains("cannot be read", Refused(Depart(Departing(), jobs: [OutJob() with { Result = null }])));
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
        Assert.Contains("no `arrival`", Refused(TenantRules.Depart(Departing(), null, [OutJob()], Records.Build, Records.A)));
        var row = Departing() with { Generation = 2 };
        Assert.Contains("not above", Refused(Depart(row, jobs: [OutJob(generation: 2)])));
        Do(row, Depart(row, Records.Arrival(3), [OutJob(generation: 2)]));
        Refused(Depart(Departing(), Records.Arrival(source: Records.C)));
        Refused(Depart(Departing(), Records.Arrival(id: "acme-move")));
        Refused(Depart(Departing(), Records.Arrival() with { Env = "test" }));
        Refused(Depart(Departing(), Records.Departure()));
        Assert.Contains("which build", Refused(TenantRules.Depart(Departing(), Records.Arrival(), [OutJob()], null, Records.A)));
    }

    // ---- "The target accepts only a departure for itself, for the generation, build and lists that it has, once every encrypted field opens with its own key"

    [Fact]
    public void Acceptance_OnlyOfThisDeparture()
    {
        var right = DepartureOf(Departed());
        Assert.Contains("no `departure`", Refused(TenantRules.Accept(Arriving(), null, null, [InJob()], Records.B)));
        foreach (var other in new[]
        {
            right with { Target = Records.C }, right with { Source = Records.C }, right with { Generation = 3 }, right with { Tenant = "acme-move" }, right with { Env = "test" },
            right with { Build = Records.OtherBuild }, right with { Build = null }, right with { Lists = Records.Hash }, right with { Lists = null }, Records.Arrival(),
        })
        {
            Refused(Accept(Arriving(), other));
        }
        Do(Arriving(), Accept(Arriving(), right));
    }

    [Fact]
    public void Acceptance_OnlyWithTheListsOfTheLoadedData_AndFieldsThatOpen()
    {
        Assert.Contains("not those of the departure", Refused(Accept(Arriving(), jobs: [InJob(data: Records.OtherHash)])));
        Assert.Contains("encrypted field", Refused(Accept(Arriving(), jobs: [InJob(open: false)])));
        Assert.Contains("encrypted field", Refused(Accept(Arriving(), jobs: [InJob(open: null)])));
        Assert.Contains("no Job", Refused(Accept(Arriving(), jobs: [])));
        Assert.Contains("no Job", Refused(Accept(Arriving(), jobs: [InJob(generation: 3), InJob(mode: MoveJobModes.Rehearsal), InJob(mode: MoveJobModes.Out)])));
    }

    // ---- "No product before `taken` is stored: until then the file says `arriving`"

    [Fact]
    public void UntilTakenIsStored_TheFileSaysArriving_AndNothingIsMadeBeforeArrivalIs()
    {
        var prepared = Prepared();
        Assert.False(TenantRules.HasFile(prepared));
        var keyed = Do(prepared, TenantRules.GiveArrivalKey(prepared, Records.Key, Records.B));
        Assert.False(TenantRules.HasFile(keyed));
        Assert.Throws<ArgumentException>(() => OutboxProcessor.SpecOf(keyed));

        foreach (var row in new[] { Arriving(), Accepted() })
        {
            Assert.True(TenantRules.HasFile(row));
            Assert.EndsWith($"lifecycle: \"suspended\"\nmove: \"arriving\"\nchart: \"{Records.Build}\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(row)));
        }
        Assert.EndsWith("lifecycle: \"active\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Stored(Accepted()))));
        Refused(TenantRules.RecordStored(Accepted(), Records.Taken(3).Render(), Now)); // another paper than the row's
        Refused(TenantRules.RecordStored(Ready(), Records.Taken().Render(), Now));
        Refused(TenantRules.RecordStored(prepared, "", Now));
        Refused(Accept(keyed)); // `arrival` is not stored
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
        Assert.Equal(3, Do(null, TenantRules.Arrive(DepartedAndTaken(), Plan with { From = Records.B, SourceGeneration = 2 }, Records.A, Now)).Generation); // a return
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
            Assert.Contains("has ended", Refused(Accept(Arriving(), refusal: refusal)));
            foreach (var row in new[] { Arriving(), Accepted(), RefusedRow(), Prepared() })
            {
                var ended = Do(row, TenantRules.EndArrival(row, refusal, Records.B));
                Assert.Equal((TenantStates.Refused, true, false), (ended.State, ended.HubMove!.Stored, ended.HubMove.Accepted));
                Do(null, TenantRules.Arrive(ended, Plan, Records.B, Now));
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
        Assert.Equal(3, Do(null, TenantRules.Arrive(Stored(RefusedRow()), Plan, Records.B, Now)).Generation);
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
        foreach (var (row, hub) in new[] { (Departed(), Records.B), (RefusedRow(), Records.A) })
        {
            var decision = TenantRules.Suspend(row);
            Assert.Equal((ResultKind.NotInForce, true), (decision.Kind, decision.Writes));
            Assert.Contains($"not in force at {hub}", decision.Reason);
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

    [Theory] // the mark of the departure, the mark of the target's row, and what opens
    [InlineData(ClosedMarks.None, ClosedMarks.None, TenantStates.Provisioning)]
    [InlineData(ClosedMarks.Suspended, ClosedMarks.None, TenantStates.Suspended)]
    [InlineData(ClosedMarks.None, ClosedMarks.Suspended, TenantStates.Suspended)]
    [InlineData(ClosedMarks.Offboarding, ClosedMarks.Suspended, TenantStates.Suspended)]
    public void ATenantOpensClosed_IfTheRecordOrTheRowSaysSo(string departure, string row, string state)
    {
        var arriving = row == ClosedMarks.None ? Arriving() : Do(Arriving(), TenantRules.Suspend(Arriving()));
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
        var spec = OutboxProcessor.SpecOf(Departing());
        foreach (var bad in new[] { spec with { Lifecycle = Lifecycle.Active }, spec with { Stop = null }, spec with { Stop = 0 }, spec with { Chart = Records.Build }, spec with { Move = null }, spec with { Move = "arriving" } })
        {
            Assert.Throws<ArgumentException>(() => GitCliWriter.Render(bad));
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Observer;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Moves;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// The logins of a tenant's releases (ADR 0014): who may ask for which list and when, and that no login that exists is
/// ever missing in a file, whatever comes in between.
/// </summary>
public sealed class TenantLoginsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly Audit Olga = new("olga", "r");
    private static readonly LoginList Owner = ["owner"];

    private static LoginList L(params string[] entries) => [.. entries];

    private readonly InMemoryTenantRegistry _registry = new();
    private readonly LoginsRequests _requests = new();

    private static Tenant Row(string state = TenantStates.Ready, LoginList? logins = null, LoginList? leave = null, string? phase = null, string tier = Tiers.Standard) =>
        new("acme", "Acme", TenantEnvironments.Prod, tier, "pool-a", state, 1, Now.AddHours(-1), phase)
        {
            Logins = logins, LoginsLeave = leave,
            HubMove = TenantStates.IsOfMove(state) ? new HubMove { Stop = 1, Hub = "site-b", HubGeneration = 2, Paper = "x", Stored = true, ArrivalGeneration = 2, ArrivalKey = "TUlJ", Build = Records.Build } : null,
        };

    private Tenant Saved => _registry.GetAsync("acme", default).Result!;

    private Task<RegistryResult> Ask(params string[] logins) => _registry.MoveAsync("acme", Olga, (t, _) => TenantRules.ChangeLogins(t, logins, operator_: true, onPlaceholder: false, _requests.New()), default);

    /// <summary>What the file names, whichever of the two fields.</summary>
    private static string[] Named(Tenant t) => OutboxProcessor.SpecOf(t) is var spec ? [.. (spec.Logins ?? Owner).Concat(spec.LoginsLeave ?? [])] : [];

    private static Decision Asks(Tenant? row, string role, string[] logins, bool placeholder = false) => TenantRules.ChangeLogins(row, logins, role == "operator", placeholder, "0a0a0a0a");

    // ---- R1: whatever closes a tenant names every login that exists

    /// <summary>
    /// 1.5 is asked to leave. A suspension, or an approved offboarding, comes before Argo CD read that file or while its Job
    /// runs, after the Job refused, or after the second file. 1.5 is in the file until a Job has cleared it.
    /// </summary>
    [Theory]
    [InlineData("before the Job", "suspension")]
    [InlineData("before the Job", "offboarding")]
    [InlineData("after its refusal", "suspension")]
    [InlineData("after its refusal", "offboarding")]
    [InlineData("after file 2", "suspension")]
    [InlineData("after file 2", "offboarding")]
    public async Task R1_AFileThatCloses_NamesEveryLoginThatExists(string when, string how)
    {
        _registry.Seed(Row(logins: ["1.7", "1.6", "1.5"]));
        Assert.Equal(ResultKind.Accepted, (await Ask("1.8", "1.7", "1.6")).Kind);
        string[] exist = ["1.8", "1.7", "1.6", "1.5"];
        Assert.Equal(exist, Named(Saved));
        if (when == "after its refusal")
        {
            // At a tenant that was being opened the refusal shows in the state too.
            _registry.Seed(Saved with { State = TenantStates.Failed });
        }
        if (when == "after file 2")
        {
            Assert.True(await _registry.SettleLoginsAsync(Saved, [], default));
            exist = ["1.8", "1.7", "1.6"]; // a Job took what 1.5 had: nothing is in the way of its removal, also in the closed state
        }

        var result = how == "suspension" ? await _registry.SuspendAsync("acme", Olga, default) : await Offboarded();

        Assert.Equal((ResultKind.Accepted, TenantStates.Suspended), (result.Kind, Saved.State));
        Assert.Equal(exist, Named(Saved));
        Assert.Equal(exist, Named(Saved with { State = TenantStates.Deleting }));
        Assert.Contains("lifecycle: \"suspended\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Saved)));

        async Task<RegistryResult> Offboarded()
        {
            await _registry.RequestOffboardingAsync("acme", new Audit("ann", "r"), default);
            return await _registry.ApproveOffboardingAsync("acme", new Audit("bob", "r"), 0, default);
        }
    }

    [Theory]
    [InlineData(TenantStates.Provisioning)]
    [InlineData(TenantStates.Ready)]
    [InlineData(TenantStates.Failed)]
    [InlineData(TenantStates.Suspended)]
    [InlineData(TenantStates.Deleting)]
    [InlineData(TenantStates.Departing)]
    [InlineData(TenantStates.Departed)]
    [InlineData(TenantStates.Arriving)]
    public void InEveryStateOfATenantThatIsHere_TheFileHasBothFields(string state)
    {
        var file = GitCliWriter.Render(OutboxProcessor.SpecOf(Row(state, ["1.8", "1.7"], ["1.6", "owner"])));

        Assert.Contains("logins: [\"1.8\", \"1.7\"]\nloginsLeave: [\"1.6\", \"owner\"]\n", file);
        Assert.Equal(file.Split('\n').Where(l => l.StartsWith("logins")), GitCliWriter.Closed(file.Replace("\"purge\"", "\"active\""))!.Split('\n').Where(l => l.StartsWith("logins")));
    }

    // ---- of which request the lists are

    [Fact]
    public void AValue_IsEightHexDigits_AndRandom()
    {
        var made = Enumerable.Range(0, 100).Select(_ => new LoginsRequests().New()).ToList();
        Assert.All(made, v => Assert.Matches("^[0-9a-f]{8}$", v));
        Assert.Equal(100, made.Distinct().Count());
        Assert.False(LoginsRequests.IsOne("0A0a0a0a") || LoginsRequests.IsOne("0a0a0a0a\n") || LoginsRequests.IsOne(null) || LoginsRequests.IsOne(""));
        Assert.Throws<ArgumentException>(() => TenantRules.ChangeLogins(Row(), ["1.8"], true, false, "x"));
        Assert.Throws<ArgumentException>(() => TenantRules.Arrive(null, new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "") { Logins = OfNow }, Records.A, Now));
    }

    /// <summary>Two requests for the same list are two. The second file is of the same request, and so is every file that closes or opens the tenant.</summary>
    [Fact]
    public async Task EveryRequest_HasAValueOfItsOwn_AndItsSecondFileTheSame()
    {
        _registry.Seed(Row(logins: ["1.7", "1.6"]) with { LoginsRequest = "0a0a0a0a" });
        var values = new List<string?> { Saved.LoginsRequest };
        string File() => GitCliWriter.Render(OutboxProcessor.SpecOf(Saved));
        foreach (var list in new[] { L("1.7"), L("1.7", "1.6"), L("1.7"), L("1.7", "1.6") })
        {
            await Ask([.. list]);
            values.Add(Saved.LoginsRequest);
            Assert.EndsWith($"loginsRequest: \"{Saved.LoginsRequest}\"\n", File());
        }
        Assert.Equal(5, values.Distinct().Count());

        await Ask("1.7");
        var of = Saved.LoginsRequest;
        Assert.EndsWith($"loginsLeave: [\"1.6\"]\nloginsRequest: \"{of}\"\n", File());
        await _registry.SuspendAsync("acme", Olga, default);
        await _registry.ResumeAsync("acme", Olga, default);
        _registry.Seed(Saved with { State = TenantStates.Ready });
        await _registry.SettleLoginsAsync(Saved, [], default);
        Assert.EndsWith($"logins: [\"1.7\"]\nloginsRequest: \"{of}\"\n", File());
        await _registry.SettleLoginsAsync(Saved, [], default);
        Assert.Equal((null, of), (Saved.LoginsLeave, Saved.LoginsRequest));
        Assert.EndsWith($"logins: [\"1.7\"]\nloginsRequest: \"{of}\"\n", File());
    }

    /// <summary>
    /// The list of an arrival is a new one here. The file names the lists and the value of the life whose copy goes, until that is gone; an
    /// arrival that gets its columns back keeps its value where its lists stay.
    /// </summary>
    [Fact]
    public void AnArrival_HasAValueOfItsOwn_AndAnOldCopyKeepsIts()
    {
        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "") { Logins = OfNow, LoginsRequest = "0b0b0b0b" };
        var agreed = Row(TenantStates.Departed, ["1.6"], ["1.5"]) with { LoginsRequest = "0a0a0a0a" };
        agreed = agreed with { HubMove = agreed.HubMove! with { Taken = true, HasDeparted = true, ReturnAskedBy = "a", ReturnAgreedBy = "b", ReturnFrom = Records.B, ReturnGeneration = 2 } };
        var back = Do(agreed, r => TenantRules.Arrive(r, plan, Records.A, Now));
        Assert.Equal(("0b0b0b0b", "0a0a0a0a"), (back.LoginsRequest, back.HubMove!.Before!.LoginsRequest));
        Assert.Contains("logins: [\"1.6\"]\nloginsLeave: [\"1.5\"]\nloginsRequest: \"0a0a0a0a\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(back)));
        Assert.True(TenantRules.IsPrepared(back, plan with { LoginsRequest = "0c0c0c0c" })); // the same call again
        Assert.Contains("loginsRequest: \"0b0b0b0b\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(back with { HubMove = back.HubMove with { Paper = "arrival", Stored = true, OldCopy = false } })));

        var lost = Row(TenantStates.Arriving, OfNow, []) with { LoginsRequest = "0a0a0a0a", HubMove = new HubMove { Hub = Records.B, HubGeneration = 2, Build = Records.Build, Paper = "arrival", Stored = true } };
        Assert.Equal("0a0a0a0a", Do(lost, r => TenantRules.Arrive(r, plan, Records.A, Now)).LoginsRequest);
        Assert.Equal("0a0a0a0a", Do(lost, r => TenantRules.Arrive(r, plan with { Logins = null }, Records.A, Now)).LoginsRequest);
        Assert.Equal("0b0b0b0b", Do(lost with { Logins = Owner }, r => TenantRules.Arrive(r, plan, Records.A, Now)).LoginsRequest);
    }

    // ---- the list itself

    /// <summary>The text of the interface, section 7.1: the tenant chart computes the same.</summary>
    [Fact]
    public void TheDigest_IsOfTheEntries_SortedByByte()
    {
        LoginList list = ["1.8", "1.7", "owner"];
        Assert.Equal("16da37d7", list.Digest);
        Assert.Equal("16da37d7", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("1.7,1.8,owner")))[..8]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("1.10,1.9")))[..8], L("1.9", "1.10").Digest);
        JobState Job(params (string Name, string Value)[] labels) => new("provision-acme-x", "u", new Dictionary<string, string>(labels.Select(l => KeyValuePair.Create($"tenant.cad/{l.Name}", l.Value)))
        {
            ["tenant.cad/generation"] = "1", ["tenant.cad/lifecycle"] = "active", ["tenant.cad/tier"] = "standard", ["tenant.cad/move"] = "none",
        }, true, false, Now);
        var spec = OutboxProcessor.SpecOf(Row(logins: list) with { LoginsRequest = "0a0a0a0a" });
        Assert.True(ObserverRules.Matches(Job(("logins", "16da37d7"), ("logins-request", "0a0a0a0a")), spec));
        Assert.True(ObserverRules.Matches(Job(("logins", "16da37d7"), ("logins-request", "0a0a0a0a")), spec with { LoginsLeave = ["1.5"] })); // both files of a request
        Assert.False(ObserverRules.Matches(Job(("logins", "16da37d7")), spec));
        Assert.False(ObserverRules.Matches(Job(("logins", "16da37d7"), ("logins-request", "0a0a0a0b")), spec));
        Assert.False(ObserverRules.Matches(Job(("logins", "16da37d8"), ("logins-request", "0a0a0a0a")), spec));
        Assert.False(ObserverRules.Matches(Job(("logins", "16da37d7"), ("logins-request", "0a0a0a0a")), spec with { LoginsRequest = null }));
    }

    [Fact]
    public void AList_IsNewestFirst_TheOwnerLast_AndComparedByWhatItHolds()
    {
        LoginList list = ["owner", "1.9", "2.0", "1.10"];
        Assert.Equal(["2.0", "1.10", "1.9", "owner"], list);
        Assert.Equal(list, L("1.10", "2.0", "1.9", "owner"));
        Assert.Equal(new HubMove { Before = Left(list) }, new HubMove { Before = Left([.. list]) });
        Assert.Equal(list, JsonSerializer.Deserialize<LoginList>(JsonSerializer.Serialize(list)));
        Assert.Null(JsonSerializer.Deserialize<DepartedBefore>(JsonSerializer.Serialize(Left(null)))!.Unknown);
        Assert.Throws<ArgumentException>(() => L("1.8.1"));
    }

    private static DepartedBefore Left(LoginList? logins, LoginList? leave = null) => new(3, Records.B, 4, "departure", 7, ClosedMarks.None, null) { Logins = logins, LoginsLeave = leave };

    [Theory]
    [InlineData("1.8", "1.8")]
    [InlineData("01.8")]
    [InlineData("1.8.1")]
    [InlineData("v1.8")]
    [InlineData("1.10000")]
    [InlineData("1.8\n")]
    [InlineData("Owner")]
    [InlineData("")]
    [InlineData]
    [InlineData("1.9", "1.8", "1.7", "1.6", "owner")]
    public void WhatIsNoList_IsRefused(params string[] logins)
    {
        Assert.NotNull(LoginList.WhyNot(logins));
        Assert.Equal(ResultKind.Conflict, Asks(Row(), "operator", logins).Kind);
    }

    // ---- who may ask, in which state (the table of section 4)

    public static TheoryData<string, bool, string, ResultKind> Answers => new()
    {
        { TenantStates.Ready, false, "releaser", ResultKind.Accepted },
        { TenantStates.Ready, false, "operator", ResultKind.Accepted },
        { TenantStates.Ready, true, "releaser", ResultKind.Conflict },
        { TenantStates.Ready, true, "operator", ResultKind.Accepted },
        { TenantStates.Failed, false, "releaser", ResultKind.Forbidden },
        { TenantStates.Failed, false, "operator", ResultKind.Accepted },
        { TenantStates.Failed, true, "releaser", ResultKind.Forbidden },
        { TenantStates.Failed, true, "operator", ResultKind.Accepted },
        { TenantStates.Suspended, false, "releaser", ResultKind.Forbidden },
        { TenantStates.Suspended, false, "operator", ResultKind.Accepted },
        { TenantStates.Suspended, true, "releaser", ResultKind.Forbidden },
        { TenantStates.Suspended, true, "operator", ResultKind.Accepted },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public void InTheseStates_TheAnswerIsThatOfTheTable(string state, bool waits, string role, ResultKind answer)
    {
        var row = Row(state, ["1.8", "1.7"], waits ? [] : null);
        Assert.Equal(answer, Asks(row, role, ["1.9", "1.8", "1.7"]).Kind);
        Assert.Equal(answer, Asks(row with { LoginsLeave = waits ? ["1.6"] : null }, role, ["1.9", "1.8", "1.7"]).Kind);
    }

    [Theory]
    [InlineData("releaser")]
    [InlineData("operator")]
    public void InAnyOtherState_AndForTheListThatIsThere_NobodyGetsOne(string role)
    {
        foreach (var state in new[] { TenantStates.Provisioning, TenantStates.Migrating, TenantStates.Deleting, TenantStates.Deleted, TenantStates.Departing, TenantStates.Departed, TenantStates.Arriving, TenantStates.Refused })
        {
            Assert.Equal((state, ResultKind.Conflict), (state, Asks(Row(state, ["1.7"]), role, ["1.8", "1.7"]).Kind));
        }
        Assert.Equal(ResultKind.NotFound, Asks(null, role, ["1.8"]).Kind);
        Assert.Contains("already", Asks(Row(logins: ["1.8", "1.7"]), role, ["1.7", "1.8"]).Reason);
        Assert.Contains("already", Asks(Row(), role, ["owner"]).Reason); // no list is the same as that
        Assert.Contains("rehearsal", Asks(Row() with { HubMove = new HubMove { Rehearsal = 3, Rehearsing = true } }, role, ["1.8", "owner"]).Reason);
        foreach (var state in new[] { TenantStates.Ready, TenantStates.Failed, TenantStates.Suspended })
        {
            Assert.Contains("premium", Asks(Row(state, tier: Tiers.Premium), role, ["1.8", "owner"]).Reason);
        }
        Assert.Contains("in doubt", Asks(Row(TenantStates.Suspended) with { HubMove = new HubMove { Doubt = "a record" } }, "operator", ["1.8", "owner"]).Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The names of the Jobs carry the list as the file has it. Asked for in another order it is the same list, and no Job starts for nothing.</summary>
    [Fact]
    public async Task TheFile_HasOneOrder_WhateverTheRequestHad()
    {
        string File() => GitCliWriter.Render(OutboxProcessor.SpecOf(Saved) with { LoginsRequest = null }); // that is of the request, not of its order
        _registry.Seed(Row(logins: ["1.7", "1.6", "1.5", "1.4"]));
        await Ask("1.6", "1.8");
        var one = File();
        _registry.Seed(Row(logins: ["1.4", "1.5", "1.6", "1.7"]));
        await Ask("1.8", "1.6");
        Assert.Equal(one, File());
        Assert.EndsWith("logins: [\"1.8\", \"1.6\"]\nloginsLeave: [\"1.7\", \"1.5\", \"1.4\"]\n", one);
        Assert.Equal(ResultKind.Conflict, (await Ask("1.6", "1.8")).Kind);
    }

    // ---- the owner (the table of section 3.4)

    [Theory]
    [InlineData("releaser", false, ResultKind.Forbidden)]
    [InlineData("releaser", true, ResultKind.Accepted)]
    [InlineData("operator", false, ResultKind.Accepted)]
    [InlineData("operator", true, ResultKind.Accepted)]
    public void TheOwner_IsTakenOut_ByAnOperator_OrOnThePlaceholder(string role, bool placeholder, ResultKind answer)
    {
        foreach (var row in new[] { Row(), Row(logins: ["1.7", "owner"]) }) // no list is the owner's
        {
            var decision = Asks(row, role, ["1.8", "1.7"], placeholder);
            Assert.Equal(answer, decision.Kind);
            if (answer == ResultKind.Accepted)
            {
                var next = TenantRules.Apply(row, decision, Now);
                Assert.Equal(L("1.8", "1.7"), next.Logins);
                Assert.Equal(Owner, next.LoginsLeave);
            }
        }
    }

    /// <summary>
    /// The placeholder is what a tenant shows that was accepted from another hub and has no release file here yet, or that lost it: its product
    /// comes back as the owner, and the owner is never put back. The row knows it by the move.
    /// </summary>
    [Fact]
    public void TheOwner_OfATenantThatMovedWithItsProduct_IsTakenOutByAnOperatorOnly()
    {
        foreach (var move in new[]
        {
            new HubMove { Build = Records.Build }, new HubMove { Build = Records.Build, Accepting = true }, new HubMove { HasDeparted = true },
            new HubMove { Stop = 1 }, new HubMove { Rehearsal = 1 }, // a stop and a rehearsal are for an arrival that names a build
        })
        {
            foreach (var row in new[] { Row() with { HubMove = move }, Row(logins: ["1.7", "owner"]) with { HubMove = move } })
            {
                var refused = Asks(row, "releaser", ["1.8", "1.7"], placeholder: true);
                Assert.Equal(ResultKind.Forbidden, refused.Kind);
                Assert.Contains("another hub", refused.Reason);
                Assert.Equal(ResultKind.Accepted, Asks(row, "operator", ["1.8", "1.7"], placeholder: true).Kind);
                Assert.Equal(ResultKind.Accepted, Asks(row, "releaser", ["1.8", "1.7", "owner"], placeholder: true).Kind);
            }
        }
        // A new life of an id that lived here before has nothing of it.
        Assert.Equal(ResultKind.Accepted, Asks(Row() with { HubMove = new HubMove { LivedHere = true } }, "releaser", ["1.8"], placeholder: true).Kind);
    }

    [Theory]
    [InlineData("releaser")]
    [InlineData("operator")]
    public void TheOwner_IsPutInByNobody_AlsoWhileItLeaves(string role)
    {
        foreach (var placeholder in new[] { false, true })
        {
            Assert.False(Asks(Row(logins: ["1.8", "1.7"]), role, ["1.8", "1.7", "owner"], placeholder).Writes);
            Assert.False(Asks(Row(logins: ["1.8", "1.7"], leave: ["owner"]), role, ["1.8", "1.7", "owner"], placeholder).Writes);
        }
    }

    // ---- what the row says afterwards

    [Fact]
    public async Task AChange_LeavesTheStateAlone_AndSaysFromAndTo()
    {
        _registry.Seed(Row());
        var before = Saved;

        var after = (await Ask("1.8", "owner")).Tenant!;

        Assert.Equal((TenantStates.Ready, 0), (after.State, after.LoginsLeave!.Count)); // nothing leaves, and it waits
        Assert.True(after.UpdatedAt > before.UpdatedAt);
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.ChangeLogins), Assert.Single(_registry.Outbox));
        var said = Assert.Single(_registry.Events);
        Assert.Equal(EventKinds.ChangeLogins, said.Kind);
        Assert.Equal("""{"from":null,"to":["1.8","owner"],"leave":[]}""", said.Detail!.ToJsonString());
        Assert.Equal("olga", said.Subject);
    }

    /// <summary>
    /// A new list for a suspended tenant does not take back that the suspension was seen applied: its file closes every login that it makes or
    /// keeps, those that leave too. So an approved purge does not wait again either.
    /// </summary>
    [Fact]
    public async Task ANewListOfASuspendedTenant_LeavesItsSuspensionApplied()
    {
        var purge = Now.AddDays(30);
        _registry.Seed(Row(TenantStates.Suspended, ["1.8", "1.7"]) with { SuspensionAppliedAt = Now.AddMinutes(-30), PurgeAfter = purge });

        await Ask("1.5", "1.4");

        Assert.Equal((TenantStates.Suspended, Now.AddMinutes(-30), purge), (Saved.State, Saved.SuspensionAppliedAt, Saved.PurgeAfter));
        Assert.EndsWith($"lifecycle: \"suspended\"\nlogins: [\"1.5\", \"1.4\"]\nloginsLeave: [\"1.8\", \"1.7\"]\nloginsRequest: \"{Saved.LoginsRequest}\"\n", GitCliWriter.Render(OutboxProcessor.SpecOf(Saved)));
    }

    /// <summary>One over the other: whatever stood in either field and is not in the new list still leaves.</summary>
    [Fact]
    public async Task TwoRequestsOfAnOperator_LoseNoLogin()
    {
        _registry.Seed(Row(logins: ["1.7", "1.6", "1.5"]));

        await Ask("1.8", "1.7");
        await Ask("1.9", "1.6");

        Assert.Equal(L("1.9", "1.6"), Saved.Logins);
        Assert.Equal(L("1.8", "1.7", "1.5"), Saved.LoginsLeave);
    }

    /// <summary>The tenant chart takes eight. More would be a file that nobody can render, also one that closes the tenant.</summary>
    [Fact]
    public void MoreThanEightThatLeave_AreRefused()
    {
        var row = Row(logins: ["1.9", "1.8", "1.7", "1.6"], leave: ["1.5", "1.4", "1.3", "1.2", "1.1"]);
        Assert.Contains("eight", Asks(row, "operator", ["2.0"]).Reason);
        Assert.Equal(ResultKind.Accepted, Asks(row, "operator", ["2.0", "1.9"]).Kind);
    }

    /// <summary>S7: null only when the file without `loginsLeave` is applied too. In between nobody asks for a list, and no stop begins.</summary>
    [Fact]
    public async Task AListThatIsSettled_GoesThroughASecondFile()
    {
        _registry.Seed(Row(logins: ["1.8", "1.7"], leave: ["1.6"]));

        Assert.True(await _registry.SettleLoginsAsync(Saved, [], default));
        Assert.Equal((TenantStates.Ready, 0), (Saved.State, Saved.LoginsLeave!.Count));
        Assert.Equal(["1.8", "1.7"], Named(Saved));
        Assert.Equal(OutboxKinds.ChangeLogins, Assert.Single(_registry.Outbox).Kind);
        Assert.DoesNotContain(_registry.Events, e => e.Kind == EventKinds.LoginsSettled);
        Assert.Equal(ResultKind.Conflict, Asks(Saved, "releaser", ["1.9", "1.8", "1.7"]).Kind);
        IsHeldBack(Saved);

        Assert.True(await _registry.SettleLoginsAsync(Saved, [], default));
        Assert.Null(Saved.LoginsLeave);
        Assert.Single(_registry.Outbox); // the file is the same
        Assert.Single(_registry.Events, e => e.Kind == EventKinds.LoginsSettled);
        Assert.Throws<InvalidOperationException>(() => TenantRules.LoginsSettled(Saved));
    }

    private static void IsHeldBack(Tenant row)
    {
        var arrival = Records.Arrival(2);
        Assert.Contains("logins", TenantRules.StopForMove(row, [], arrival, "", Records.A).Reason);
        Assert.Contains("logins", TenantRules.StartRehearsal(row, arrival, "", Records.A).Reason);
        Assert.Equal(ResultKind.Accepted, TenantRules.StopForMove(row with { LoginsLeave = null }, [], arrival, "", Records.A).Kind);
        Assert.Equal(ResultKind.Accepted, TenantRules.StartRehearsal(row with { LoginsLeave = null }, arrival, "", Records.A).Kind);
    }

    /// <summary>A tier change takes the data to another server, where no login of a release is made yet.</summary>
    [Fact]
    public void ATierChange_IsRefused_WhileTheTenantHasAList()
    {
        Assert.Equal(ResultKind.Accepted, TenantRules.ChangeTier(Row(), Tiers.Premium, "pool-a").Kind);
        foreach (var leave in new LoginList?[] { null, [], ["1.7"] })
        {
            Assert.Contains("logins", TenantRules.ChangeTier(Row(logins: ["1.8", "owner"], leave: leave), Tiers.Premium, "pool-a").Reason);
        }
    }

    [Fact]
    public async Task ATenantOnboardedAgain_BeginsWithoutAList()
    {
        _registry.Seed(Row(TenantStates.Deleted, ["1.8"], []));
        var again = (await _registry.OnboardAsync(new NewTenant("acme", "Acme", "prod", "standard", "pool-a", "customer", "standard"), Olga, default)).Tenant!;
        Assert.Equal((null, null), (again.Logins, again.LoginsLeave));
    }

    // ---- a return to a hub that still has the old copy (S3, the table of section 4)

    private static readonly LoginList OfThen = ["1.4", "1.3"], ThatLeft = ["1.2"], OfNow = ["1.8", "1.7"];

    private static Tenant Returning() => Do(Row(TenantStates.Departed, OfThen, ThatLeft) with
    {
        HubMove = new HubMove { Stop = 3, Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), Stored = true, Taken = true, HasDeparted = true, ReturnFrom = Records.B, ReturnGeneration = 2, ReturnAskedBy = "x", ReturnAgreedBy = "y" },
    }, row => TenantRules.Arrive(row, new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "") { Logins = OfNow, LoginsRequest = "0b0b0b0b" }, Records.A, Now));

    private static Tenant Do(Tenant row, Func<Tenant, Decision> rule)
    {
        var decision = rule(row);
        Assert.True(decision.Kind == ResultKind.Accepted, decision.Reason);
        return decision.NewRow ?? TenantRules.Apply(row, decision, Now);
    }

    private static (string? Word, LoginList? Logins, LoginList? Leave) InFile(Tenant t) => OutboxProcessor.SpecOf(t) is var s ? (s.Move, s.Logins, s.LoginsLeave) : default;

    [Fact]
    public void AReturn_NamesTheLoginsOfTheLifeBefore_UntilThatCopyIsGone()
    {
        var prepared = Returning();
        Assert.Equal(OfNow, prepared.Logins);
        Assert.Equal((TenantRules.Prepared, OfThen, ThatLeft), InFile(prepared));

        var gone = Do(prepared, r => TenantRules.OldCopySeenGone(r, true));
        Assert.Equal((TenantRules.Prepared, null, null), InFile(gone));

        var arriving = gone with { HubMove = gone.HubMove! with { Paper = "arrival", Stored = true } };
        Assert.Equal((TenantStates.Arriving, OfNow, null), InFile(arriving));
        var refused = Do(arriving, r => TenantRules.Refuse(r, null, Records.A)); // its own database goes: the logins of that
        Assert.Equal((TenantStates.Refused, OfNow, null), InFile(refused));
        Assert.Equal((TenantStates.Refused, null, null), InFile(Do(refused, r => TenantRules.OldCopySeenGone(r, true))));

        // Given up before the old copy was gone: it goes on going, with its own logins.
        Assert.Equal((TenantStates.Refused, OfThen, ThatLeft), InFile(Do(prepared, r => TenantRules.Refuse(r, null, Records.A))));
    }

    /// <summary>Departed again. The copy is gone by then, and its logins with it; where it is not, they are those of that life.</summary>
    [Fact]
    public void AReturnThatIsRefused_PutsTheLoginsOfTheLifeBeforeBack_OrNoneIfTheCopyIsGone()
    {
        var refused = Do(Returning(), r => TenantRules.Refuse(r, null, Records.A));
        var stored = refused with { HubMove = refused.HubMove! with { Stored = true } };
        var seen = Do(stored, r => TenantRules.OldCopySeenGone(r, true));
        var departed = Do(seen, r => TenantRules.ArrivalSeenGone(r, true));
        Assert.Equal((TenantStates.Departed, true, null, null), (departed.State, departed.HubMove!.CopyGone, departed.Logins, departed.LoginsLeave));

        var still = Do(stored with { HubMove = stored.HubMove! with { Stored = false, ArrivalGone = true } }, r => TenantRules.RecordStored(r, r.HubMove!.Paper!, Now));
        Assert.Equal((TenantStates.Departed, false, OfThen, ThatLeft), (still.State, still.HubMove!.CopyGone, still.Logins, still.LoginsLeave));
    }

    /// <summary>The list is part of the plan: another one is another preparation.</summary>
    [Fact]
    public void AnArrivalWithAnotherList_IsNotTheOneThatWasPrepared()
    {
        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "") { Logins = OfNow, LoginsRequest = "0b0b0b0b" };
        var row = Returning();
        Assert.True(TenantRules.IsPrepared(row, plan with { Logins = [.. OfNow] }));
        Assert.False(TenantRules.IsPrepared(row, plan with { Logins = ["1.8"] }));
        Assert.False(TenantRules.IsPrepared(row, plan with { Logins = null }));
    }

    /// <summary>
    /// A comparison fills `loginsLeave` up to eight, and the file has room for no more. With another list the names of the present one would
    /// leave too: no file could be written of it, and none of them may be dropped. The same call without a list goes on.
    /// </summary>
    [Fact]
    public void AnArrivalThatLostItsColumns_TakesNoListThatMakesMoreThanEightLeave()
    {
        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "") { Logins = OfNow, LoginsRequest = "0b0b0b0b" };
        LoginList seven = ["2.1", "2.2", "2.3", "2.4", "2.5", "2.6", "2.7"];
        var lost = Row(TenantStates.Arriving) with { Logins = Owner, LoginsLeave = seven, HubMove = new HubMove { Hub = Records.B, HubGeneration = 2, Build = Records.Build, Paper = "arrival", Stored = true } };

        var eight = Do(lost, r => TenantRules.Arrive(r, plan, Records.A, Now));
        Assert.Equal(8, eight.LoginsLeave!.Count);
        Assert.Contains("loginsLeave: ", GitCliWriter.Render(OutboxProcessor.SpecOf(eight)));

        lost = lost with { LoginsLeave = seven.With(["2.8"]) };
        var decision = TenantRules.Arrive(lost, plan, Records.A, Now);
        if (decision.Writes)
        {
            GitCliWriter.Render(OutboxProcessor.SpecOf(TenantRules.Apply(lost, decision, Now)));
        }
        Assert.Equal(ResultKind.Conflict, decision.Kind);
        Assert.Contains("9 logins would leave at once", decision.Reason);
        Assert.Contains("without `logins`", decision.Reason);

        var without = Do(lost, r => TenantRules.Arrive(r, plan with { Logins = null }, Records.A, Now));
        Assert.Equal((Owner, lost.LoginsLeave, ""), (without.Logins, without.LoginsLeave, without.HubMove!.EncryptedColumns));
        GitCliWriter.Render(OutboxProcessor.SpecOf(without));
    }

    /// <summary>After a recovery the records do not know the list, as they do not know the columns: the same call brings both back, and no login that is known is lost.</summary>
    [Fact]
    public void AnArrivalThatLostItsColumns_GetsItsListBackWithThem()
    {
        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-a", Records.B, 2, Records.Build, "") { Logins = OfNow, LoginsRequest = "0b0b0b0b" };
        var lost = Row(TenantStates.Arriving) with { HubMove = new HubMove { Hub = Records.B, HubGeneration = 2, Build = Records.Build, Paper = "arrival", Stored = true } };

        Assert.Equal((OfNow, Owner), Lists(lost)); // its file had none, so the pair of the owner was made
        Assert.Equal((OfNow, L("1.6", "owner")), Lists(lost with { Logins = ["owner"], LoginsLeave = ["1.8", "1.6"] }));
        Assert.Equal((OfNow, []), Lists(lost with { Logins = OfNow, LoginsLeave = [] }));
        plan = plan with { Logins = null };
        Assert.Equal((OfNow, []), Lists(lost with { Logins = OfNow, LoginsLeave = [] }));

        (LoginList?, LoginList?) Lists(Tenant row) => Do(row, r => TenantRules.Arrive(r, plan, Records.A, Now)) is var next ? (next.Logins, next.LoginsLeave) : default;
    }

    /// <summary>The comparison reads what the writer writes, and takes no other spelling for it.</summary>
    [Fact]
    public void TheComparison_ReadsBothFields_AndOnlyAsTheyAreWritten()
    {
        var file = GitCliWriter.Render(OutboxProcessor.SpecOf(Row(logins: ["1.8", "owner"], leave: ["1.7"])));
        var read = TenantFile.Parse("tenants/acme.yaml", file);
        Assert.Equal((L("1.8", "owner"), L("1.7")), (read.Logins, read.LoginsLeave));
        Assert.Null(TenantFile.Parse("tenants/acme.yaml", GitCliWriter.Render(OutboxProcessor.SpecOf(Row()))).Logins);
        foreach (var (was, now) in new[] { ("[\"1.8\", \"owner\"]", "[\"owner\", \"1.8\"]"), ("[\"1.8\", \"owner\"]", "[]"), ("[\"1.8\", \"owner\"]", "[\"1.8\",\"owner\"]"), ("[\"1.8\", \"owner\"]", "\"1.8\""),
            ("[\"1.8\", \"owner\"]", "[1.8]"), ("[\"1.7\"]", "[\"1.8\"]"), ("[\"1.7\"]", "[\"1.7\", \"1.7\"]"), ("logins: [\"1.8\", \"owner\"]\nloginsLeave: [\"1.7\"]\n", "loginsLeave: [\"owner\"]\n") })
        {
            Assert.Throws<RecoveryRefusedException>(() => TenantFile.Parse("tenants/acme.yaml", file.Replace(was, now)));
        }
    }
}

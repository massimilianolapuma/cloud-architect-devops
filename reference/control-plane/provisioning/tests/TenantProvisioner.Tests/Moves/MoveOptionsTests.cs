using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>The arguments of every Job that the tenant chart renders for its example files (testdata/chart-jobs.txt).</summary>
public class MoveOptionsTests
{
    private static readonly string[][] Jobs = [.. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "testdata", "chart-jobs.txt"))
        .Where(l => !l.StartsWith('#')).Select(l => l.Split(' '))];

    private static string[] Args(string example, string job) => Jobs.Single(j => j[0] == example && j[1].StartsWith(job, StringComparison.Ordinal))[2..];

    /// <summary>As Program chooses by the mode.</summary>
    private static object Parse(string[] args) =>
        MoveOptions.Knows(args[1]) ? MoveOptions.Parse(args) : args[1] is "freeze" or "end-sessions" ? DatabaseJobOptions.Parse(args) : JobOptions.Parse(args);

    [Fact]
    public void EveryJobOfTheChart_IsUnderstood()
    {
        Assert.Equal(50, Jobs.Length);
        Assert.Equal(["deprovision", "end-move", "end-sessions", "erasures", "freeze", "in", "out", "pair", "provision", "rehearsal"], Jobs.Select(j => j[3]).Distinct().Order(StringComparer.Ordinal));
        Assert.All(Jobs, j => Assert.NotNull(Parse(j[2..])));
    }

    [Fact]
    public void Out_IsReadWhole()
    {
        var o = MoveOptions.Parse(Args("departing", "move-"));

        Assert.Equal((MoveMode.Out, "acme", 3L, new ListHeader("acme", 3, 123456789)), (o.Mode, o.Tenant, o.Generation, o.Header));
        Assert.Equal(("tenant-acme--move-5", "TUlJQ0lqQU4="), (o.Pair, o.PublicKey)); // the target's generation
        Assert.Equal([new("public.orders", "card"), new("public.orders", "note")], o.Encrypted);
        Assert.Equal(("data", "tenant-acme-db", "tenant_acme", "tenant-move"), (o.SecretNamespace, o.SecretName, o.DbName, o.OpenBaoRole));
        Assert.Equal(new DbEndpoint("shared-rw.data.svc.cluster.local.", 5432, CaFile: "/db-ca/ca.crt"), o.Server);
        Assert.Equal("/move", o.Folder);
        Assert.Equal(TimeSpan.FromMinutes(45), o.PodsWait);
    }

    /// <summary>Only a stop waits for the tenant's Pods. Without the argument, as an older chart starts it, the Job looks once.</summary>
    [Fact]
    public void TheWaitForThePods_IsAnArgumentOfOutOnly_AndCanBeMissing()
    {
        const string Flag = "--pods-wait-seconds";
        string[] without = [.. Args("departing", "move-").Chunk(2).Where(a => a[0] != Flag).SelectMany(a => a)];

        Assert.Equal(TimeSpan.Zero, MoveOptions.Parse(without).PodsWait);
        Assert.Equal(TimeSpan.FromSeconds(60), MoveOptions.Parse([.. without, Flag, "60"]).PodsWait);
        foreach (var bad in new[] { "0", "-1", "060", "60s", "" })
        {
            Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. without, Flag, bad]));
        }
        string[][] others = [Args("copied", "move-acme--in-"), Args("copied", "move-acme--erasures-"), Args("prepared", "move-"), Args("rehearsal-source--rehearsal", "move-"), Args("refused-prepared", "provision-")];
        Assert.All(others, args => Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args, Flag, "60"])));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Args("departing", "provision-"), Flag, "60"]));
    }

    /// <summary>The sessions of the releases' logins end in a stop, and only there: a rehearsal ends none, and at the target there are none.</summary>
    [Fact]
    public void TheLogins_AreAnArgumentOfOutOnly_AndCanBeMissing()
    {
        string[] args = [.. Args("departing", "move-").Chunk(2).Where(a => a[0] != "--logins").SelectMany(a => a)];

        Assert.Null(MoveOptions.Parse(args).Logins);
        Assert.Equal(["tenant_acme__r_1_8", "tenant_acme__r_1_7"], MoveOptions.Parse([.. args, "--logins", "1.8,1.7,owner"]).Logins!.Roles("tenant_acme"));
        Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args, "--logins", "1.8,"]));
        string[][] others = [Args("copied", "move-acme--in-"), Args("prepared", "move-"), Args("rehearsal-source--rehearsal", "move-")];
        Assert.All(others, other => Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. other, "--logins", "1.8"])));
    }

    /// <summary>The lists have the generation of the source at both hubs, or they could not be compared.</summary>
    [Fact]
    public void In_HasTheListsHeaderOfTheSource_AndItsOwnPair()
    {
        var stop = MoveOptions.Parse(Args("copied", "move-acme--in-"));
        var rehearsal = MoveOptions.Parse(Args("rehearsal-target", "move-"));

        Assert.Equal((new ListHeader("acme", 3, 123456789), "tenant-acme--move-5", new string('b', 64)), (stop.Header, stop.Pair, stop.SourceResult));
        Assert.Equal((new ListHeader("acme", 3, null), new string('c', 64)), (rehearsal.Header, rehearsal.SourceResult));
        Assert.Equal((new LoadMark(false, 123456789, new string('b', 64)), new LoadMark(true, 123450000, new string('c', 64))), (stop.Mark, rehearsal.Mark));
        Assert.Equal(MoveOptions.Parse(Args("rehearsal-source--rehearsal", "move-")).Header, rehearsal.Header);
    }

    [Fact]
    public void TheProvisioningJob_KnowsTheStateOfTheMove()
    {
        JobOptions Job(string example) => JobOptions.Parse(Args(example, "provision-"));

        Assert.Equal((MoveState.Departing, 3L, 123456789L), (Job("departing").MoveState, Job("departing").Generation, Job("departing").Stop));
        Assert.Equal((MoveState.Arriving, 5L, null), (Job("arriving").MoveState, Job("arriving").Generation, Job("arriving").Stop));
        Assert.Equal((MoveState.Accepted, 5L, null), (Job("accepted").MoveState, Job("accepted").Generation, Job("accepted").Stop));
        Assert.Equal((null, null, 123456789L), (Job("called-off").MoveState, Job("called-off").Generation, Job("called-off").Stop));
        Assert.Equal((JobMode.Deprovision, null, 123456789L), (Job("departed-purge").Mode, Job("departed-purge").MoveState, Job("departed-purge").Stop));
        // A refused arrival that had a database: the Job of a purge first, and only then the end of the move.
        Assert.Equal((JobMode.Deprovision, null), (Job("refused").Mode, Job("refused").MoveState));
        Assert.Equal((MoveMode.EndMove, "tenant-acme--move-5"), (MoveOptions.Parse(Args("refused-prepared", "provision-")).Mode, MoveOptions.Parse(Args("refused-prepared", "provision-")).Pair));
    }

    [Theory]
    [InlineData("departing", "--transit-key", "tenant-globex")]
    [InlineData("departing", "--move-entry", "moves/tenant-globex")]
    [InlineData("departing", "--move-key", "tenant-acme-move--move-5")]
    [InlineData("departing", "--move-key", "tenant-acme--move-05")]
    [InlineData("departing", "--move-key", "tenant-acme--move-5\n")]
    [InlineData("departing", "--db-name", "tenant_globex")]
    [InlineData("departing", "--tenant-namespace", "tenant-globex")]
    [InlineData("departing", "--stop", "0")]
    [InlineData("departing", "--stop", "007")]
    [InlineData("departing", "--stop", "-7")]
    [InlineData("departing", "--generation", "")]
    [InlineData("departing", "--encrypted-columns", "")]
    [InlineData("departing", "--encrypted-columns", "orders.card")]
    [InlineData("departing", "--encrypted-columns", "public.orders.card,")]
    [InlineData("departing", "--encrypted-columns", "public.orders.\"card\"")]
    [InlineData("departing", "--db-ca-file", "")]
    [InlineData("copied", "--move-key", "tenant-acme--move-3")] // the source's generation: here the pair is this hub's own
    [InlineData("copied", "--source-result", "none")]
    [InlineData("copied", "--source-generation", "0")]
    [InlineData("prepared", "--move-key", "tenant-globex--move-5")]
    public void AValueThatIsNotThisTenants_OrNone_IsRefused(string example, string flag, string value)
    {
        var args = Args(example, example == "copied" ? "move-acme--in-" : "move-");
        args[Array.IndexOf(args, flag) + 1] = value;

        Assert.Throws<ArgumentException>(() => MoveOptions.Parse(args));
    }

    [Fact]
    public void AnArgumentThatIsMissingTwiceOrOfAnotherMode_IsRefused()
    {
        string[][] all = [Args("departing", "move-"), Args("copied", "move-acme--in-"), Args("copied", "move-acme--erasures-"), Args("prepared", "move-"), Args("rehearsal-source--rehearsal", "move-")];
        foreach (var args in all)
        {
            for (var i = 0; i < args.Length; i += 2)
            {
                // A tenant can have no encrypted column. Without the folder the program stops before it touches anything. An older chart gives no wait.
                if (args[i] is not ("--encrypted-columns" or "--pods-wait-seconds") && (args[i] != "--move-folder" || args[1] == "erasures"))
                {
                    Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args[..i], .. args[(i + 2)..]]));
                }
                Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args, args[i], args[i + 1]]));
            }
        }
        Refused("departing", "--rehearsal", "1");
        Refused("departing", "--source-result", new string('b', 64));
        Refused("copied", "--rehearsal", "1"); // both numbers
        Refused("copied", "--move-public-key", "a");
        Refused("prepared", "--db-name", "tenant_acme");
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Args("accepted", "provision-"), "--tenant", "acme"]));

        static void Refused(string example, params string[] more) => Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. Args(example, example == "copied" ? "move-acme--in-" : "move-"), .. more]));
    }

    /// <summary>Which result was accepted: all three arguments or none, with or without the folder.</summary>
    [Fact]
    public void Accepted_CanSayWhichResult()
    {
        string[] result = ["--source-result", new string('b', 64), "--source-stop", "123456789", "--source-generation", "3"];
        var first = JobOptions.Parse(Args("accepting", "provision-")); // the load is still open: it sees the files
        var later = JobOptions.Parse(Args("accepted", "provision-"));

        Assert.Equal((new LoadMark(false, 123456789, new string('b', 64)), 3L, "/move"), (first.Accepted, first.SourceGeneration, first.MoveFolder));
        Assert.Equal((first.Accepted, 3L, null), (later.Accepted, later.SourceGeneration, later.MoveFolder));
        Assert.Equal((MoveState.Accepted, MoveState.Accepted), (first.MoveState, later.MoveState));
        string[] job = [.. Args("accepted", "provision-").Chunk(2).Where(a => !result.Contains(a[0])).SelectMany(a => a)];
        Assert.Null(JobOptions.Parse(job).Accepted);
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. job, .. result[..4]]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. job, "--move-folder", "/move"]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Args("arriving", "provision-"), .. result]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. job, "--source-result", "x", .. result[2..]]));
    }

    /// <summary>It has no login and no key, so it takes no argument that would name one.</summary>
    [Fact]
    public void Erasures_NeedsTheFolder_AndTakesNoLogin()
    {
        var args = Args("copied", "move-acme--erasures-");

        var o = MoveOptions.Parse(args);

        Assert.Equal((MoveMode.Erasures, new ListHeader("acme", 3, 123456789), new string('b', 64), "/move"), (o.Mode, o.Header, o.SourceResult, o.Folder));
        Assert.Null(o.Server);
        for (var i = 0; i < args.Length; i += 2)
        {
            Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args[..i], .. args[(i + 2)..]]));
        }
        Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args, "--openbao-address", "https://openbao:8200"]));
        Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args, "--credential-secret", "data/tenant-acme-db"]));
        Assert.Throws<ArgumentException>(() => MoveOptions.Parse([.. args, "--rehearsal", "7"]));
        Assert.InRange(ModeLimits.Of("carry"), TimeSpan.FromDays(1), TimeSpan.FromDays(7));
    }

    [Theory]
    [InlineData("departing", "--stop")] // a stop without its number
    [InlineData("accepted", "--generation")] // which names the pair to delete
    [InlineData("accepted", "--move-state")]
    public void AStateOfAMoveThatIsNotWhole_IsRefused(string example, string without)
    {
        var args = Args(example, "provision-");
        var i = Array.IndexOf(args, without);

        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. args[..i], .. args[(i + 2)..]]));
    }

    /// <summary>A little below the Job's own limit in the chart, so that the program can say why it ends.</summary>
    [Theory]
    [InlineData("out", 17100)] // and the wait for the Pods
    [InlineData("in", 14400)]
    [InlineData("rehearsal", 14400)]
    [InlineData("erasures", 14400)]
    [InlineData("pair", 14400)]
    [InlineData("provision", 900)]
    [InlineData("deprovision", 900)]
    [InlineData("end-move", 900)]
    [InlineData("freeze", 300)]
    [InlineData("end-sessions", 300)]
    public void TheLimit_FollowsTheMode(string mode, int chart)
    {
        Assert.InRange(ModeLimits.Of(mode).TotalSeconds, 200, chart - 1);
        Assert.Equal(chart >= 14400 && mode != "pair", ModeLimits.Of(mode) > TimeSpan.FromHours(3));
    }

    [Fact]
    public void TheWaitForThePods_TakesNothingFromTheCopy() =>
        Assert.Equal(MoveOptions.Parse(Args("departing", "move-")).PodsWait, ModeLimits.Of("out") - ModeLimits.Of("in"));

    // ---- what the provisioning Job does for a move

    private static async Task<(bool GoOn, bool Accepted)> RunAsync(FakeStop stop, string example, Action? ordinary = null)
    {
        var o = JobOptions.Parse(Args(example, "provision-"));
        var password = new StopPassword(stop, stop, FakeStop.Old) { Pause = TimeSpan.Zero };
        var accepted = false;
        var goOn = await MoveStates.BeforeAsync(o, stop, password, () => { accepted = true; return Task.CompletedTask; }, new Report(), CancellationToken.None);
        if (goOn)
        {
            ordinary?.Invoke();
            await MoveStates.AfterAsync(o, stop, password, new Report(), CancellationToken.None);
        }
        return (goOn, accepted);
    }

    private const long Now = 123456789;

    [Fact]
    public async Task Departing_MakesTheEntryLast_AndAgainChangesNothing()
    {
        var stop = new FakeStop();

        Assert.Equal((true, false), await RunAsync(stop, "departing", () => Assert.Null(stop.Entry)));
        Assert.Equal(new MoveEntry(Now, null, 1), stop.Entry);
        Assert.Equal((true, false), await RunAsync(stop, "departing"));
        Assert.Equal(["create entry"], stop.Effects);
    }

    /// <summary>The Job is made again while the Job of the stop works: the tenant's own password opens nothing now.</summary>
    [Fact]
    public async Task Departing_WhenTheStopIsUnderWay_LeavesTheOrdinaryWorkOut()
    {
        var stop = new FakeStop { Password = "of the stop", Entry = new MoveEntry(Now, "of the stop", 2) };

        Assert.False((await RunAsync(stop, "departing")).GoOn);
        Assert.Empty(stop.Effects);
    }

    [Fact]
    public async Task Departing_AfterAStopThatWasCalledOff_TakesItsPasswordBackFirst()
    {
        var stop = new FakeStop { Password = "of the stop", Entry = new MoveEntry(Now - 1, "of the stop", 2) };

        Assert.True((await RunAsync(stop, "departing", () => Assert.Equal(FakeStop.Old, stop.Password))).GoOn);

        Assert.Equal(new MoveEntry(Now, null, 1), stop.Entry);
    }

    [Fact]
    public async Task CalledOff_TakesThePasswordBack_BeforeAnythingElse()
    {
        var stop = new FakeStop { Password = "of the stop", Entry = new MoveEntry(Now, "of the stop", 2) };

        await RunAsync(stop, "called-off", () => Assert.Equal((FakeStop.Old, null), (stop.Password, stop.Entry)));
    }

    [Fact]
    public async Task AtAPurge_TheEntryGoes_AfterTheDatabaseWasSeenGone()
    {
        var stop = new FakeStop { Entry = new MoveEntry(Now, "of the stop", 2) };

        await RunAsync(stop, "departed-purge", () => Assert.NotNull(stop.Entry));

        Assert.Null(stop.Entry);
    }

    [Theory]
    [InlineData("accepted", true)]
    [InlineData("arriving", false)]
    [InlineData("departing", false)]
    [InlineData("called-off", false)]
    public async Task TheLoad_IsClosedOnlyWhenTheTenantIsAccepted(string example, bool closed) =>
        Assert.Equal((true, closed), await RunAsync(new FakeStop(), example));
}

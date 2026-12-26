using TenantManager.Api.Domain;
using TenantManager.Api.Recovery;
using TenantManager.Tests.GitOps;

namespace TenantManager.Tests.Recovery;

/// <summary>Only a signed list is written, only while no source has moved, and a kill at any point changes no verdict.</summary>
public sealed class SignedListTests : IClassFixture<SignersFixture>, IDisposable
{
    private static readonly DateTimeOffset PurgeDate = new(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);
    private readonly SignersFixture _people;
    private readonly RecoveryScenario _s;

    /// <summary>One tenant for each kind of verdict, all of them with something to write.</summary>
    public SignedListTests(SignersFixture people)
    {
        _people = people;
        _s = new RecoveryScenario(people);
        _s.Tenant("closed", "ready/1", "active/1", list: "ready/1", cluster: "suspended/1");
        _s.Tenant("held", "deleting/1", "active/1", list: "ready/1", cluster: "active/1", purgeAfter: PurgeDate);
        _s.Tenant("opened", "suspended/1", "suspended/1", list: "suspended/1", cluster: "suspended/1");
        _s.Order("opened", 1, "open");
        _s.Tenant("purged", "ready/1", offboard: 1, list: "ready/1");
        _s.Tenant("reused", "ready/1", offboard: 1, file: "suspended/2", list: "ready/1", cluster: "active/2");
        _s.Tenant("unlisted", cluster: "active/2");
    }

    public void Dispose() => _s.Dispose();

    private sealed class Killed : Exception;

    private const string Expected = "closed Suspended/1 keys[]; held Held/1 keys[]; initech Open/1 keys[]; opened Open/1 keys[]; purged Deleted/1 keys[1]; "
        + "reused Suspended/2 keys[1]; unlisted Suspended/2 keys[]";

    private void AssertWritten()
    {
        Assert.Equal("suspended/1 | suspended/1", _s.Now("closed"));
        Assert.Equal("suspended/1 held/1 | suspended/1", _s.Now("held"));
        Assert.Equal((null, PurgeDate), (_s.RowOf("held")!.PurgeAfter, _s.RowOf("held")!.PurgeNotBefore));
        Assert.Equal("ready/1 | active/1", _s.Now("initech"));
        Assert.Equal("provisioning/1 | active/1", _s.Now("opened"));
        Assert.Equal("deleted/1 | none", _s.Now("purged"));
        Assert.Equal("suspended/2 | suspended/2", _s.Now("reused"));
        Assert.Equal("suspended/2 | suspended/2", _s.Now("unlisted"));
    }

    private (int, string) Written() => (_s.Registry.Events.Count, _s.Repo.Log()[^1]);

    [Fact]
    public async Task TheListIsWritten_RowsFirst_ThenEveryFileInOnePush()
    {
        var steps = new List<string>();
        var headBefore = _s.Repo.Log()[^1];
        _s.Step = step =>
        {
            steps.Add(step);
            if (step == "push")
            {
                Assert.Equal(headBefore, _s.Repo.Log()[^1]); // no file before the last row
            }
            return Task.CompletedTask;
        };

        var (comparison, list, signatures) = await _s.CompareAndSign();
        var applied = await _s.Apply(list, signatures);

        Assert.Equal(Expected, RecoveryScenario.Verdicts(comparison));
        AssertWritten();
        Assert.Equal(["row closed", "row held", "row opened", "row purged", "row reused", "row unlisted", "push", "pushed"], steps);
        // `reused` and `purged` need no commit: their files are as wanted already.
        Assert.Equal((6, 4), (applied.Rows, applied.Files));
        Assert.Equal(_s.Repo.Log()[^1][..40], _s.Registry.Recorded!.Last);
        Assert.Equal(["Rita", "Sara"], applied.SignedBy);
        Assert.Equal("[\"Rita\",\"Sara\"]", _s.Registry.Events.Last(e => e.TenantId == "held").Detail!["signedBy"]!.ToJsonString());
        Assert.All(_s.Repo.Git(_s.Repo.Remote, "log", "--format=%G?|%GF", "main").Split('\n'), l => Assert.Equal($"G|{_people.Keys.Fingerprint}", l));
    }

    /// <summary>
    /// Killed at each step in turn; then the comparison runs again, with a new list and new signatures. The
    /// verdicts, the held purges with their dates and the listed keys are those of the first run.
    /// </summary>
    [Theory]
    [InlineData("row closed")]
    [InlineData("row held")]
    [InlineData("row opened")]
    [InlineData("row purged")]
    [InlineData("row reused")]
    [InlineData("row unlisted")]
    [InlineData("push")]
    [InlineData("pushed")]
    public async Task KilledAtAnyPoint_AndRunAgain_TheVerdictsAreTheSame(string at)
    {
        var (first, list, signatures) = await _s.CompareAndSign();
        _s.Step = step => step == at ? throw new Killed() : Task.CompletedTask;
        await Assert.ThrowsAsync<Killed>(() => _s.Apply(list, signatures));
        _s.Step = null;

        // The old list is of a registry that has moved: no second try with it.
        Assert.Contains("registry", (await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures))).Message);

        Assert.Equal(Expected, RecoveryScenario.Verdicts(first));
        var second = await _s.Recover();
        Assert.Equal(Expected, RecoveryScenario.Verdicts(second));
        Assert.Equal(RecoveryScenario.Dates(first), RecoveryScenario.Dates(second));
        Assert.Contains("2027-01-20T00:00:00Z", Assert.Single(RecoveryScenario.Dates(first)));
        AssertWritten();
        var last = await _s.Compare();
        Assert.Equal(Expected, RecoveryScenario.Verdicts(last));
        Assert.All(last.Entries, e => Assert.True(e.Row is null && e.File is null));
    }

    [Fact]
    public async Task WithoutTwoSignatures_NothingIsWritten()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var before = Written();

        await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list));
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures[0]));
        await File.AppendAllTextAsync(list, " ");
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures));

        Assert.Equal(before, Written());
    }

    /// <summary>Two signatures under a list that the program did not make: a verdict changed by hand, with good sources.</summary>
    [Fact]
    public async Task ASignedListThatSaysSomethingElse_IsRefused()
    {
        var (_, list, _) = await _s.CompareAndSign();
        await File.WriteAllTextAsync(list, (await File.ReadAllTextAsync(list)).Replace("closed  generation 1  SUSPENDED", "closed  generation 1  OPEN"));
        var before = Written();

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() =>
            _s.Apply(list, _people.Keys.Sign(list, _people.Rita), _people.Keys.Sign(list, _people.Sara)));

        Assert.Contains("is not the one that the comparison makes", refused.Message);
        Assert.Equal(before, Written());
    }

    [Theory]
    [InlineData("registry")]
    [InlineData("tenants repository")]
    [InlineData("last known list")]
    [InlineData("cluster pool-a")]
    [InlineData("incident file")]
    public async Task WhenASourceMovedSinceTheList_NothingIsWritten_AndItIsNamed(string source)
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        switch (source)
        {
            case "registry": await _s.Registry.SuspendAsync("initech", new("operator-1", "r"), CancellationToken.None); break;
            case "tenants repository": _s.Push("initech", RecoveryScenario.File("initech", "suspended", 1)); break;
            case "last known list": _s.Known("initech", "ring", "early"); break;
            case "cluster pool-a": _s.Cluster("initech", "suspended", 1); break;
            default: _s.Order("initech", 1, "suspend"); break;
        }
        var before = Written();

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures));

        Assert.Contains($"moved since the list was made: {source};", refused.Message);
        Assert.Equal(before, Written());
    }

    /// <summary>A request that an instance still takes, between the reading and the row.</summary>
    [Fact]
    public async Task ARowThatChangesUnderTheWriting_IsNotOverwritten_AndNoFileIsWritten()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var head = _s.Repo.Log()[^1];
        _s.Step = step =>
        {
            if (step == "row closed") // `held` is the next one
            {
                _s.Registry.Seed(_s.RowOf("held")! with { UpdatedAt = DateTimeOffset.UtcNow });
            }
            return Task.CompletedTask;
        };

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures));

        Assert.Contains("the row of held", refused.Message);
        Assert.Equal("deleting/1 | active/1", _s.Now("held"));
        Assert.Equal(head, _s.Repo.Log()[^1]);
    }

    /// <summary>The files are decided on the rows. A row that changes after the last one was written, and before the push: no file is written.</summary>
    [Fact]
    public async Task ARowThatChangesBeforeTheFiles_StopsThePush()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var head = _s.Repo.Log()[^1];
        _s.Step = async step =>
        {
            if (step == "row unlisted") // the last row
            {
                await _s.Registry.SuspendAsync("initech", new("operator-1", "r"), CancellationToken.None);
            }
        };

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures));

        Assert.Contains("initech", refused.Message);
        Assert.Equal(head, _s.Repo.Log()[^1]);
    }

    /// <summary>An old tenant-manager with a push on its way: the head moves between the last look and the push. No second try.</summary>
    [Fact]
    public async Task AHeadThatMovesUnderThePush_IsRefused_AndNotWrittenOver()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        _s.Step = step =>
        {
            if (step == "push")
            {
                _s.Push("closed", RecoveryScenario.File("closed", "active", 1) + "\n");
            }
            return Task.CompletedTask;
        };

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures));

        Assert.Contains("back to the comparison", refused.Message);
        Assert.EndsWith("edit tenants/closed.yaml", _s.Repo.Log()[^1]);
        _s.Step = null;
        Assert.Equal(Expected, RecoveryScenario.Verdicts(await _s.Recover()));
        AssertWritten();
    }

    /// <summary>The Git host is restored from an older copy under the push: an ordinary push would pass, because the old head is an ancestor.</summary>
    [Fact]
    public async Task AHeadThatGoesBackUnderThePush_IsRefusedToo()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var older = _s.Repo.Git(_s.Repo.Remote, "rev-parse", "main~3");
        _s.Step = step =>
        {
            if (step == "push")
            {
                _s.Repo.Git(_s.Repo.Remote, "update-ref", "refs/heads/main", older);
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures));

        Assert.Equal(older, _s.Repo.Git(_s.Repo.Remote, "rev-parse", "main"));
    }

    [Fact]
    public async Task WhileANormalInstanceRuns_TheCommandNeitherComparesNorWrites()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var before = Written();
        _s.Registry.NormalInstanceRuns = true;

        Assert.Contains("normal mode", (await Assert.ThrowsAsync<RecoveryRefusedException>(_s.Compare)).Message);
        Assert.Contains("normal mode", (await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures))).Message);

        Assert.Equal(before, Written());
    }

    [Fact]
    public async Task WhileTheCommandRuns_NoNormalInstanceStartsToWrite_AndAfterItOneMay()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var held = new List<bool>();
        _s.Step = async _ => held.Add(await _s.Registry.HeldAsync(CancellationToken.None));

        await _s.Apply(list, signatures);

        Assert.NotEmpty(held);
        Assert.DoesNotContain(true, held);
        Assert.True(await _s.Registry.HeldAsync(CancellationToken.None));
    }

    /// <summary>
    /// After a completed recovery the registry is the repository's again, and a normal instance goes on from the
    /// head that the list left: the one it wrote, or, when no file had to be written, the one it was made from.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterACompletedRecovery_ANormalInstanceWritesAgain(bool killedAfterThePush)
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        if (killedAfterThePush)
        {
            _s.Step = step => step == "pushed" ? throw new Killed() : Task.CompletedTask;
            await Assert.ThrowsAsync<Killed>(() => _s.Apply(list, signatures));
            _s.Step = null;
            Assert.NotNull(await _s.Registry.WhyNotAsync(_s.Repo.Log()[^1][..40], CancellationToken.None)); // until a run has read it all back
        }
        else
        {
            await _s.Apply(list, signatures);
        }
        await _s.Recover(); // nothing is left to write
        var options = _s.Repo.Options("normal");
        var writer = new TenantManager.Api.GitOps.GitCliWriter(options, new FakePurgeLookup(), _s.Registry);
        await _s.Registry.SuspendAsync("initech", new("operator-1", "r"), CancellationToken.None);

        await writer.WriteTenantAsync(TenantManager.Api.GitOps.OutboxProcessor.SpecOf(_s.RowOf("initech")!), CancellationToken.None);

        Assert.Equal("suspended/1 | suspended/1", _s.Now("initech"));
    }

    /// <summary>The newer files were right and only rows had to change: the registry has to know that head too, or a normal start would stop at it.</summary>
    [Fact]
    public async Task AListWithoutAnyFile_LeavesTheRegistryWithTheHeadThatItWasMadeFrom()
    {
        await _s.Recover();
        _s.Tenant("late", "ready/1", "suspended/1", cluster: "suspended/1");
        var head = _s.Repo.Log()[^1][..40];
        Assert.NotEqual(head, _s.Registry.Recorded!.Last);
        var (_, list, signatures) = await _s.CompareAndSign();

        var applied = await _s.Apply(list, signatures);

        Assert.Equal((1, 0), (applied.Rows, applied.Files));
        Assert.Equal(head, _s.Repo.Log()[^1][..40]);
        Assert.Equal(head, _s.Registry.Recorded.Last);
    }

    [Fact]
    public async Task AClusterThatWasReadBeforeTheListWasMade_HasToBeReadAgain()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        var inputs = _s.Inputs();
        File.SetLastWriteTimeUtc(inputs.Clusters["pool-a"]!, DateTime.UtcNow.AddMinutes(-5));
        var before = Written();

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(inputs, list, signatures));

        Assert.Contains("read cluster pool-a again", refused.Message);
        Assert.Equal(before, Written());
    }

    [Fact]
    public async Task AnEmptyRepository_OrNoLastKnownList_CountsOnlyWhenAPersonSaysSo()
    {
        using var empty = new GitTestRepo(_people.Keys);
        var run = new RecoveryRun(_s.Registry, empty.Options("recovery"), new RecoveryOptions { Enabled = true, Contact = "x" }, TimeProvider.System);

        Assert.Contains("empty", (await Assert.ThrowsAsync<RecoveryRefusedException>(() => run.CompareAsync(_s.Inputs(), CancellationToken.None))).Message);
        _s.ListMissing = true;
        var list = await run.CompareAsync(_s.Inputs(acceptEmpty: true), CancellationToken.None);

        Assert.Contains("tenants repository: EMPTY", list.Text);
        Assert.Contains("last known list: MISSING", list.Text);
    }
}

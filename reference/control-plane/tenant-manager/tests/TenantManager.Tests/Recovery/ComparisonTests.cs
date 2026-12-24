using TenantManager.Api.Domain;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Recovery;

/// <summary>From the sources to the registry and the repository: what the signed list writes, and what a second run says.</summary>
public sealed class ComparisonTests(SignersFixture people) : IClassFixture<SignersFixture>, IDisposable
{
    private static readonly Audit Somebody = new("alice", "r");
    private readonly RecoveryScenario _s = new(people);

    public void Dispose() => _s.Dispose();

    /// <summary>Recovers, and says that a second run finds the same verdicts and dates, and nothing to write.</summary>
    private async Task<Comparison> Recover()
    {
        var first = await _s.Recover();
        var second = await _s.Compare();
        Assert.Equal(RecoveryScenario.Verdicts(first), RecoveryScenario.Verdicts(second));
        Assert.Equal(RecoveryScenario.Dates(first), RecoveryScenario.Dates(second));
        Assert.All(second.Entries, e => Assert.True(e.Row is null && e.File is null, $"{e.Id} would be written again"));
        return first;
    }

    private static Entry Of(Comparison c, string id = "acme") => Assert.Single(c.Entries, e => e.Id == id);

    private Task<RegistryResult> Resume(string id = "acme") => _s.Registry.ResumeAsync(id, Somebody, CancellationToken.None);

    private Task<RegistryResult> Confirm(int graceDays = 30) => _s.Registry.ConfirmPurgeAsync("acme", 1, graceDays, Somebody, CancellationToken.None);

    public static TheoryData<string?, string?, int, string, string> Table()
    {
        var data = new TheoryData<string?, string?, int, string, string>();
        (string?, string[])[] rows =
        [
            ("ready", ["Open", "Suspended", "Held", "Deleted", "Open"]),
            ("suspended", ["Suspended", "Suspended", "Held", "Deleted", "Suspended"]),
            ("deleting", ["Held", "Held", "Held", "Deleted", "Held"]),
            ("deleted", ["Deleted", "Deleted", "Deleted", "Deleted", "Deleted"]),
            (null, ["Open", "Suspended", "Held", "Deleted", "Suspended"]), // no copy but the list, which says suspended
        ];
        (string? File, int Offboard)[] columns = [("active/1", 0), ("suspended/1", 0), ("purge/1", 0), (null, 1), (null, 0)];
        foreach (var (row, verdicts) in rows)
        {
            for (var i = 0; i < columns.Length; i++)
            {
                var written = verdicts[i] switch
                {
                    "Open" => (row is null ? "provisioning/1" : "ready/1") + " | active/1",
                    "Suspended" => "suspended/1 | suspended/1",
                    "Held" => "suspended/1 held/1 | suspended/1",
                    _ => "deleted/1 | none",
                };
                data.Add(row is null ? null : row + "/1", columns[i].File, columns[i].Offboard, verdicts[i], written);
            }
        }
        return data;
    }

    /// <summary>Every cell of the design's table, from the sources to the row and the file.</summary>
    [Theory]
    [MemberData(nameof(Table))]
    public async Task EveryCellOfTheTable(string? row, string? file, int offboard, string verdict, string written)
    {
        _s.StampLost = true; // the copies decide; the cluster adds its voice in the tests below
        _s.Tenant("acme", row, file, offboard, list: row is null && file is null && offboard == 0 ? "suspended/1" : null);

        var list = await Recover();

        Assert.Equal(verdict, Of(list).Verdict.Kind.ToString());
        Assert.Equal(written, _s.Now("acme"));
        Assert.Equal("ready/1 | active/1", _s.Now("initech"));
    }

    [Fact]
    public async Task F1_ASuspensionThatOnlyTheClusterKnows_IsWrittenToRowAndFile_AndF6_CanBeResumed()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "suspended/1");

        await Recover();

        Assert.Equal("suspended/1 | suspended/1", _s.Now("acme"));
        Assert.Equal(EventKinds.Suspended, _s.Registry.Events[^1].Kind);
        Assert.Equal(ResultKind.Accepted, (await Resume()).Kind);
    }

    [Fact]
    public async Task F6_ASuspendedRowWithoutItsEvent_GetsOne()
    {
        _s.Tenant("acme", file: "suspended/1", cluster: "suspended/1");
        _s.Registry.Seed(RecoveryScenario.Row("acme", "suspended", 1));

        await Recover();

        Assert.Equal(ResultKind.Accepted, (await Resume()).Kind);
    }

    [Fact]
    public async Task F1_ATenantThatIsNotOnItsLivingCluster_IsNotOpened()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1");

        Assert.Contains("is not on its living cluster", string.Join(" ", Of(await Recover()).Verdict.Reasons));
        Assert.Equal("suspended/1 | suspended/1", _s.Now("acme"));
    }

    [Fact]
    public async Task F2_AnIdUsedAgain_KeepsItsLiveTenant_AndTheOldKeysAreListed_AlsoInASecondRun()
    {
        _s.Tenant("acme", "ready/1", offboard: 1, file: "active/2", list: "ready/1", cluster: "active/2");

        var list = await Recover();

        Assert.Equal("provisioning/2 | active/2", _s.Now("acme"));
        Assert.Equal([1], Of(list).OldKeys);
        Assert.Contains("1 old keys", list.Text);
    }

    [Fact]
    public async Task F2_KeysOfAPurgedTenant_AreListed_AndThoseOfAHeldPurgeAreNot()
    {
        _s.Tenant("acme", "ready/1", offboard: 1);
        _s.Tenant("globex", "deleting/1", "purge/1", cluster: "purge/1");

        var list = await Recover();

        Assert.Equal([1], Of(list).OldKeys);
        Assert.Empty(Of(list, "globex").OldKeys);
    }

    [Fact]
    public async Task F3_TheGitHostComesBackOlder_TheLivingRegistryWins()
    {
        _s.Tenant("acme", "suspended/1", "active/1", list: "ready/1", cluster: "suspended/1");

        await Recover();

        Assert.Equal("suspended/1 | suspended/1", _s.Now("acme"));
    }

    [Fact]
    public async Task F4_AHeldPurge_IsHeldAgain_AndItsMarkNamesPurgeAndGeneration()
    {
        _s.Tenant("acme", "ready/3", "purge/3", list: "ready/3", cluster: "active/3");

        await Recover();

        var mark = _s.RowOf("acme")!.HeldPurge!;
        Assert.Equal(3, mark.Generation);
        Assert.Equal("INC-1: tenant file purge/3", mark.Reason);
        Assert.Equal(ResultKind.Conflict, (await Resume()).Kind);
        Assert.Equal(EventKinds.PurgeHeld, _s.Registry.Events[^1].Kind);
    }

    /// <summary>The purge that a person confirms runs on the date that its approval had set, whichever copy knew it.</summary>
    [Theory]
    [InlineData("row", 20)]
    [InlineData("row", -3)]
    [InlineData("list", 20)]
    public async Task AHeldPurge_KeepsTheDateOfItsApproval_AndTheListShowsIt(string copy, int days)
    {
        var date = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(days), TimeSpan.Zero);
        _s.Tenant("acme", copy == "row" ? "deleting/1" : "suspended/1", "purge/1", list: "deleting/1", cluster: "suspended/1", purgeAfter: copy == "row" ? date : null);
        if (copy == "list")
        {
            _s.Known("acme", "purgeNotBefore", date.ToString("O"));
        }

        var list = await Recover();

        Assert.Equal((null, date), (_s.RowOf("acme")!.PurgeAfter, _s.RowOf("acme")!.PurgeNotBefore));
        Assert.Equal([$"  date    the purge may not run before {date:yyyy-MM-ddTHH:mm:ssZ}, also when it is confirmed earlier"], RecoveryScenario.Dates(list));
        Assert.Equal(ResultKind.Accepted, (await Confirm()).Kind);
        Assert.Equal(days > 0 ? date.UtcDateTime.Date : DateTime.UtcNow.Date, _s.RowOf("acme")!.PurgeAfter!.Value.UtcDateTime.Date);
    }

    /// <summary>Two copies with two dates: the later one, whichever copy has it.</summary>
    [Theory]
    [InlineData(5, 20)]
    [InlineData(20, 5)]
    public async Task TwoDatesForOnePurge_TheLaterCounts(int inTheRow, int onTheList)
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        _s.Tenant("acme", "deleting/1", "purge/1", list: "deleting/1", cluster: "suspended/1", purgeAfter: today.AddDays(inTheRow));
        _s.Known("acme", "purgeNotBefore", today.AddDays(onTheList).ToString("O"));

        await Recover();

        Assert.Equal(today.AddDays(20), _s.RowOf("acme")!.PurgeNotBefore);
    }

    [Fact]
    public async Task AHeldPurge_WhoseDateNobodyKnows_SaysSo_AndHasAWholeGracePeriod_WhichALaterRunDoesNotMove()
    {
        _s.Tenant("acme", "ready/1", "purge/1", cluster: "active/1");

        Assert.Equal(["  date    of the purge not known: a whole grace period counts from the confirmation"], RecoveryScenario.Dates(await Recover()));

        await Confirm(graceDays: 30);
        var date = _s.RowOf("acme")!.PurgeAfter!.Value;
        Assert.InRange(date - DateTimeOffset.UtcNow, TimeSpan.FromDays(29.9), TimeSpan.FromDays(30));

        // The comparison again, for another reason: the confirmation has to be repeated, the date stays.
        await Recover();
        Assert.Equal((null, date), (_s.RowOf("acme")!.PurgeAfter, _s.RowOf("acme")!.PurgeNotBefore));
        await Confirm(graceDays: 30);
        Assert.Equal(date, _s.RowOf("acme")!.PurgeAfter);
    }

    [Fact]
    public async Task F5_AnOpeningByName_IsRespectedByASecondRun_AndNeverOpensAPurge()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", list: "suspended/1", cluster: "suspended/1");
        _s.Tenant("globex", "deleting/1", "purge/1", list: "deleting/1", cluster: "suspended/1");
        _s.Order("acme", 1, "open");
        _s.Order("globex", 1, "open");

        await Recover();

        Assert.Equal("provisioning/1 | active/1", _s.Now("acme"));
        Assert.Contains(_s.Registry.Events, e => e.TenantId == "acme" && e.Kind == EventKinds.Resumed);
        Assert.Equal("suspended/1 held/1 | suspended/1", _s.Now("globex"));
    }

    /// <summary>The opening and then a closing by hand: the last name counts, and the way back is the comparison.</summary>
    [Fact]
    public async Task AnUrgentClosingByName_AfterTheOpening_ClosesAgain()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", cluster: "suspended/1");
        _s.Order("acme", 1, "open");
        await _s.Recover();
        _s.Order("acme", 1, "suspend");

        await Recover();

        Assert.Equal("suspended/1 | suspended/1", _s.Now("acme"));
    }

    [Fact]
    public async Task F7_NotDeletedWhileItsObjectsExist_HeldInstead()
    {
        _s.Tenant("acme", "deleting/1", offboard: 1, cluster: "purge/1");

        await Recover();

        Assert.Equal("suspended/1 held/1 | suspended/1", _s.Now("acme"));
    }

    [Fact]
    public async Task F8_NoRow_AnOffboardCommitAndAnOlderList_MakesNoTenantAgain()
    {
        _s.Tenant("acme", offboard: 1, list: "ready/1");

        await Recover();

        Assert.Equal("deleted/1 | none", _s.Now("acme"));
    }

    [Fact]
    public async Task ATenantThatOnlyItsClusterKnows_IsSuspended_WithWhatTheLabelsSay()
    {
        _s.Tenant("acme", cluster: "active/4");

        var list = await Recover();

        Assert.Equal("suspended/4 | suspended/4", _s.Now("acme"));
        Assert.Contains("class unknown", list.Text);
        Assert.Contains("display name unknown", list.Text);
    }

    [Fact]
    public async Task SomethingLeftOnTheCluster_ThatNobodyKnows_IsReported_AndNothingIsWritten()
    {
        _s.Cluster("acme", "active", 0);

        Assert.Equal(VerdictKind.Unknown, Of(await Recover()).Verdict.Kind);
        Assert.Equal("none | none", _s.Now("acme"));
    }

    /// <summary>
    /// An offboarding that was approved waits for a person after the comparison: its date stops acting and is
    /// kept. It is held, not an ordinary suspension that one operator could lift.
    /// </summary>
    [Theory]
    [InlineData("row")]
    [InlineData("list")]
    [InlineData("event")] // approved before the registry kept a date
    public async Task AnApprovedOffboarding_IsHeld_AndItsDateIsKept(string copy)
    {
        DateTimeOffset? date = copy == "event" ? null : new DateTimeOffset(DateTime.UtcNow.Date.AddDays(12), TimeSpan.Zero);
        _s.Tenant("acme", copy == "list" ? "ready/1" : "suspended/1", "suspended/1", list: "suspended/1", cluster: "suspended/1", purgeAfter: copy == "row" ? date : null);
        if (copy == "list")
        {
            _s.Known("acme", "purgeNotBefore", date!.Value.ToString("O"));
        }
        if (copy == "event")
        {
            _s.Registry.AddEvent("acme", 1, EventKinds.OffboardingApproved, "bob");
        }

        var list = await Recover();

        Assert.Equal(VerdictKind.Held, Of(list).Verdict.Kind);
        Assert.Equal((null, date), (_s.RowOf("acme")!.PurgeAfter, _s.RowOf("acme")!.PurgeNotBefore));
        Assert.Single(RecoveryScenario.Dates(list));
        Assert.Equal(ResultKind.Conflict, (await Resume()).Kind);
        Assert.Equal(ResultKind.Accepted, (await Confirm()).Kind);
        if (date is not null)
        {
            Assert.Equal(date, _s.RowOf("acme")!.PurgeAfter);
        }
    }

    /// <summary>
    /// The service writes the list, the platform is lost, and only the list is left: it says of every tenant
    /// what the registry said, a purge that waits included, with its date or without one.
    /// </summary>
    [Fact]
    public async Task TheLastKnownList_SaysWhatTheRegistrySaid()
    {
        var date = new DateTimeOffset(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);
        _s.Tenant("active", "ready/1");
        _s.Tenant("closed", "suspended/1");
        _s.Tenant("approved", "suspended/1", purgeAfter: date);
        _s.Tenant("dateless", "suspended/1");
        _s.Registry.AddEvent("dateless", 1, EventKinds.OffboardingApproved, "bob");
        _s.Tenant("purging", "deleting/1", purgeAfter: date);
        _s.Tenant("gone", "deleted/3");
        var held = RecoveryScenario.Row("held", "suspended", 2) with { HeldPurge = new HeldPurge(2, date, "INC-0") };
        _s.Registry.Seed(held);
        _s.Registry.Seed(held with { Id = "helddate", PurgeNotBefore = date });
        _s.StampLost = true;
        await _s.MakeKnownList();
        var before = await _s.Compare();

        foreach (var id in new[] { "active", "closed", "approved", "dateless", "purging", "gone", "held", "helddate" })
        {
            _s.Registry.Forget(id);
        }
        var after = await _s.Compare();

        Assert.Equal("active Open/1 keys[]; approved Held/1 keys[]; closed Suspended/1 keys[]; dateless Held/1 keys[]; gone Deleted/3 keys[]; "
            + "held Held/2 keys[]; helddate Held/2 keys[]; initech Open/1 keys[]; purging Held/1 keys[]", RecoveryScenario.Verdicts(before));
        Assert.Equal(RecoveryScenario.Verdicts(before), RecoveryScenario.Verdicts(after));
        Assert.Equal(RecoveryScenario.Dates(before), RecoveryScenario.Dates(after));
        Assert.Equal(3, RecoveryScenario.Dates(after).Count(d => d.Contains("2027-01-20T00:00:00Z")));
        Assert.Equal(2, RecoveryScenario.Dates(after).Count(d => d.Contains("not known")));
    }

    /// <summary>Somebody asked to withdraw a confirmed purge; the comparison again. Both are still there, and nothing can be confirmed over it.</summary>
    [Fact]
    public async Task AnOpenWithdrawal_SurvivesTheComparison()
    {
        _s.Tenant("acme", "deleting/1", "purge/1", cluster: "purge/1");
        await _s.Recover();
        await Confirm();
        await _s.Registry.RequestPurgeWithdrawalAsync("acme", 1, new("carol", "r"), CancellationToken.None);

        await Recover();

        Assert.Equal("carol", _s.RowOf("acme")!.PurgeWithdrawalBy);
        Assert.NotNull(_s.RowOf("acme")!.HeldPurge);
        Assert.Equal(ResultKind.Conflict, (await Confirm()).Kind);
    }

    /// <summary>A file that a commit removed without offboarding the tenant: if it said "closed", that is not forgotten.</summary>
    [Theory]
    [InlineData("active", VerdictKind.Open)]
    [InlineData("suspended", VerdictKind.Suspended)]
    [InlineData("purge", VerdictKind.Held)]
    public async Task AFileRemovedByAnotherCommit_StillCloses(string lifecycle, VerdictKind verdict)
    {
        _s.Tenant("acme", "ready/1", lifecycle + "/1", cluster: "active/1");
        _s.Repo.Remove("acme", "fault", people.Keys.Fingerprint);

        Assert.Equal(verdict, Of(await Recover()).Verdict.Kind);
    }

    [Fact]
    public async Task EntriesThatWaitInTheOutbox_AreClosed_AlsoWhereTheRowStays()
    {
        await _s.Registry.OnboardAsync(new("acme", "Acme", "prod", "standard", "pool-a", "customer", "standard"), Somebody, CancellationToken.None);
        _s.Tenant("acme", file: "active/1", cluster: "active/1");
        Assert.Contains("acme", await _s.Registry.TenantsWithPendingOutboxAsync(CancellationToken.None));

        await Recover();

        Assert.Empty(await _s.Registry.TenantsWithPendingOutboxAsync(CancellationToken.None));
        Assert.Equal("provisioning/1 | active/1", _s.Now("acme"));
        Assert.Equal(EventKinds.OutboxClosed, _s.Registry.Events[^1].Kind);
    }

    [Fact]
    public async Task ATierChangeUnderWay_WaitsForAPerson_WhoNamesTheCopyThatCounts()
    {
        _s.Tenant("acme", "ready/1", cluster: "active/1");
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1, "premium", "standard-to-premium"));
        _s.Tenant("globex", "ready/1", "active/1", cluster: "suspended/1"); // its change is clear, and waits with the list
        var (undecided, list, signatures) = await _s.CompareAndSign();
        Assert.NotNull(Of(undecided).Undecided);
        Assert.Null(Of(undecided).Row);
        Assert.Null(Of(undecided).File);
        Assert.Contains("acme", (await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures))).Message);
        Assert.Equal("ready/1 | active/1", _s.Now("acme"));
        Assert.Equal("ready/1 | active/1", _s.Now("globex"));

        _s.Order("acme", 1, "settings", "file");
        await Recover();
        Assert.Equal("suspended/1 | suspended/1", _s.Now("globex"));

        var row = _s.RowOf("acme")!;
        Assert.Equal((TenantStates.Migrating, "premium", "copy"), (row.State, row.Tier, row.MovePhase));
        Assert.Contains("move: \"standard-to-premium\"", _s.FileOf("acme"));
    }

    [Fact]
    public async Task AnUrgentSuspensionThatNamesAnotherGeneration_StopsTheList_InsteadOfLeavingTheTenantOpen()
    {
        _s.Tenant("acme", "ready/2", "active/2", cluster: "active/2");
        _s.Order("acme", 1, "suspend");

        Assert.Contains("generation 1", Of(await _s.Compare()).Undecided);
    }

    [Fact]
    public async Task TheRepositoryIsRefused_WhenItsHeadIsNotTheServices()
    {
        _s.PushUnsigned("acme", RecoveryScenario.File("acme", "active", 1));

        Assert.Contains("not signed", (await Assert.ThrowsAsync<RecoveryRefusedException>(_s.Compare)).Message);
    }

    [Fact]
    public async Task ACluster_ThatACopyNamesAndNobodyRead_StopsTheComparison()
    {
        _s.Registry.Seed(RecoveryScenario.Row("acme", "ready", 1) with { Cluster = "pool-b" });

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(_s.Compare);

        Assert.Contains("pool-b", refused.Message);
        Assert.Contains("acme", refused.Message);
    }

    /// <summary>The list says what it is made of, every verdict with its reason, and nothing in it can pass for another line.</summary>
    [Fact]
    public async Task TheList_CanBeRead_AndTextFromTheSourcesCannotForgeALine()
    {
        _s.Tenant("acme", "ready/1", "suspended/1", list: "ready/1", cluster: "active/1");
        _s.Registry.Seed(_s.RowOf("acme")! with { DisplayName = "Acme\n\nglobex  generation 1  OPEN" });

        var text = (await _s.Compare()).Text;

        Assert.StartsWith("COMPARISON OF THE TENANTS, incident INC-1\nmade at ", text);
        Assert.Contains("commit " + _s.Repo.Log()[^1][..40], text);
        Assert.Contains("\nacme  generation 1  SUSPENDED\n", text);
        Assert.Contains("  why     generation 1, suspended: tenant file suspended/1\n", text);
        Assert.Contains("  copies  registry active/1 | tenant file suspended/1 | last known list active/1 | cluster active/1\n", text);
        Assert.Contains("\ninitech  generation 1  OPEN\n", text);
        Assert.DoesNotContain("\nglobex", text);
        Assert.Contains("1 rows to write, 0 files to write, 0 files to remove, 0 purges held, 0 old keys", text);
    }
}

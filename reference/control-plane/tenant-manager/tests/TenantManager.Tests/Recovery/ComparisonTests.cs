using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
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
            ("ready", ["Open", "Suspended", "Held", "Deleted", "Open"]), // without a file it is written, and has to be seen applied again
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
                    "Open" => (row is not null && columns[i].File is not null ? "ready/1" : "provisioning/1") + " | active/1",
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
        // The copies decide: the living cluster has the tenant as active, or, for a deleted one, nothing of it.
        _s.Tenant("acme", row, file, offboard, list: row is null && file is null && offboard == 0 ? "suspended/1" : null,
            cluster: verdict == "Deleted" ? null : "active/1");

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

    private static string DataLine(Comparison c, string id = "acme") =>
        c.Text.Split("\n\n").Single(e => e.StartsWith(id + "  ", StringComparison.Ordinal)).Split('\n').Single(l => l.StartsWith("  data ", StringComparison.Ordinal));

    /// <summary>What tells that the data of a held purge is gone, in the order of the design; in doubt, gone.</summary>
    [Theory]
    [InlineData("row", TenantData.Gone)]
    [InlineData("list", TenantData.Gone)]
    [InlineData("event", TenantData.Gone)]
    [InlineData("restored after the event", null)]
    [InlineData("database absent", TenantData.Gone)]
    [InlineData("database present", null)]
    [InlineData("database absent, not applied yet", TenantData.Unknown)]
    [InlineData("no database object", TenantData.Unknown)]
    [InlineData("cluster lost", TenantData.Gone)]
    public async Task AHeldPurge_RecordsWhetherItsDataIsGone(string evidence, string? data)
    {
        _s.Tenant("acme", "deleting/1", "purge/1", list: "deleting/1", cluster: "purge/1");
        _s.Database("acme", "present"); // an empty one may have come back: it does not outweigh the first three
        switch (evidence)
        {
            case "row": _s.Registry.Seed(_s.RowOf("acme")! with { DataGone = TenantData.Gone }); break;
            case "list": _s.Known("acme", "data", "gone"); break;
            case "event": _s.Registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager"); break;
            case "restored after the event":
                _s.Registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
                _s.Registry.AddEvent("acme", 1, EventKinds.DataRestored, "alice");
                break;
            case "database absent": _s.Database("acme", "absent"); break;
            case "database absent, not applied yet": _s.Database("acme", "absent", applied: false); break;
            case "no database object": _s.Database("acme", null); break;
            case "cluster lost": _s.StampLost = true; break;
        }

        var list = await Recover();

        Assert.Equal(VerdictKind.Held, Of(list).Verdict.Kind);
        Assert.Equal(data, _s.RowOf("acme")!.DataGone);
        Assert.Contains(data switch
        {
            TenantData.Gone => "gone, only the restore of ADR 0016 brings it back",
            TenantData.Unknown => "not known",
            _ => "there",
        }, DataLine(list));
        Assert.Contains(data ?? "there", DataLine(await _s.Compare()).Replace("not known", "unknown")); // the second run says the same
    }

    /// <summary>J4: after the first sync an empty database is there, applied. The mark in the row outweighs it.</summary>
    [Theory]
    [InlineData("absent")]
    [InlineData(null)]
    public async Task ASecondComparison_AfterTheSyncMadeAnEmptyDatabase_StillSaysGone(string? before)
    {
        _s.Tenant("acme", "ready/1", "purge/1", cluster: "purge/1");
        _s.Database("acme", before);
        await _s.Recover();
        var data = _s.RowOf("acme")!.DataGone;
        Assert.NotNull(data);
        _s.Cluster("acme", "suspended", 1);
        _s.Database("acme", "present");

        await Recover();

        Assert.Equal(data, _s.RowOf("acme")!.DataGone);
    }

    /// <summary>J3: withdrawn by two people, and opened by name in a new comparison: it does not open without its data.</summary>
    [Fact]
    public async Task WithTheDataGone_AnOpeningByName_DoesNotCount_UntilARestoreIsRecorded()
    {
        _s.Tenant("acme", "ready/1", "purge/1", cluster: "purge/1");
        _s.Database("acme", "absent");
        await _s.Recover();
        await _s.Registry.RequestPurgeWithdrawalAsync("acme", 1, new("alice", "r"), CancellationToken.None);
        await _s.Registry.ApprovePurgeWithdrawalAsync("acme", 1, new("bob", "r"), CancellationToken.None);
        _s.Cluster("acme", "suspended", 1);
        _s.Database("acme", "present");
        _s.Order("acme", 1, "open");

        var closed = await Recover();

        Assert.Equal((VerdictKind.Suspended, TenantData.Gone), (Of(closed).Verdict.Kind, _s.RowOf("acme")!.DataGone));
        Assert.Contains("restore", string.Join(" ", Of(closed).Verdict.Reasons));
        Assert.Contains("gone", DataLine(closed));

        await _s.Registry.RecordDataRestoreAsync("acme", 1, new("alice", "r"), CancellationToken.None);
        Assert.Equal(VerdictKind.Suspended, Of(await Recover()).Verdict.Kind); // the old order opens nothing after the restore
        Assert.Null(_s.RowOf("acme")!.DataGone);
        Assert.Equal(ResultKind.Accepted, (await _s.Registry.ResumeAsync("acme", new("bruno", "r"), CancellationToken.None)).Kind);
    }

    /// <summary>
    /// The cluster is lost, and the databases with it: a new one has empty databases under the same names.
    /// Whatever a tenant's state is, it is closed and marked, and the list says it of each and counts them.
    /// </summary>
    [Fact]
    public async Task OnALostCluster_EveryTenantLosesItsData_AndNobodyIsOpen()
    {
        _s.StampLost = true;
        _s.Tenant("active", "ready/1", "active/1", list: "ready/1");
        _s.Tenant("closed", "suspended/1", "suspended/1", list: "suspended/1");
        _s.Tenant("gone", "deleted/1", offboard: 1);
        _s.Tenant("held", "deleting/1", "purge/1");
        _s.Tenant("listed", list: "ready/2");
        _s.Order("closed", 1, "open"); // by name, and it does not count

        var list = await Recover();

        Assert.Equal("active Suspended/1 keys[]; closed Suspended/1 keys[]; gone Deleted/1 keys[]; held Held/1 keys[]; initech Suspended/1 keys[]; listed Suspended/2 keys[]",
            RecoveryScenario.Verdicts(list));
        Assert.Contains("1 purges held, 5 without their data, ", list.Text);
        Assert.Contains("Open after this: nobody", list.Text);
        foreach (var id in new[] { "active", "closed", "held", "initech", "listed" })
        {
            Assert.Equal(TenantData.Gone, _s.RowOf(id)!.DataGone);
            Assert.Contains("gone, only the restore of ADR 0016 brings it back (its cluster pool-a is declared lost)", DataLine(list, id));
            Assert.Contains("\"suspended\"", _s.FileOf(id));
        }
        Assert.Null(_s.RowOf("gone")!.DataGone);
        Assert.Equal(ResultKind.Conflict, (await Resume("active")).Kind);
        await _s.Registry.RecordDataRestoreAsync("active", 1, new("bob", "r"), CancellationToken.None);
        Assert.Equal(ResultKind.Accepted, (await Resume("active")).Kind);
    }

    /// <summary>
    /// The incident file is written by hand, so nobody can tell who wrote an opening. After a recorded restore
    /// none counts: only the resume of another person, who signs in, opens the tenant.
    /// </summary>
    [Fact]
    public async Task AfterARestore_NoOpeningByNameCounts_AndTheListSaysWhoRecordedIt()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", cluster: "suspended/1");
        _s.Registry.Seed(_s.RowOf("acme")! with { DataGone = TenantData.Gone });
        await _s.Registry.RecordDataRestoreAsync("acme", 1, Somebody, CancellationToken.None); // alice
        _s.Order("acme", 1, "open"); // by Bruno, who says so

        var list = await Recover();

        Assert.Equal(VerdictKind.Suspended, Of(list).Verdict.Kind);
        Assert.Contains("the opening by Bruno does not count: alice recorded the restore", string.Join(" ", Of(list).Verdict.Reasons));
        Assert.Equal(ResultKind.Conflict, (await Resume()).Kind); // alice
        Assert.Equal(ResultKind.Accepted, (await _s.Registry.ResumeAsync("acme", new("bruno", "r"), CancellationToken.None)).Kind);
    }

    /// <summary>Without a restore an opening counts as before; and once the tenant was active the rule has ended.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutARestoreSinceItWasActive_AnOpeningIsAsBefore(bool restoredLongAgo)
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", cluster: "suspended/1");
        if (restoredLongAgo)
        {
            _s.Registry.AddEvent("acme", 1, EventKinds.DataRestored, "alice");
            _s.Registry.AddEvent("acme", 1, EventKinds.Ready, "tenant-manager");
            _s.Registry.AddEvent("acme", 1, EventKinds.Suspended, "operator-1");
        }
        _s.Order("acme", 1, "open");

        Assert.Equal(VerdictKind.Open, Of(await Recover()).Verdict.Kind);
    }

    /// <summary>
    /// All copies say active, and the tenant was purged after the last of them was made: only what its living
    /// cluster has, or has not, can tell. It is closed, marked and on the list, and neither one operator nor a
    /// name opens it: the first sync would make an empty database for them.
    /// </summary>
    [Theory]
    [InlineData("nothing of it", TenantData.Unknown, false)]
    [InlineData("nothing of it", TenantData.Unknown, true)]
    [InlineData("only leftovers", TenantData.Unknown, false)]
    [InlineData("leftovers, and its database is dropped", TenantData.Gone, false)]
    [InlineData("leftovers, and its database is not reported", TenantData.Unknown, false)]
    [InlineData("its database is dropped", TenantData.Gone, false)]
    [InlineData("its database is dropped", TenantData.Gone, true)]
    [InlineData("its database object is missing", TenantData.Unknown, true)]
    public async Task ATenantThatItsLivingClusterNoLongerHas_IsMarked_AndNotOpened(string cluster, string data, bool openedByName)
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        switch (cluster)
        {
            case "nothing of it": _s.Vanish("acme"); break;
            case "only leftovers": _s.Vanish("acme"); _s.Leftover("acme"); break;
            case "leftovers, and its database is dropped": _s.Vanish("acme"); _s.Leftover("acme"); _s.Database("acme", "absent"); break;
            case "leftovers, and its database is not reported": _s.Vanish("acme"); _s.Database("acme", "present", applied: false); break;
            case "its database is dropped": _s.Database("acme", "absent"); break;
            default: _s.Database("acme", null); break;
        }
        if (openedByName)
        {
            _s.Order("acme", 1, "open");
        }

        var list = await Recover();

        Assert.Equal((VerdictKind.Suspended, data), (Of(list).Verdict.Kind, _s.RowOf("acme")!.DataGone));
        Assert.Contains(data == TenantData.Gone ? "gone, only the restore" : "not known", DataLine(list));
        Assert.Contains("1 without their data", list.Text);
        Assert.Contains("restore", (await Resume()).Reason);
        Assert.Equal((VerdictKind.Open, null), (Of(list, "initech").Verdict.Kind, _s.RowOf("initech")!.DataGone));

        // The first sync has made its objects again, and an empty database: the mark stays, in a second run too.
        _s.Vanish("acme");
        _s.Cluster("acme", "suspended", 1);
        await Recover();
        Assert.Equal(data, _s.RowOf("acme")!.DataGone);
        Assert.Equal(ResultKind.Conflict, (await Resume()).Kind);
    }

    /// <summary>A restore answers what was missing when it was recorded. A database that is dropped after it is missing again.</summary>
    [Fact]
    public async Task ADatabaseDroppedAfterItsRestore_IsMarkedAgain()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1");
        await Recover();
        Assert.Equal(TenantData.Unknown, _s.RowOf("acme")!.DataGone);
        Assert.Equal(ResultKind.Accepted, (await _s.Registry.RecordDataRestoreAsync("acme", 1, new("operator-2", "r"), CancellationToken.None)).Kind);

        await Recover(); // still absent, and answered
        Assert.Null(_s.RowOf("acme")!.DataGone);

        _s.Cluster("acme", "suspended", 1);
        _s.Database("acme", "absent");
        await Recover();
        Assert.Equal(TenantData.Gone, _s.RowOf("acme")!.DataGone);
    }

    /// <summary>A tenant that was onboarded and never applied is absent too, and has lost nothing: a person looks and says so.</summary>
    [Fact]
    public async Task ATenantThatWasNeverApplied_IsOpenedByNameOnceAPersonHasLooked()
    {
        _s.Tenant("acme", "provisioning/1", "active/1");
        _s.Order("acme", 1, "open");
        Assert.Equal(VerdictKind.Suspended, Of(await _s.Compare()).Verdict.Kind);

        _s.Order("acme", 1, "data-there");

        Assert.Equal(VerdictKind.Open, Of(await Recover()).Verdict.Kind);
        Assert.Null(_s.RowOf("acme")!.DataGone);
    }

    /// <summary>The database is declared and not yet reported as applied: an operator of the cluster that lags closes nobody. The list says it.</summary>
    [Fact]
    public async Task ALivingTenant_WhoseDatabaseIsNotReportedYet_StaysOpen_WithANote()
    {
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
        _s.Database("acme", "present", applied: false);

        var list = await Recover();

        Assert.Equal((VerdictKind.Open, null), (Of(list).Verdict.Kind, _s.RowOf("acme")!.DataGone));
        Assert.Contains(Of(list).Notes, n => n.Contains("Database object"));
    }

    /// <summary>
    /// The row comes back as suspended and applied, and the tenant was resumed after the backup: what was seen
    /// applied is another suspension. The API must not call it applied, no purge may build on it, and the observer
    /// looks again. Once it has, a second run writes nothing.
    /// </summary>
    [Theory]
    [InlineData("active/1", "active/1", false)] // resumed after the backup, in Git and on the cluster
    [InlineData("suspended/1", "active/1", false)] // Git is older as well
    [InlineData("active/1", "suspended/1", false)] // the file changes, so it has to be applied again
    [InlineData("suspended/1", "suspended/1", true)] // everything agrees: it stays as it was seen
    public async Task ASuspensionSeenAppliedBeforeTheBackup_CountsOnlyIfItStillIs(string file, string cluster, bool stays)
    {
        _s.Tenant("acme", "suspended/1", file, list: "suspended/1", cluster: cluster);
        _s.Registry.Seed(_s.RowOf("acme")! with { SuspensionAppliedAt = DateTimeOffset.UtcNow.AddDays(-1) });
        var events = _s.Registry.Events.Count;

        await Recover();

        Assert.Equal(stays, _s.RowOf("acme")!.SuspensionAppliedAt is not null);
        Assert.Equal(stays ? events : events + 1, _s.Registry.Events.Count);

        await _s.Registry.SuspensionAppliedAsync(_s.RowOf("acme")!, [], CancellationToken.None); // the observer
        _s.Cluster("acme", "suspended", 1);
        var version = _s.RowOf("acme")!.Version;
        await Recover();
        await Recover();
        Assert.Equal(version, _s.RowOf("acme")!.Version);
        Assert.Equal(ResultKind.Accepted, (await Resume()).Kind);
    }

    [Fact]
    public async Task AHeldPurge_ForgetsAnEarlierAppliedSuspensionToo()
    {
        _s.Tenant("acme", "suspended/1", "active/1", cluster: "active/1", purgeAfter: DateTimeOffset.UtcNow.AddDays(-1));
        _s.Registry.Seed(_s.RowOf("acme")! with { SuspensionAppliedAt = DateTimeOffset.UtcNow.AddDays(-2) });

        await Recover();

        Assert.Equal((true, null), (_s.RowOf("acme")!.HeldPurge is not null, _s.RowOf("acme")!.SuspensionAppliedAt));
    }

    /// <summary>
    /// Nobody merges in this repository but by hand. What a merge leaves out was not offboarded by it, not even
    /// if it says so: the most closed that any side said of the newest generation counts, in either order.
    /// </summary>
    [Theory]
    [InlineData("suspended", 1, "active", 1, "SUSPENDED/1")]
    [InlineData("active", 1, "suspended", 1, "SUSPENDED/1")]
    [InlineData("purge", 1, "suspended", 1, "HELD/1")]
    [InlineData("suspended", 1, "purge", 1, "HELD/1")]
    [InlineData("purge", 1, "active", 2, "SUSPENDED/2")] // the later one was not offboarded
    [InlineData("active", 2, "purge", 1, "SUSPENDED/2")]
    public async Task AMergeThatLeavesAFileOut_ClosesAsTheMostClosedSideDid(string first, int firstGeneration, string second, int secondGeneration, string verdict)
    {
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1));
        _s.Repo.InClone(people.Keys.Fingerprint, (dir, git) =>
        {
            void Says(string lifecycle, int generation)
            {
                // The older generation on its side was offboarded; the other one is only dropped by the merge.
                System.IO.File.WriteAllText(Path.Combine(dir, "tenants", "acme.yaml"), RecoveryScenario.File("acme", lifecycle, generation));
                git(["add", "tenants"]);
                git(["commit", "--allow-empty", "-m", $"a side: {lifecycle} {generation}"]);
                if (firstGeneration != secondGeneration && generation == 1)
                {
                    git(["rm", "--quiet", "tenants/acme.yaml"]);
                    git(["commit", "-m", "tenant(acme): offboard"]);
                }
            }
            git(["branch", "side"]);
            Says(first, firstGeneration);
            git(["checkout", "--quiet", "side"]);
            Says(second, secondGeneration);
            git(["checkout", "--quiet", "main"]);
            git(["merge", "--no-ff", "--no-commit", "-s", "ours", "side"]);
            git(["rm", "--quiet", "--ignore-unmatch", "--force", "tenants/acme.yaml"]);
            git(["commit", "-m", "tenant(acme): offboard"]);
        });

        var acme = Of(await _s.Compare());

        Assert.Equal(verdict, $"{acme.Verdict.Kind.ToString().ToUpperInvariant()}/{acme.Verdict.Generation}");
    }

    /// <summary>The list names the keys that may sign it, and each row's event the keys that did.</summary>
    [Fact]
    public async Task TheList_NamesWhoMaySign_AndTheEventsTheKeysThatDid()
    {
        _s.Tenant("acme", "ready/1", "suspended/1", cluster: "active/1");

        var list = await Recover();

        Assert.Contains($"Rita ({people.Rita})", list.Text);
        Assert.Contains($"Sara ({people.Sara})", list.Text);
        var with = _s.Registry.Events[^1].Detail!["signedWith"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { people.Rita, people.Sara }.Order(), with.Order());
    }

    /// <summary>
    /// A restore answers the loss it was made for. The comparison again, in the same incident: not marked
    /// again, although the last known list from before the restore still says gone. The cluster lost once
    /// more, in another incident: marked again.
    /// </summary>
    [Fact]
    public async Task ARecordedRestore_IsKept_ForTheLossItWasMadeFor()
    {
        _s.StampLost = true;
        _s.Tenant("acme", "suspended/1", "suspended/1");
        await _s.Recover();
        await _s.MakeKnownList(); // it says gone, of both
        _s.ListMadeAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _s.Registry.RecordDataRestoreAsync("acme", 1, Somebody, CancellationToken.None);

        await Recover();

        Assert.Equal((null, TenantData.Gone), (_s.RowOf("acme")!.DataGone, _s.RowOf("initech")!.DataGone));

        _s.Incident = "INC-2";
        await Recover();
        Assert.Equal(TenantData.Gone, _s.RowOf("acme")!.DataGone);
    }

    /// <summary>The row had the mark already, from an earlier incident: the loss is still recorded, or the restore would not be known as its answer.</summary>
    [Fact]
    public async Task ATenantThatWasMarkedBefore_IsMarkedForThisLossToo()
    {
        _s.StampLost = true;
        await _s.Recover();
        _s.Incident = "INC-2";

        await Recover();

        Assert.Equal((EventKinds.DataLost, "INC-2"), (_s.Registry.Events[^1].Kind, _s.Registry.Events[^1].Detail!["incident"]!.GetValue<string>()));
        await _s.Registry.RecordDataRestoreAsync("initech", 1, Somebody, CancellationToken.None);
        await Recover();
        Assert.Null(_s.RowOf("initech")!.DataGone);
    }

    [Fact]
    public async Task OnALivingCluster_NobodyIsMarked_WhenAnotherOneIsLost()
    {
        _s.StampLost = true;
        _s.Registry.Seed(RecoveryScenario.Row("acme", "ready", 1) with { Cluster = "pool-b" });
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1, cluster: "pool-b"));
        _s.OnPoolB("acme", "active", 1);

        var list = await Recover();

        Assert.Equal((VerdictKind.Open, VerdictKind.Suspended), (Of(list).Verdict.Kind, Of(list, "initech").Verdict.Kind));
        Assert.Equal((null, TenantData.Gone), (_s.RowOf("acme")!.DataGone, _s.RowOf("initech")!.DataGone));
    }

    /// <summary>
    /// The tenant is no longer on the lost cluster. Where one copy says so, or only the living cluster does, a
    /// person names what counts; then it is on the living one, and keeps its data.
    /// </summary>
    [Theory]
    [InlineData(true, "file")]
    [InlineData(false, "cluster")]
    public async Task ATenantMovedSinceTheCopy_IsNotMarked(bool inTheFile, string from)
    {
        _s.StampLost = true;
        _s.Registry.Seed(RecoveryScenario.Row("acme", "ready", 1)); // pool-a
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1, cluster: inTheFile ? "pool-b" : "pool-a"));
        _s.OnPoolB("acme", "active", 1);

        var asked = Of(await _s.Compare());
        Assert.Contains("cluster", asked.Undecided);
        Assert.Null(asked.Row);

        _s.Order("acme", 1, "settings", from);
        var list = await Recover();
        Assert.Equal(VerdictKind.Open, Of(list).Verdict.Kind);
        Assert.Equal((null, "pool-b"), (_s.RowOf("acme")!.DataGone, _s.RowOf("acme")!.Cluster));
        Assert.Contains("cluster: \"pool-b\"", _s.FileOf("acme"));
    }

    /// <summary>A person looked at the database and says so by name. It answers "not known", never "gone".</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("absent", TenantData.Gone)]
    public async Task APersonWhoLooked_AnswersTheDoubt_AndNothingElse(string? database, string? data)
    {
        _s.Tenant("acme", "ready/1", "purge/1", cluster: "purge/1");
        _s.Database("acme", database);
        await _s.Recover();
        _s.Order("acme", 1, "data-there");

        await Recover();

        Assert.Equal(data, _s.RowOf("acme")!.DataGone);
        Assert.NotNull(_s.RowOf("acme")!.HeldPurge);
    }

    /// <summary>Saying that the data is there is not an opening, and does not take back one.</summary>
    [Fact]
    public async Task DataThere_IsNoOpeningAndNoClosing()
    {
        _s.Tenant("acme", "suspended/1", "suspended/1", cluster: "suspended/1");
        _s.Order("acme", 1, "data-there");
        Assert.Equal(VerdictKind.Suspended, Of(await _s.Compare()).Verdict.Kind);
        _s.Order("acme", 1, "open");
        _s.Order("acme", 1, "data-there");
        Assert.Equal(VerdictKind.Open, Of(await _s.Compare()).Verdict.Kind);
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
        _s.Registry.Seed(held with { Id = "helddate", PurgeNotBefore = date, DataGone = TenantData.Gone });
        _s.Registry.Seed(RecoveryScenario.Row("restore", "suspended", 1) with { DataGone = TenantData.Unknown });
        _s.Registry.AddEvent("restore", 1, EventKinds.PurgeWithdrawn, "bob");
        foreach (var (id, g) in new[] { ("active", 1), ("closed", 1), ("approved", 1), ("dateless", 1), ("purging", 1), ("held", 2), ("helddate", 2), ("restore", 1) })
        {
            _s.Cluster(id, "active", g); // it adds nothing: each of them is open there
        }
        await _s.MakeKnownList();
        var before = await _s.Compare();

        foreach (var id in new[] { "active", "closed", "approved", "dateless", "purging", "gone", "held", "helddate", "restore" })
        {
            _s.Registry.Forget(id);
        }
        var after = await _s.Compare();

        Assert.Equal("active Open/1 keys[]; approved Held/1 keys[]; closed Suspended/1 keys[]; dateless Held/1 keys[]; gone Deleted/3 keys[]; "
            + "held Held/2 keys[]; helddate Held/2 keys[]; initech Open/1 keys[]; purging Held/1 keys[]; restore Suspended/1 keys[]", RecoveryScenario.Verdicts(before));
        Assert.Equal(RecoveryScenario.Verdicts(before), RecoveryScenario.Verdicts(after));
        Assert.Equal(RecoveryScenario.Dates(before), RecoveryScenario.Dates(after));
        foreach (var id in new[] { "helddate", "restore" })
        {
            Assert.Equal(before.Entries.Single(e => e.Id == id).Wanted!.DataGone, after.Entries.Single(e => e.Id == id).Wanted!.DataGone);
            Assert.NotNull(after.Entries.Single(e => e.Id == id).Wanted!.DataGone);
        }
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

    private void Seed(string state, string? phase = null, bool waits = false) =>
        _s.Registry.Seed(RecoveryScenario.Row("acme", state, 1) with { MovePhase = phase, ProductWaits = waits });

    private static string Waiting(string file) => file.Replace("lifecycle: \"active\"\n", "lifecycle: \"active\"\nproductWaits: true\n");

    private bool FileWaits() => _s.FileOf("acme")!.Contains("productWaits: true\n");

    /// <summary>
    /// The registry is of before the tier change, and a person says that the file counts. Whoever made the row, the file of
    /// a phase holds the product back: without that a first release would start it on a database that is frozen, then dropped.
    /// </summary>
    [Theory]
    [InlineData("standard-to-premium", "copy")]
    [InlineData("standard-to-premium-retire", "retire")]
    public async Task ARecoveryInTheMiddleOfATierChange_LetsNoProductStart(string word, string phase)
    {
        _s.Tenant("acme", "ready/1", cluster: "active/1");
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1, "premium", word)); // from before the field
        _s.Order("acme", 1, "settings", "file");

        await Recover();

        Assert.Equal((TenantStates.Migrating, phase, false), (_s.RowOf("acme")!.State, _s.RowOf("acme")!.MovePhase, _s.RowOf("acme")!.ProductWaits));
        Assert.True(FileWaits());
    }

    /// <summary>In its first phase nothing of a tier change was begun. The comparison sees an ordinary tenant whose product waits, asks nobody, and that is a call-off.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecoveryInTheFirstPhaseOfATierChange_CallsItOff(bool apart)
    {
        _s.ProductApart = apart;
        _s.Tenant("acme", list: "migrating/1", cluster: "active/1");
        Seed(TenantStates.Migrating, MovePhases.Close);
        _s.Push("acme", Waiting(RecoveryScenario.File("acme", "active", 1)));

        Assert.Null(Of(await Recover()).Undecided);

        var row = _s.RowOf("acme")!;
        Assert.Equal((TenantStates.Provisioning, null, "standard"), (row.State, row.MovePhase, row.Tier));
        // With one Application nobody would open the product, and the service would not start: there it opens now.
        Assert.Equal((apart, apart), (row.ProductWaits, FileWaits()));
        Assert.Null(new ProductLayout(apart).WhyNotStart([row]));
    }

    /// <summary>A tenant that has the word of a tier change in the list or in the row, and has the new tier, is in the middle of one.</summary>
    [Fact]
    public async Task AMigratingTenantOfTheNewTier_StillWaitsForAPerson()
    {
        _s.Tenant("acme", file: "active/1", list: "migrating/1", cluster: "active/1");
        _s.Known("acme", "tier", "premium");

        Assert.NotNull(Of(await _s.Compare()).Undecided);
    }

    /// <summary>
    /// The file has the say: a difference in this field alone is no disagreement of the copies, no running product is
    /// stopped, and none that waits is let go. Without a file of that generation the row keeps what it says.
    /// </summary>
    [Theory]
    [InlineData(TenantStates.Ready, false, true, true)]
    [InlineData(TenantStates.Provisioning, false, true, true)]
    [InlineData(TenantStates.Provisioning, true, false, false)]
    [InlineData(TenantStates.Provisioning, true, null, true)]
    [InlineData(TenantStates.Provisioning, false, null, false)]
    [InlineData(TenantStates.Ready, false, false, false)]
    public async Task WhetherAProductWaits_IsWhatTheFileSays(string state, bool rowWaits, bool? fileWaits, bool waits)
    {
        _s.Tenant("acme", cluster: "active/1");
        Seed(state, waits: rowWaits);
        if (fileWaits is { } f)
        {
            _s.Push("acme", f ? Waiting(RecoveryScenario.File("acme", "active", 1)) : RecoveryScenario.File("acme", "active", 1));
        }

        Assert.Null(Of(await Recover()).Undecided);

        Assert.Equal((waits, waits), (_s.RowOf("acme")!.ProductWaits, FileWaits()));
        Assert.Null(Of(await _s.Compare()).Row); // nothing is left to write
    }

    /// <summary>A row is lost: the new one is made from the file, and waits as that says.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowThatIsLost_WaitsAsItsFileSays(bool waits)
    {
        _s.Tenant("acme", cluster: "active/1");
        _s.Push("acme", waits ? Waiting(RecoveryScenario.File("acme", "active", 1)) : RecoveryScenario.File("acme", "active", 1));

        await Recover();

        Assert.Equal((TenantStates.Provisioning, waits, waits), (_s.RowOf("acme")!.State, _s.RowOf("acme")!.ProductWaits, FileWaits()));
    }

    /// <summary>A tenant that ends closed has neither, whatever its copies said.</summary>
    [Fact]
    public async Task ATenantThatIsClosedByTheComparison_WaitsForNothing()
    {
        _s.Tenant("acme", cluster: "active/1");
        Seed(TenantStates.Provisioning, waits: true);
        _s.Push("acme", Waiting(RecoveryScenario.File("acme", "active", 1)));
        _s.Order("acme", 1, "suspend");

        await Recover();

        Assert.Equal((TenantStates.Suspended, false, false), (_s.RowOf("acme")!.State, _s.RowOf("acme")!.ProductWaits, FileWaits()));
    }

    /// <summary>A tier change does not hide a purge: neither the source nor the target has the data.</summary>
    [Fact]
    public async Task ATierChangeUnderWay_WithoutAnyDatabase_IsMarked()
    {
        _s.Tenant("acme", "ready/1", cluster: "active/1");
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1, "premium", "standard-to-premium"));
        _s.Database("acme", null);
        _s.Order("acme", 1, "settings", "file");

        await Recover();

        Assert.Equal(TenantData.Unknown, _s.RowOf("acme")!.DataGone);
        Assert.Equal(ResultKind.Conflict, (await Resume()).Kind);
    }

    /// <summary>
    /// A closing by name that does not fit stops the list, whatever it closes and whatever the verdict is: an
    /// earlier generation than the one that wins, or one that no copy and no cluster knows.
    /// </summary>
    [Theory]
    [InlineData("suspend", 1, "ready/2", "active/2")]
    [InlineData("purge", 1, "ready/2", "active/2")]
    [InlineData("purge", 1, "suspended/2", "suspended/2")]
    [InlineData("suspend", 3, "ready/2", "active/2")]
    [InlineData("purge", 3, "ready/2", "active/2")]
    public async Task AClosingThatNamesAnotherGeneration_StopsTheList_UntilAPersonNamesTheRightOne(string order, int named, string row, string file)
    {
        _s.Tenant("acme", row, file, cluster: "active/2");
        _s.Order("acme", named, order);

        var stopped = Of(await _s.Compare());

        Assert.Contains($"generation {named}", stopped.Undecided);
        Assert.Null(stopped.Row);
        Assert.Null(stopped.File);

        _s.Order("acme", 2, "purge");
        await Recover();
        Assert.Equal("suspended/2 held/2 | suspended/2", _s.Now("acme"));
    }

    /// <summary>The answer may also be that the tenant stays open: an opening of the right generation, by name.</summary>
    [Fact]
    public async Task AWrongClosing_IsAnsweredByAnOpeningToo()
    {
        _s.Tenant("acme", "ready/2", "active/2", cluster: "active/2");
        _s.Order("acme", 3, "purge");
        _s.Order("acme", 2, "open");

        Assert.Equal((VerdictKind.Open, 2), (Of(await Recover()).Verdict.Kind, Of(await _s.Compare()).Verdict.Generation));
    }

    /// <summary>
    /// Keys of a tenant that the registry already calls deleted came back only if OpenBao is older than the
    /// registry. The comparison does not see OpenBao: the list says whether both are of one moment.
    /// </summary>
    [Fact]
    public async Task RegistryAndOpenBao_OfTwoMoments_AreRefused()
    {
        foreach (var (registry, openBao) in new[]
        {
            ("2026-12-24T02:55:00Z", "2026-12-24T02:50:00Z"), ("living", "2026-12-24T02:55:00Z"), ("2026-12-24T02:55:00Z", "living"),
        })
        {
            _s.Restored = new RestoredTo(registry, openBao);
            Assert.Contains("one moment", (await Assert.ThrowsAsync<RecoveryRefusedException>(_s.Compare)).Message);
        }
        foreach (var bad in new[] { "soon", "", "2026-12-24T02:55:00", "Living" })
        {
            _s.Restored = new RestoredTo(bad, "unknown");
            await Assert.ThrowsAsync<RecoveryRefusedException>(_s.Compare);
        }
    }

    [Theory]
    [InlineData("2026-12-24T03:55:00+01:00", "2026-12-24T02:55:00Z", false)] // the same moment, written in two ways
    [InlineData("living", "living", false)]
    [InlineData("2026-12-24T02:55:00Z", "unknown", true)]
    [InlineData("unknown", "unknown", true)]
    public async Task WhenAMomentIsNotKnown_TheListSaysTheCondition_AndNamesTheDeletedTenants(string registry, string openBao, bool condition)
    {
        _s.Restored = new RestoredTo(registry, openBao);
        _s.Tenant("acme", "deleted/1", offboard: 1);

        var list = await Recover();

        Assert.Empty(Of(list).OldKeys);
        Assert.Equal(condition, list.Text.Contains("CONDITION: "));
        Assert.Equal(condition, Of(list).Notes.Any(n => n.Contains("tenant-acme")));
        Assert.Contains("  restored to: registry ", list.Text);
    }

    [Fact]
    public async Task AMomentThatIsSaidOtherwiseAfterTheSignature_IsAMovedSource()
    {
        var (_, list, signatures) = await _s.CompareAndSign();
        _s.Restored = new RestoredTo("unknown", "unknown");

        Assert.Contains("restored to", (await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures))).Message);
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
        _s.Registry.Seed(RecoveryScenario.Row("acme", "ready", 1) with { Cluster = "pool-c" });

        var refused = await Assert.ThrowsAsync<RecoveryRefusedException>(_s.Compare);

        Assert.Contains("pool-c", refused.Message);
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
        Assert.Contains("1 rows to write, 0 files to write, 0 files to remove, 0 purges held, 0 without their data, 0 old keys", text);
    }

    // ---- the logins of the releases (ADR 0014)

    private static LoginList L(params string[] entries) => [.. entries];

    /// <summary>The tenant with its two lists in the row and in the file; null: that copy is not there.</summary>
    private void Lists((LoginList? Logins, LoginList? Leave)? row, (LoginList? Logins, LoginList? Leave)? file, string state = TenantStates.Ready, string? request = "0a0a0a0a")
    {
        _s.Tenant("acme", cluster: "active/1", list: "ready/1");
        if (row is var (logins, leave))
        {
            _s.Registry.Seed(RecoveryScenario.Row("acme", state, 1) with { Logins = logins, LoginsLeave = leave, LoginsRequest = logins is null ? null : request });
        }
        if (file is var (named, leaving))
        {
            _s.Push("acme", GitCliWriter.Render(new TenantSpec("acme", "prod", 1, "standard", "customer", "pool-a", "standard", Lifecycle.Active) { Logins = named, LoginsLeave = leaving, LoginsRequest = named is null ? null : request }));
        }
    }

    private string Request(LoginList logins, LoginList? leave) => LoginsRequests.OfIncident(_s.Incident, "acme", logins, leave);

    /// <summary>Row and file say the same afterwards, and a second comparison finds nothing to write.</summary>
    private async Task<Entry> RecoveredWith(LoginList? logins, LoginList? leave)
    {
        var entry = Of(await Recover());
        Assert.Null(entry.Undecided);
        Assert.Equal((logins, leave), (_s.RowOf("acme")!.Logins, _s.RowOf("acme")!.LoginsLeave));
        var file = TenantFile.Parse("tenants/acme.yaml", _s.FileOf("acme")!);
        Assert.Equal((logins, leave is { Count: 0 } ? null : leave), (file.Logins, file.LoginsLeave));
        var request = logins is null ? null : Request(logins, leave);
        Assert.Equal((request, request), (_s.RowOf("acme")!.LoginsRequest, file.LoginsRequest));
        var again = Of(await _s.Compare());
        Assert.True(again.Row is null && again.File is null, $"{again.Row} {again.File}");
        return entry;
    }

    /// <summary>The file has the say. A row that is written waits, also when nothing leaves: a list that only adds has no word in the file for that (S8).</summary>
    [Fact]
    public async Task TheLogins_AreThoseOfTheFile_AndTheRowWaits()
    {
        Lists((L("1.7"), null), (L("1.8", "1.7"), null));
        Assert.Contains("logins 1.8, 1.7", (await _s.Compare()).Text);
        await RecoveredWith(L("1.8", "1.7"), []);
        Assert.Equal(TenantStates.Provisioning, _s.RowOf("acme")!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLogins_BothFieldsOfTheFile_OrOfTheRowWhereThereIsNoFile(bool file)
    {
        (LoginList?, LoginList?) wanted = (L("1.8", "1.7"), L("1.6"));
        Lists(file ? null : wanted, file ? wanted : null);
        Assert.Contains("logins 1.8, 1.7; 1.6 leave", (await _s.Compare()).Text);
        await RecoveredWith(L("1.8", "1.7"), L("1.6"));
    }

    [Fact]
    public async Task WithoutAnyList_NothingChanges()
    {
        Lists((null, null), (null, null));
        Assert.Null((await RecoveredWith(null, null)).Row);
        Assert.DoesNotContain("logins", (await _s.Compare()).Text);
        Assert.DoesNotContain("logins", _s.FileOf("acme"));
    }

    /// <summary>
    /// [1.7, 1.6] was settled, and the backup made. [1.7] took CONNECT from 1.6 and failed, so the completed Job of before stayed. Then the platform
    /// was lost, and the stamp lives: row and file agree, and nobody knows of that request. Every list gets a value of this incident and
    /// waits, whatever it was. The same incident gives the same value, and nothing is written again; the next incident another.
    /// </summary>
    [Theory]
    [InlineData(null, "0a0a0a0a")]
    [InlineData("", "0a0a0a0a")]
    [InlineData("1.5", "0a0a0a0a")]
    [InlineData(null, null)]
    public async Task EveryList_GetsAValueOfTheIncident_AndWaits_AlsoWhereRowAndFileAgree(string? leaves, string? request)
    {
        LoginList? leave = leaves is null ? null : leaves == "" ? [] : [leaves];
        Lists((L("1.7", "1.6"), leave), (L("1.7", "1.6"), leave is { Count: > 0 } ? leave : null), request: request);

        await RecoveredWith(L("1.7", "1.6"), leave ?? []);
        var (first, file) = (_s.RowOf("acme")!.LoginsRequest, _s.FileOf("acme"));
        Assert.NotEqual(request, first);

        // Again under the same incident, also from the copies as they were before it.
        Lists((L("1.7", "1.6"), leave), (L("1.7", "1.6"), leave is { Count: > 0 } ? leave : null), request: request);
        await RecoveredWith(L("1.7", "1.6"), leave ?? []);
        Assert.Equal((first, file), (_s.RowOf("acme")!.LoginsRequest, _s.FileOf("acme")));

        _s.Incident = "INC-2";
        await RecoveredWith(L("1.7", "1.6"), leave ?? []);
        Assert.NotEqual(first, _s.RowOf("acme")!.LoginsRequest);
    }

    /// <summary>S2: the file is older than the cluster. The login of 1.8 lives, so it is named, or no suspension would close it and no file ever count as applied.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ALoginThatOnlyTheClusterKnows_Leaves(bool file, bool row)
    {
        Lists(row ? (L("1.7", "1.6"), null) : null, file ? (L("1.7", "1.6"), null) : null);
        foreach (var release in new[] { "1.8", "1.7", "1.6" })
        {
            _s.Login("acme", release);
        }
        _s.Login("acme", "1.5", ending: true); // it is there until it is gone
        _s.Login("initech", "1.9"); // another tenant's
        _s.Vanish("initech");

        var entry = await RecoveredWith(L("1.7", "1.6"), L("1.8", "1.5"));

        Assert.Contains(entry.Notes, n => n.Contains("1.8, 1.5") && n.Contains("operator"));
    }

    /// <summary>All copies are from before the first list. No list is the same as the owner alone, so that is what the file says.</summary>
    [Fact]
    public async Task ALoginOfATenantWithoutAList_Leaves_AndTheOwnerStays()
    {
        Lists((null, null), (null, null));
        _s.Login("acme", "1.8");
        await RecoveredWith(L("owner"), L("1.8"));
    }

    /// <summary>A person orders the tenant closed: the list is written into the closing file with it.</summary>
    [Fact]
    public async Task ATenantThatIsClosedByTheComparison_NamesEveryLoginThatLives()
    {
        Lists((L("1.7"), null), (L("1.7"), null));
        _s.Login("acme", "1.8");
        _s.Order("acme", 1, "suspend");

        await RecoveredWith(L("1.7"), L("1.8"));

        Assert.Equal("suspended/1 | suspended/1", _s.Now("acme"));
    }

    /// <summary>`owner` is never added. Which Secret opens its role is told to a person when the logins do not lead there.</summary>
    [Theory]
    [InlineData("tenant-acme--owner-db", false, false)]
    [InlineData("tenant-acme-db", false, true)]
    [InlineData("tenant-acme-db", true, false)]
    [InlineData("tenant-acme--owner-db", true, true)]
    public async Task TheOwnersSecret_ThatTheLoginsDoNotLeadTo_GivesANote(string secret, bool owner, bool note)
    {
        var logins = owner ? L("1.8", "owner") : L("1.8", "1.7");
        Lists((logins, null), (logins, null));
        _s.OwnerRole("acme", secret);

        var entry = await RecoveredWith(logins, []);

        Assert.Equal(note, entry.Notes.Any(n => n.Contains(secret) && n.Contains("a person looks")));
    }

    /// <summary>The chart takes eight that leave. One more would be a file that nobody can render, not even to close the tenant.</summary>
    [Fact]
    public async Task MoreLoginsThanTheFileTakes_AreLeftToAPerson()
    {
        Lists((L("2.0"), null), (L("2.0"), null));
        foreach (var n in Enumerable.Range(0, 10))
        {
            _s.Login("acme", $"1.{n}");
        }
        var entry = await RecoveredWith(L("2.0"), L("1.9", "1.8", "1.7", "1.6", "1.5", "1.4", "1.3", "1.2"));
        Assert.Contains(entry.Notes, n => n.Contains("1.1, 1.0 stay unnamed"));
    }

    /// <summary>A deleted tenant has none, whatever its row said.</summary>
    [Fact]
    public async Task ADeletedTenant_HasNoLogins()
    {
        _s.Tenant("acme", "ready/1", offboard: 1);
        _s.Registry.Seed(_s.RowOf("acme")! with { Logins = L("1.8"), LoginsLeave = [] });
        await Recover();
        Assert.Equal((TenantStates.Deleted, null, null), (_s.RowOf("acme")!.State, _s.RowOf("acme")!.Logins, _s.RowOf("acme")!.LoginsLeave));
    }

    /// <summary>
    /// `loginsLeave` alone, which the service never writes: the tenant chart takes it for the list of the owner, but gives its Jobs no label, so
    /// nobody could tell when it is applied. The comparison reads the same, and says it: afterwards both fields are in the file.
    /// </summary>
    [Fact]
    public async Task AFileWithOnlyWhatLeaves_IsTheListOfTheOwner_AndSaysSoAfterwards()
    {
        _s.Tenant("acme", "ready/1", cluster: "active/1", list: "ready/1");
        _s.Push("acme", RecoveryScenario.File("acme", "active", 1) + "loginsLeave: [\"1.7\"]\n");
        _s.Login("acme", "1.7");

        await RecoveredWith(L("owner"), L("1.7"));

        Assert.EndsWith($"logins: [\"owner\"]\nloginsLeave: [\"1.7\"]\nloginsRequest: \"{Request(L("owner"), L("1.7"))}\"\n", _s.FileOf("acme"));
    }
}

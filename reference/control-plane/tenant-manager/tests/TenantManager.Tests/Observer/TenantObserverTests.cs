using TenantManager.Api.Moves;
using TenantManager.Tests.Moves;
using Microsoft.Extensions.Logging.Abstractions;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Observer;

/// <summary>
/// The observer of design D7 (readiness and the failed deadline), D9 (from deleting to
/// deleted) and D10 (the phases of a tier change), against a fake cluster. It reads the
/// Application and the provisioning Job and writes only to the registry and, after a
/// verified purge, the removal of the tenant file.
/// </summary>
public sealed class TenantObserverTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddMinutes(-5);
    private readonly InMemoryTenantRegistry _registry = new();
    private readonly FakeCluster _cluster = new();
    private readonly RecordingWriter _writer = new();
    private readonly FakeFiles _files = new();
    private readonly RecordingSyncer _syncer = new();
    private readonly ProductStatus _products = new();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    /// <summary>Unless a test says otherwise Argo CD compared the file that the row has now.</summary>
    public TenantObserverTests() => _files.Of = () => GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));

    private TenantObserver Observer(IRepositoryHeads? heads = null, MoveService? moves = null, MoveGuard? guard = null) => new(_registry, _registry, _cluster, _files, _writer, _syncer, _products,
        new ObserverOptions { FailedAfterMinutes = 30, PlaceholderChart = "sha256:empty", PlaceholderAfterMinutes = 30 },
        new Clock(() => _now), NullLogger<TenantObserver>.Instance, heads, moves, guard);

    private sealed class Clock(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    private Tenant Seed(string state, string tier = Tiers.Standard, int generation = 1, string? movePhase = null, DateTimeOffset? updatedAt = null)
    {
        var t = new Tenant("acme", "Acme", TenantEnvironments.Prod, tier, "pool-a", state, generation, updatedAt ?? T0, movePhase);
        _registry.Seed(t);
        return t;
    }

    private static ApplicationState App(string sync = "Synced", string health = "Healthy", string phase = "Succeeded",
        DateTimeOffset? created = null, DateTimeOffset? finished = null, bool deleting = false) =>
        new(created ?? T0.AddSeconds(30), deleting, sync, ["p1", "t1"], health, phase, finished ?? T0.AddSeconds(90), ["p1", "t1"], "msg")
        {
            Name = "tenant-acme", Project = "tenants", ResourceVersion = "42", TenantsRevision = "t1", DestinationNamespace = "tenant-acme",
            SyncOptions = ["RespectIgnoreDifferences=true"],
        };

    private static JobState Job(int generation = 1, string lifecycle = "active", string tier = "standard", string move = "none",
        bool succeeded = true, bool failed = false, DateTimeOffset? completed = null) =>
        new("provision-acme", "uid-1", new Dictionary<string, string>
        {
            ["tenant.cad/generation"] = generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["tenant.cad/lifecycle"] = lifecycle,
            ["tenant.cad/tier"] = tier,
            ["tenant.cad/move"] = move,
        }, succeeded, failed, succeeded ? completed ?? T0.AddSeconds(80) : null);

    private string State() => _registry.GetAsync("acme", CancellationToken.None).Result!.State;

    private Tenant Row() => _registry.GetAsync("acme", CancellationToken.None).Result!;

    [Fact]
    public async Task Provisioning_AppliedWithItsJob_BecomesReady()
    {
        Seed(TenantStates.Provisioning);
        _cluster.App = App();
        _cluster.Job = Job();

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Ready, State());
        var ready = Assert.Single(_registry.Events, e => e.Kind == EventKinds.Ready);
        Assert.Equal("tenant-manager", ready.Subject);
        Assert.Equal("provision-acme", ready.Detail!["job"]!.GetValue<string>());
    }

    [Fact]
    public async Task Provisioning_JobOfAnotherGeneration_StaysProvisioning()
    {
        Seed(TenantStates.Provisioning, generation: 2);
        _cluster.App = App();
        _cluster.Job = Job(generation: 1);

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Provisioning, State());
    }

    [Fact]
    public async Task Provisioning_JobCompletedBeforeTheApplicationExisted_StaysProvisioning()
    {
        Seed(TenantStates.Provisioning);
        _cluster.App = App(created: T0.AddSeconds(100));
        _cluster.Job = Job(completed: T0.AddSeconds(50));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Provisioning, State());
    }

    [Theory]
    [InlineData("OutOfSync", "Healthy", "Succeeded")]
    [InlineData("Synced", "Progressing", "Succeeded")]
    [InlineData("Synced", "Healthy", "Running")]
    public async Task Provisioning_NotYetSyncedHealthyAndSucceeded_StaysProvisioning(string sync, string health, string phase)
    {
        Seed(TenantStates.Provisioning);
        _cluster.App = App(sync, health, phase);
        _cluster.Job = Job();

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Provisioning, State());
    }

    [Fact]
    public async Task Provisioning_TheJobOfTheCurrentStateCounts_NotAnOlderOne()
    {
        Seed(TenantStates.Provisioning, generation: 2);
        _cluster.App = App();
        _cluster.Jobs.Add(Job(generation: 1) with { Name = "provision-acme-11111111" });
        _cluster.Jobs.Add(Job(generation: 2, succeeded: false) with { Name = "provision-acme-22222222" });

        await Observer().ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Provisioning, State());

        _cluster.Jobs[1] = Job(generation: 2) with { Name = "provision-acme-22222222" };
        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Ready, State());
        Assert.Equal("provision-acme-22222222", Assert.Single(_registry.Events, e => e.Kind == EventKinds.Ready).Detail!["job"]!.GetValue<string>());
    }

    [Fact]
    public async Task Provisioning_NoApplicationYet_StaysProvisioning()
    {
        Seed(TenantStates.Provisioning);

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Provisioning, State());
    }

    [Fact]
    public async Task Provisioning_JobOfItsStateFailed_BecomesFailedAtOnce()
    {
        Seed(TenantStates.Provisioning);
        _cluster.App = App(phase: "Running");
        _cluster.Job = Job(succeeded: false, failed: true);

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Failed, State());
        Assert.Contains("provision-acme", Assert.Single(_registry.Events, e => e.Kind == EventKinds.Failed).Detail!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Provisioning_SyncFailedAfterTheRequest_BecomesFailedAtOnce()
    {
        Seed(TenantStates.Provisioning);
        _cluster.App = App(sync: "OutOfSync", phase: "Failed", finished: T0.AddSeconds(60));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Failed, State());
    }

    [Fact]
    public async Task Provisioning_SyncFailureFromBeforeTheRequest_IsNotAFailure()
    {
        Seed(TenantStates.Provisioning);
        _cluster.App = App(sync: "OutOfSync", phase: "Failed", finished: T0.AddSeconds(-60));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Provisioning, State());
    }

    [Fact]
    public async Task Provisioning_StillPendingAfter30Minutes_BecomesFailed()
    {
        Seed(TenantStates.Provisioning, updatedAt: DateTimeOffset.UtcNow.AddMinutes(-31));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Failed, State());
        Assert.Contains("30 minutes", Assert.Single(_registry.Events, e => e.Kind == EventKinds.Failed).Detail!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Provisioning_PendingFor29Minutes_StaysProvisioning()
    {
        Seed(TenantStates.Provisioning, updatedAt: DateTimeOffset.UtcNow.AddMinutes(-29));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Provisioning, State());
    }

    [Fact]
    public async Task Failed_OnceApplied_BecomesReady()
    {
        Seed(TenantStates.Failed);
        _cluster.App = App();
        _cluster.Job = Job();

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Ready, State());
    }

    [Fact]
    public async Task Migrating_CopyApplied_AdvancesToRetire_AndQueuesTheNextCommit()
    {
        Seed(TenantStates.Migrating, Tiers.Premium, movePhase: MovePhases.Copy);
        _cluster.App = App();
        _cluster.Job = Job(tier: "premium", move: "standard-to-premium");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal((TenantStates.Migrating, MovePhases.Retire), (Row().State, Row().MovePhase));
        Assert.Contains(_registry.Events, e => e.Kind == EventKinds.MoveCopied);
        Assert.Equal(OutboxKinds.ChangeTier, _registry.Outbox[^1].Kind);
    }

    [Fact]
    public async Task Migrating_CopyPhase_WithTheJobOfTheStandardTier_StaysInCopy()
    {
        Seed(TenantStates.Migrating, Tiers.Premium, movePhase: MovePhases.Copy);
        _cluster.App = App();
        _cluster.Job = Job(tier: "standard");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(MovePhases.Copy, Row().MovePhase);
    }

    [Fact]
    public async Task Migrating_RetireApplied_AdvancesToTheLastCommit()
    {
        Seed(TenantStates.Migrating, Tiers.Premium, movePhase: MovePhases.Retire);
        _cluster.App = App();
        _cluster.Job = Job(tier: "premium", move: "standard-to-premium-retire");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal((TenantStates.Migrating, (string?)null), (Row().State, Row().MovePhase));
        Assert.Contains(_registry.Events, e => e.Kind == EventKinds.MoveRetired);
        Assert.Equal(OutboxKinds.ChangeTier, _registry.Outbox[^1].Kind);
    }

    [Fact]
    public async Task Migrating_RetirePhase_WithTheJobOfTheCopyPhase_StaysInRetire()
    {
        Seed(TenantStates.Migrating, Tiers.Premium, movePhase: MovePhases.Retire);
        _cluster.App = App();
        _cluster.Job = Job(tier: "premium", move: "standard-to-premium");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(MovePhases.Retire, Row().MovePhase);
        Assert.Empty(_registry.Outbox);
    }

    [Fact]
    public async Task Migrating_LastCommitApplied_BecomesReady()
    {
        Seed(TenantStates.Migrating, Tiers.Premium);
        _cluster.App = App();
        _cluster.Job = Job(tier: "premium");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Ready, State());
        Assert.Empty(_registry.Outbox);
    }

    [Fact]
    public async Task Ready_IsLeftAlone_EvenWithoutAnApplication()
    {
        Seed(TenantStates.Ready, updatedAt: DateTimeOffset.UtcNow.AddHours(-2));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Ready, State());
        Assert.Empty(_registry.Events);
    }

    private void SeedOffboarding()
    {
        Seed(TenantStates.Deleting, Tiers.Premium);
        _registry.AddEvent("acme", 1, EventKinds.OffboardingRequested, "offboarder-1");
        _registry.AddEvent("acme", 1, EventKinds.OffboardingApproved, "offboarder-2");
        _registry.AddEvent("acme", 1, EventKinds.Committed, "tenant-manager", commitSha: "suspend-sha");
        _registry.AddEvent("acme", 1, EventKinds.SuspensionApplied, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.PurgeStarted, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.Committed, "tenant-manager", commitSha: "purge-sha");
    }

    [Fact]
    public async Task Deleting_PurgeApplied_RecordsPurgeVerified_ThenRemovesTheFileNamingIt()
    {
        SeedOffboarding();
        _cluster.App = App();
        _cluster.Job = Job(lifecycle: "purge", tier: "premium");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        var verified = Assert.Single(_registry.Events, e => e.Kind == EventKinds.PurgeVerified);
        Assert.Equal("provision-acme", verified.Detail!["job"]!.GetValue<string>());
        var (id, proof) = Assert.Single(_writer.Removed);
        Assert.Equal(("acme", verified.Id), (id, proof.EventId));
        Assert.Equal("removed-sha", Assert.Single(_registry.Events, e => e.Kind == EventKinds.FileRemoved).CommitSha);
        Assert.Equal(TenantStates.Deleting, State());
    }

    /// <summary>A return: nobody calls for it, the observer looks each round. An unknown answer, or none, leaves the field.</summary>
    [Fact]
    public async Task TheOldCopyOfAReturn_LeavesTheFile_OnceItIsSeenGone()
    {
        var hub = new HubInMemory("site-a", _registry);
        _registry.Seed(Seed(TenantStates.Arriving) with { HubMove = new HubMove { Hub = "site-b", HubGeneration = 2, Build = "sha256:" + new string('a', 64), OldCopy = true, EncryptedColumns = "", Before = new DepartedBefore(1, "site-b", 2, "x", 7, ClosedMarks.None, null) } });
        async Task<string> FileAfterARound()
        {
            await Observer(moves: hub.Moves).ObserveOnceAsync(CancellationToken.None);
            return GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));
        }
        foreach (var answer in new bool?[] { false, null })
        {
            hub.Cluster.OldCopyIsGone = answer;
            Assert.EndsWith("oldCopy: true\nstop: 7\n", await FileAfterARound());
        }
        (hub.Cluster.OldCopyIsGone, hub.Cluster.Down) = (true, true);
        Assert.EndsWith("oldCopy: true\nstop: 7\n", await FileAfterARound());
        Assert.Empty(_registry.Outbox);
        hub.Cluster.Down = false;
        Assert.EndsWith("move: \"prepared\"\n", await FileAfterARound());
        await FileAfterARound(); // once
        Assert.Equal(OutboxKinds.Move, Assert.Single(_registry.Outbox).Kind);
        Assert.Equal("tenant-manager", Assert.Single(_registry.Events, e => e.Kind == EventKinds.OldCopyGone).Subject);
    }

    /// <summary>A row from before a departure: the round changes nothing of it, not even what the cluster would allow, and goes on with the others.</summary>
    [Fact]
    public async Task WhileTheRecordsKnowMoreThanTheRow_ARoundChangesNothingOfIt()
    {
        Seed(TenantStates.Provisioning);
        (_cluster.App, _cluster.Job) = (App(), Job());
        var hub = new HubInMemory(Records.A);
        foreach (var record in new[] { Records.Arrival(), Records.Copied(), Records.Departure() })
        {
            hub.Store.Files[record.Name] = WordSeal.Sign(record.Render(), HubInMemory.KeyOf(record.Signer));
        }
        var guard = new MoveGuard(_registry, null, hub.Store, new MoveBook(HubInMemory.OptionsOf(Records.A), new WordSeal(HubInMemory.KeyOf(Records.A))));

        await Observer(guard: guard).ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Provisioning, State());

        hub.Store.FailReads = true; // and nothing of anybody while the store was never read
        hub.Store.Files.Clear();
        await Observer(guard: new MoveGuard(_registry, null, hub.Store, new MoveBook(HubInMemory.OptionsOf(Records.A), new WordSeal(HubInMemory.KeyOf(Records.A))))).ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Provisioning, State());
        hub.Store.FailReads = false;

        hub.Store.Files.Clear();
        await Observer(guard: guard).ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Ready, State());
    }

    /// <summary>The Job of an acceptance: the field goes with its success, in the same step as the state, and stays while it fails.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Accepting_LeavesTheFile_OnlyWhenTheJobOfTheAcceptanceSucceeded(bool succeeded)
    {
        _registry.Seed(Seed(TenantStates.Provisioning) with { HubMove = new HubMove { Build = "sha256:" + new string('a', 64), Copied = "sha256:" + new string('b', 64), CopiedStop = 1, Left = 1, Accepting = true } });
        _cluster.App = App();
        _cluster.Job = Job(succeeded: succeeded, failed: !succeeded);

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal((succeeded ? TenantStates.Ready : TenantStates.Failed, !succeeded), (State(), OutboxProcessor.SpecOf(Row()).OfHubs!.Accepting));
        Assert.Equal(succeeded ? 1 : 0, _registry.Outbox.Count(o => o.Kind == OutboxKinds.Move));
    }

    /// <summary>The file of this purge says `departed` too. A purge is applied only when its own Job has succeeded, never because the file is the wanted one.</summary>
    [Fact]
    public void ThePurgeOfACopy_IsAppliedOnlyWithItsJob_AndAMoveOnlyWithItsFile()
    {
        var left = Seed(TenantStates.Deleting) with { HubMove = new HubMove { Stop = 1, HasDeparted = true } };
        var purge = OutboxProcessor.SpecOf(left);
        Assert.Equal((Lifecycle.Purge, "departed"), (purge.Lifecycle, purge.Move));
        ObservationKind Purge(params JobState[] jobs) => ObserverRules.EvaluatePlatform(left, purge, App(), jobs, GitCliWriter.Render(purge)).Kind;
        Assert.Equal(ObservationKind.Pending, Purge());
        Assert.Equal(ObservationKind.Pending, Purge(Job(lifecycle: "suspended", move: "departed")));
        Assert.Equal(ObservationKind.Pending, Purge(Job(lifecycle: "purge", move: "departed", succeeded: false)));
        Assert.Equal(ObservationKind.Applied, Purge(Job(lifecycle: "purge", move: "departed")));

        var moving = new TenantSpec("acme", "prod", 1, "standard", "customer", "in-cluster", "standard", Lifecycle.Active, TenantRules.Prepared);
        Assert.Equal(ObservationKind.Pending, ObserverRules.EvaluatePlatform(left, moving, App(), [Job(move: TenantRules.Prepared)], "another file").Kind);
        Assert.Equal(ObservationKind.Applied, ObserverRules.EvaluatePlatform(left, moving, App(), [], GitCliWriter.Render(moving)).Kind);
    }

    [Fact]
    public async Task Deleting_PurgeNotApplied_RemovesNothing()
    {
        SeedOffboarding();
        _cluster.App = App();
        _cluster.Job = Job(lifecycle: "active", tier: "premium");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.DoesNotContain(_registry.Events, e => e.Kind == EventKinds.PurgeVerified);
        Assert.Empty(_writer.Removed);
    }

    [Fact]
    public async Task Deleting_FileRemoved_VolumesLeft_StaysDeleting()
    {
        SeedOffboarding();
        _registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.FileRemoved, "tenant-manager", commitSha: "removed-sha");
        _cluster.Volumes.Add("pvc-123");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Deleting, State());
        Assert.Empty(_writer.Removed);
    }

    [Fact]
    public async Task Deleting_NamespaceStillThere_StaysDeleting()
    {
        SeedOffboarding();
        _registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.FileRemoved, "tenant-manager", commitSha: "removed-sha");
        _cluster.NamespaceExists = true;

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Deleting, State());
    }

    [Fact]
    public async Task Deleting_EverythingAbsent_BecomesDeleted_WithEvidenceNamingBothSubjects()
    {
        SeedOffboarding();
        _registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.FileRemoved, "tenant-manager", commitSha: "removed-sha");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Deleted, State());
        var evidence = Assert.Single(_registry.Events, e => e.Kind == EventKinds.Deleted).Detail!;
        Assert.Equal("offboarder-1", evidence["requestedBy"]!.GetValue<string>());
        Assert.Equal("offboarder-2", evidence["approvedBy"]!.GetValue<string>());
        Assert.Equal("purge-sha", evidence["purgeCommit"]!.GetValue<string>());
        Assert.NotNull(evidence["suspensionAppliedAt"]);
        Assert.Equal("removed-sha", evidence["fileRemovedCommit"]!.GetValue<string>());
        Assert.Equal(3, evidence["verified"]!.AsArray().Count);
    }

    [Fact]
    public async Task Deleting_ApplicationStillThere_StaysDeleting()
    {
        SeedOffboarding();
        _registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.FileRemoved, "tenant-manager", commitSha: "removed-sha");
        _cluster.App = App(deleting: true);

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Deleting, State());
    }

    // ------------------------------------------------------------------ suspension

    private Tenant SeedSuspended(DateTimeOffset? purgeAfter = null, DateTimeOffset? appliedAt = null, DateTimeOffset? updatedAt = null)
    {
        var t = new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, 1, updatedAt ?? T0)
        {
            PurgeAfter = purgeAfter,
            SuspensionAppliedAt = appliedAt,
        };
        _registry.Seed(t);
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(t));
        return t;
    }

    private Task Round(IRepositoryHeads? heads = null) => Observer(heads).ObserveOnceAsync(CancellationToken.None);

    [Fact]
    public async Task Suspended_SyncedAtItsOwnFile_IsApplied()
    {
        SeedSuspended();
        _cluster.App = App();

        await Round();

        Assert.NotNull(Row().SuspensionAppliedAt);
        Assert.Equal(TenantStates.Suspended, State());
        var applied = Assert.Single(_registry.Events, e => e.Kind == EventKinds.SuspensionApplied);
        Assert.Equal("t1", applied.Detail!["tenantsRevision"]!.GetValue<string>());
    }

    /// <summary>
    /// A living tenant that already is as Git says, under an Application made new: Argo CD compares and has
    /// nothing to do, so there is no operation (seen in T2 on 2026-12-24).
    /// </summary>
    private static ApplicationState WithoutOperation() => App() with { OperationPhase = null, OperationFinishedAt = null, OperationRevisions = [], OperationMessage = null };

    [Fact]
    public async Task Suspended_SyncedAndHealthyAtItsOwnFile_WithNoOperation_IsApplied()
    {
        SeedSuspended();
        _cluster.App = WithoutOperation();

        await Round();

        Assert.NotNull(Row().SuspensionAppliedAt);
    }

    public static TheoryData<string> NotSettled => ["old revision", "no revision", "requested", "running", "failed", "out of sync", "degraded", "deleting"];

    [Theory]
    [MemberData(nameof(NotSettled))]
    public async Task Suspended_WithNoOperation_StillNeedsItsFileAndASettledApplication(string what)
    {
        SeedSuspended();
        _files.At["t0"] = GitCliWriter.Render(OutboxProcessor.SpecOf(Row() with { State = TenantStates.Ready }));
        var app = WithoutOperation();
        _cluster.App = what switch
        {
            "old revision" => app with { TenantsRevision = "t0" },
            "no revision" => app with { TenantsRevision = null },
            "requested" => app with { OperationRequested = true },
            "running" => app with { OperationPhase = "Running" },
            "failed" => app with { OperationPhase = "Failed" },
            "out of sync" => app with { SyncStatus = "OutOfSync" },
            "degraded" => app with { Health = "Degraded" },
            _ => app with { Deleting = true },
        };

        await Round();

        Assert.Null(Row().SuspensionAppliedAt);
    }

    /// <summary>The case of T2: a held purge is confirmed, its date has passed, and the living cluster has nothing to sync.</summary>
    [Fact]
    public async Task AConfirmedPurge_StartsWithoutAnOperation()
    {
        _registry.Seed(Seed(TenantStates.Suspended) with { HeldPurge = new HeldPurge(1, T0, "INC-1"), PurgeNotBefore = T0, DataGone = TenantData.Gone });
        _registry.AddEvent("acme", 1, EventKinds.PurgeHeld, "tenant-manager");
        await _registry.ConfirmPurgeAsync("acme", 1, 30, Alice, CancellationToken.None);
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));
        _cluster.App = WithoutOperation();
        _now = DateTimeOffset.UtcNow.AddSeconds(1); // after the confirmation

        await Round();
        await Round();

        Assert.Equal(TenantStates.Deleting, State());
    }

    /// <summary>The same for the other decisions: the Job of the state is what they wait for, not an operation.</summary>
    [Theory]
    [InlineData(TenantStates.Provisioning, "active", true)]
    [InlineData(TenantStates.Failed, "active", true)]
    [InlineData(TenantStates.Deleting, "purge", true)]
    [InlineData(TenantStates.Provisioning, "active", false)] // the Job is older than the Application: step 14 deletes it
    public async Task WithoutAnOperation_TheJobOfTheStateDecides(string state, string lifecycle, bool newJob)
    {
        Seed(state);
        _cluster.App = WithoutOperation();
        _cluster.Job = Job(lifecycle: lifecycle, completed: newJob ? null : T0.AddSeconds(1));

        await Round();

        var expected = !newJob ? state : state == TenantStates.Deleting ? TenantStates.Deleting : TenantStates.Ready;
        Assert.Equal(expected, State());
        Assert.Equal(newJob && state == TenantStates.Deleting, _registry.Events.Any(e => e.Kind == EventKinds.PurgeVerified));
    }

    [Fact]
    public async Task Suspended_WhileArgoCdHasComparedAnEarlierFileOnly_IsNotApplied()
    {
        var t = SeedSuspended();
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(t with { State = TenantStates.Ready }));
        _cluster.App = App(); // Synced, Healthy, Succeeded: of the active tenant

        await Round();

        Assert.Null(Row().SuspensionAppliedAt);
    }

    [Theory]
    [InlineData("OutOfSync", "Healthy", "Succeeded")]
    [InlineData("Synced", "Progressing", "Succeeded")]
    [InlineData("Synced", "Healthy", "Running")]
    [InlineData("Unknown", "Healthy", "Succeeded")]
    public async Task Suspended_NotSyncedHealthyAndSucceeded_IsNotApplied(string sync, string health, string phase)
    {
        SeedSuspended();
        _cluster.App = App(sync, health, phase);

        await Round();

        Assert.Null(Row().SuspensionAppliedAt);
        Assert.Equal(TenantStates.Suspended, State());
    }

    [Fact]
    public async Task Suspended_NotAppliedAfterTheDeadline_StaysSuspended_AndIsReportedOnce()
    {
        SeedSuspended(updatedAt: _now.AddMinutes(-31));
        _cluster.App = App("OutOfSync", phase: "Running");

        await Round();
        await Round();

        Assert.Equal(TenantStates.Suspended, State()); // `failed` would write the file back as active
        Assert.Single(_registry.Events, e => e.Kind == EventKinds.SuspensionLate);
    }

    // ------------------------------------------------------------------ purge

    [Fact]
    public async Task Offboarding_WithoutAGracePeriod_PurgesOnlyOnceTheSuspensionIsApplied()
    {
        SeedSuspended(purgeAfter: T0);
        _cluster.App = App("OutOfSync");

        await Round();
        Assert.Equal(TenantStates.Suspended, State());
        Assert.Empty(_registry.Outbox);

        _cluster.App = App();
        await Round();
        await Round();

        Assert.Equal(TenantStates.Deleting, State());
        Assert.Equal(OutboxKinds.Purge, Assert.Single(_registry.Outbox).Kind);
        Assert.Single(_registry.Events, e => e.Kind == EventKinds.PurgeStarted);
    }

    [Fact]
    public async Task Offboarding_WithAGracePeriod_PurgesAtItsEnd_NotBefore()
    {
        SeedSuspended(purgeAfter: _now.AddDays(30), appliedAt: _now);
        _cluster.App = App();

        _now = _now.AddDays(30).AddMinutes(-1);
        await Round();
        Assert.Equal(TenantStates.Suspended, State());

        _now = _now.AddMinutes(1);
        await Round();
        Assert.Equal(TenantStates.Deleting, State());
    }

    /// <summary>
    /// The copy that a tenant left when it moved to another hub (ADR 0018): purged once two people have fixed the date
    /// and the target has said `taken`. The mark `departed` alone deletes nothing.
    /// </summary>
    [Theory]
    [InlineData(true, true, "Synced", TenantStates.Deleting)]
    [InlineData(false, true, "Synced", TenantStates.Departed)]
    [InlineData(true, false, "Synced", TenantStates.Departed)]
    [InlineData(true, true, "OutOfSync", TenantStates.Departed)]
    public async Task TheCopyOfADepartedTenant_IsPurged_OnlyWithTakenAndADate(bool taken, bool date, string sync, string state)
    {
        var row = Seed(TenantStates.Departed) with
        {
            HubMove = new HubMove { Stop = 1, Hub = "site-b", HubGeneration = 2, Paper = "x", Stored = true, HasDeparted = true, Taken = taken, PurgeAfter = date ? T0 : null },
        };
        _registry.Seed(row);
        _cluster.App = App(sync);
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(row));

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(state, State());
        Assert.True(Row().HubMove!.HasDeparted);
        Assert.Equal(state == TenantStates.Deleting ? 1 : 0, _registry.Outbox.Count(o => o.Kind == OutboxKinds.Purge));
    }

    /// <summary>Platform recovery: a purge that waits for a person does not start, whatever date the row has.</summary>
    [Fact]
    public async Task AHeldPurge_NeverStarts()
    {
        _registry.Seed(Seed(TenantStates.Suspended) with
        {
            HeldPurge = new HeldPurge(1, T0, "INC-1"), SuspensionAppliedAt = T0, PurgeAfter = T0,
        });

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Suspended, State());
        Assert.DoesNotContain(_registry.Events, e => e.Kind == EventKinds.PurgeStarted);
    }

    private static readonly Audit Alice = new("alice", "r");
    private static readonly Audit Bob = new("bob", "r");
    private static readonly Audit Carol = new("carol", "r");

    /// <summary>
    /// The sequence that the model found (17 steps): a purge is held, confirmed, its suspension is applied,
    /// somebody asks to withdraw it, its date passes. The observer is the place where the purge starts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConfirmedPurge_DoesNotStartWhileItsWithdrawalIsOpen(bool refused)
    {
        _registry.Seed(Seed(TenantStates.Suspended) with { HeldPurge = new HeldPurge(1, T0, "INC-1"), PurgeNotBefore = _now.AddDays(3) });
        _registry.AddEvent("acme", 1, EventKinds.PurgeHeld, "tenant-manager");
        Assert.Equal(ResultKind.Accepted, (await _registry.ConfirmPurgeAsync("acme", 1, 30, Alice, CancellationToken.None)).Kind);
        _cluster.App = App();
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));
        await Observer().ObserveOnceAsync(CancellationToken.None);
        Assert.NotNull(Row().SuspensionAppliedAt);
        await Observer().ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Suspended, State()); // before its date

        await _registry.RequestPurgeWithdrawalAsync("acme", 1, Carol, CancellationToken.None);
        _now = _now.AddDays(4);
        await Observer().ObserveOnceAsync(CancellationToken.None);
        await Observer().ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Suspended, State());
        Assert.DoesNotContain(_registry.Events, e => e.Kind == EventKinds.PurgeStarted);

        var answer = refused
            ? await _registry.RefusePurgeWithdrawalAsync("acme", 1, Bob, CancellationToken.None)
            : await _registry.ApprovePurgeWithdrawalAsync("acme", 1, Bob, CancellationToken.None);
        Assert.Equal(ResultKind.Accepted, answer.Kind);
        await Observer().ObserveOnceAsync(CancellationToken.None);
        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(refused ? TenantStates.Deleting : TenantStates.Suspended, State());
    }

    public static TheoryData<string> ChangesUnderTheObserver =>
        ["withdrawal asked for", "withdrawal asked for and approved", "withdrawal asked for and refused", "purge date", "resumed and suspended again", "held", "suspension applied"];

    /// <summary>
    /// The row changes after the observer read it and before it writes. Whatever changed, also when every
    /// field that decides is as before, the start of the purge is refused; the next round reads again.
    /// </summary>
    [Theory]
    [MemberData(nameof(ChangesUnderTheObserver))]
    public async Task ARowThatChangedSinceItWasRead_StartsNoPurge(string change)
    {
        _registry.Seed(Seed(TenantStates.Suspended) with { HeldPurge = new HeldPurge(1, T0, "INC-1"), PurgeNotBefore = T0 });
        _registry.AddEvent("acme", 1, EventKinds.PurgeHeld, "tenant-manager");
        await _registry.ConfirmPurgeAsync("acme", 1, 30, Alice, CancellationToken.None);
        await _registry.SuspensionAppliedAsync(Row(), [], CancellationToken.None);
        var read = Row();
        switch (change)
        {
            case "withdrawal asked for":
                await _registry.RequestPurgeWithdrawalAsync("acme", 1, Carol, CancellationToken.None);
                break;
            case "withdrawal asked for and approved":
                await _registry.RequestPurgeWithdrawalAsync("acme", 1, Carol, CancellationToken.None);
                await _registry.ApprovePurgeWithdrawalAsync("acme", 1, Bob, CancellationToken.None);
                break;
            case "withdrawal asked for and refused":
                await _registry.RequestPurgeWithdrawalAsync("acme", 1, Carol, CancellationToken.None);
                await _registry.RefusePurgeWithdrawalAsync("acme", 1, Bob, CancellationToken.None);
                break;
            case "purge date":
                _registry.Seed(read with { PurgeAfter = _now.AddDays(9) });
                break;
            case "resumed and suspended again":
                _registry.Seed(read with { PurgeAfter = null, SuspensionAppliedAt = null });
                break;
            case "held":
                _registry.Seed(read with { PurgeAfter = null, HeldPurge = new HeldPurge(1, _now, "INC-2") });
                break;
            default: // the same row written once more, the same hour included
                _registry.Seed(read);
                break;
        }
        var before = Row();

        Assert.False(await _registry.TransitionAsync(read, TenantStates.Deleting, null, EventKinds.PurgeStarted, OutboxKinds.Purge, null, null, CancellationToken.None));
        Assert.False(await _registry.SuspensionAppliedAsync(read, [], CancellationToken.None));
        Assert.False(await _registry.HoldAsync(read, "a window", CancellationToken.None));

        Assert.Equal(before, Row());
        Assert.DoesNotContain(_registry.Events, e => e.Kind == EventKinds.PurgeStarted);
    }

    /// <summary>A round whose write is refused decides again from a new read, not from the old one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterARefusedWrite_TheNextRoundDecidesAgain(bool withdrawn)
    {
        _registry.Seed(Seed(TenantStates.Suspended) with { SuspensionAppliedAt = T0, PurgeAfter = T0 });
        _registry.AddEvent("acme", 1, EventKinds.PurgeConfirmed, "alice");
        _registry.BeforeNextTransition = async () =>
        {
            await _registry.RequestPurgeWithdrawalAsync("acme", 1, Carol, CancellationToken.None);
            _ = withdrawn
                ? await _registry.ApprovePurgeWithdrawalAsync("acme", 1, Bob, CancellationToken.None)
                : await _registry.RefusePurgeWithdrawalAsync("acme", 1, Bob, CancellationToken.None);
        };

        await Observer().ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(TenantStates.Suspended, State()); // refused: the row is not the one that was read

        await Observer().ObserveOnceAsync(CancellationToken.None);
        Assert.Equal(withdrawn ? TenantStates.Suspended : TenantStates.Deleting, State());
    }

    /// <summary>
    /// A row as old as its backup may still have a purge that is due and was withdrawn since. While the head is not
    /// one that the registry recorded, or cannot be read, it is not started.
    /// </summary>
    [Fact]
    public async Task APurgeThatIsDue_IsNotStarted_OnAHeadThatTheRegistryDidNotRecord()
    {
        SeedSuspended(updatedAt: DateTimeOffset.UtcNow.AddHours(-1), purgeAfter: DateTimeOffset.UtcNow.AddMinutes(-1), appliedAt: DateTimeOffset.UtcNow.AddMinutes(-30));
        var row = Row();
        _registry.Recorded = new RecordedHead("abc", ["def"]);

        await Round(_registry); // Git does not answer
        Assert.Equal(row, Row());
        _files.Head = new RepositoryHead("newer", true, new Dictionary<string, string>());
        await Round(_registry);
        Assert.Equal(row, Row());

        _files.Head = new RepositoryHead("def", true, new Dictionary<string, string>());
        await Round(_registry);
        Assert.Equal(TenantStates.Deleting, Row().State);
    }

    /// <summary>A purge that is held, confirmed or withdrawn starts another wait: that it is late is said again.</summary>
    [Theory]
    [InlineData(EventKinds.PurgeHeld)]
    [InlineData(EventKinds.PurgeConfirmed)]
    [InlineData(EventKinds.PurgeWithdrawn)]
    public async Task ASuspensionThatIsLateAgain_IsReportedAgain(string since)
    {
        SeedSuspended(updatedAt: DateTimeOffset.UtcNow.AddHours(-1));
        _registry.AddEvent("acme", 1, EventKinds.Suspended, "olga");
        _registry.AddEvent("acme", 1, EventKinds.SuspensionLate, "tenant-manager");
        _registry.AddEvent("acme", 1, since, "tenant-manager");
        _cluster.App = App(sync: "OutOfSync");

        await Round();
        await Round();

        Assert.Equal(2, _registry.Events.Count(e => e.Kind == EventKinds.SuspensionLate));
    }

    /// <summary>
    /// The events of a purge that a disaster interrupted come back with the registry. They say nothing of
    /// the purge that was held, confirmed and started again: the file is removed only after a new verification.
    /// </summary>
    [Fact]
    public async Task Deleting_AVerificationFromBeforeTheLastStart_DoesNotCount()
    {
        Seed(TenantStates.Deleting);
        _registry.AddEvent("acme", 1, EventKinds.PurgeStarted, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.FileRemoved, "tenant-manager", "old");
        _registry.AddEvent("acme", 1, EventKinds.PurgeStarted, "tenant-manager");

        await Observer().ObserveOnceAsync(CancellationToken.None);

        Assert.Equal(TenantStates.Deleting, State());
        Assert.Equal(4, _registry.Events.Count);
    }

    [Fact]
    public async Task ASuspensionByAnOperator_IsNeverPurged()
    {
        SeedSuspended(purgeAfter: null, appliedAt: _now);
        _cluster.App = App();

        _now = _now.AddYears(1);
        await Round();

        Assert.Equal(TenantStates.Suspended, State());
        Assert.Empty(_registry.Outbox);
    }

    // ------------------------------------------------------------------ held by a closed window

    private void CloseTheWindow(bool manualSync = true) => _cluster.Windows = SyncWindows.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
    {
        spec = new { syncWindows = new[] { new { kind = "deny", schedule = "* * * * *", duration = "1h", applications = new[] { "tenant-acme" }, manualSync } } },
    }));

    [Theory]
    [InlineData(TenantStates.Provisioning)]
    [InlineData(TenantStates.Migrating)]
    public async Task ATenantThatWaitsForAClosedWindow_IsHeld_NotFailed(string state)
    {
        Seed(state, updatedAt: _now.AddHours(-9));
        _cluster.App = App("OutOfSync");
        CloseTheWindow();

        await Round();
        await Round();

        Assert.Equal(state, State());
        Assert.Contains("window", Row().HeldReason);
        Assert.NotNull(Row().HeldSince);
        Assert.Single(_registry.Events, e => e.Kind == EventKinds.Held);
    }

    [Fact]
    public async Task WhenTheWindowOpens_TheTenantIsNoLongerHeld_AndHasTheWholeDeadlineAgain()
    {
        Seed(TenantStates.Provisioning, updatedAt: _now.AddHours(-9));
        _cluster.App = App("OutOfSync");
        CloseTheWindow();
        await Round();

        _cluster.Windows = SyncWindows.None;
        await Round();
        Assert.Null(Row().HeldSince);
        Assert.Single(_registry.Events, e => e.Kind == EventKinds.HoldEnded);

        _now = _now.AddMinutes(29);
        await Round();
        Assert.Equal(TenantStates.Provisioning, State());
        _now = _now.AddMinutes(2);
        await Round();
        Assert.Equal(TenantStates.Failed, State());
    }

    [Fact]
    public async Task ATenantInSync_WhoseHealthIsMissing_IsNotHeldByAWindow()
    {
        Seed(TenantStates.Provisioning, updatedAt: _now.AddMinutes(-31));
        _cluster.App = App("Synced", "Degraded");
        CloseTheWindow();

        await Round();

        Assert.Equal(TenantStates.Failed, State());
    }

    [Fact]
    public async Task ASyncThatTheWindowStoppedHalfway_IsHeld()
    {
        Seed(TenantStates.Provisioning, updatedAt: _now.AddHours(-9));
        _cluster.App = App("OutOfSync", phase: "Running") with { OperationMessage = "Sync operation blocked by sync window" };

        await Round();

        Assert.NotNull(Row().HeldSince);
        Assert.Equal(TenantStates.Provisioning, State());
    }

    // ------------------------------------------------------------------ the sync that the service starts (PG-D11)

    [Fact]
    public async Task ASuspensionInAClosedWindow_StartsOneSync_OfTheRevisionsThatArgoCdCompared()
    {
        SeedSuspended();
        _cluster.App = App("OutOfSync");
        CloseTheWindow();

        await Round();

        var sync = Assert.Single(_syncer.Started);
        Assert.Equal(("tenant-acme", "suspension"), (sync.Application, sync.Reason));
        Assert.Equal(["p1", "t1"], sync.Revisions);
        var started = Assert.Single(_registry.Events, e => e.Kind == EventKinds.SyncStarted);
        Assert.Equal("suspension", started.Detail!["reason"]!.GetValue<string>());
        Assert.NotNull(Row().HeldSince);
    }

    [Fact]
    public async Task ASuspensionInAClosedWindow_StartsNoSync_OnAHeadThatTheRegistryDidNotRecord()
    {
        SeedSuspended();
        _cluster.App = App("OutOfSync");
        CloseTheWindow();
        _registry.Recorded = new RecordedHead("abc", []);
        _files.Head = new RepositoryHead("newer", true, new Dictionary<string, string>());

        await Round(_registry);
        Assert.Empty(_syncer.Started);

        _files.Head = new RepositoryHead("abc", true, new Dictionary<string, string>());
        await Round(_registry);
        Assert.Single(_syncer.Started);
    }

    [Fact]
    public async Task APurgeInAClosedWindow_StartsASync()
    {
        SeedOffboarding();
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));
        _cluster.App = App("OutOfSync");
        CloseTheWindow();

        await Round();

        Assert.Equal("purge", Assert.Single(_syncer.Started).Reason);
    }

    /// <summary>
    /// The limit of PG-D11 (ADR 0012, O3). A resume and an onboarding are <c>provisioning</c>, a tier
    /// change is <c>migrating</c>, a release leaves a tenant <c>ready</c> or <c>failed</c>.
    /// </summary>
    [Theory]
    [InlineData(TenantStates.Provisioning, null)]
    [InlineData(TenantStates.Migrating, MovePhases.Copy)]
    [InlineData(TenantStates.Migrating, MovePhases.Retire)]
    [InlineData(TenantStates.Ready, null)]
    [InlineData(TenantStates.Failed, null)]
    public async Task AResume_ATierChange_AndARelease_NeverStartASync(string state, string? phase)
    {
        Seed(state, movePhase: phase);
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));
        _cluster.App = App("OutOfSync");
        CloseTheWindow();

        await Round();

        Assert.Empty(_syncer.Started);
        // The request itself cannot be made either, whoever asks.
        Assert.Null(LimitedSync.For(Row(), _cluster.App, _files.At["t1"]));
        Assert.Null(LimitedSync.For(Row(), _cluster.App, _files.At["t1"].Replace("active", "suspended")));
    }

    [Fact]
    public async Task ASuspensionWhoseFileArgoCdHasNotComparedYet_StartsNoSync()
    {
        var t = SeedSuspended();
        // A sync now would apply the active tenant, and a release that waits, outside the window.
        _files.At["t1"] = GitCliWriter.Render(OutboxProcessor.SpecOf(t with { State = TenantStates.Ready }));
        _cluster.App = App("OutOfSync");
        CloseTheWindow();

        await Round();

        Assert.Empty(_syncer.Started);
    }

    [Fact]
    public async Task InAnOpenWindow_ArgoCdSyncsByItself_TheServiceStartsNothing()
    {
        SeedSuspended();
        _cluster.App = App("OutOfSync");

        await Round();

        Assert.Empty(_syncer.Started);
        Assert.Null(Row().HeldSince);
    }

    [Theory]
    [InlineData(false, "Succeeded", "OutOfSync")] // the window does not let a manual sync pass
    [InlineData(true, "Running", "OutOfSync")] // another sync is running
    [InlineData(true, "Succeeded", "Unknown")] // Argo CD could not compare: an unsigned commit
    public async Task ASuspension_StartsNoSync_WhenItCouldNotPass(bool manualSync, string phase, string sync)
    {
        SeedSuspended();
        _cluster.App = App(sync, phase: phase);
        CloseTheWindow(manualSync);

        await Round();

        Assert.Empty(_syncer.Started);
    }

    // ------------------------------------------------------------------ the product

    [Fact]
    public async Task TheProductOfTheLastSync_IsShown_ForAReadyTenantToo()
    {
        Seed(TenantStates.Ready);
        _cluster.App = App() with { Product = new ProductDeployment("sha256:build", T0) };

        await Round();

        Assert.Equal(new ProductView("sha256:build", Placeholder: false, T0, Overdue: false), _products.Of("acme"));
        Assert.Empty(_registry.Events);
    }

    [Fact]
    public async Task AReadyTenantOnThePlaceholder_IsOverdueAfter30Minutes()
    {
        Seed(TenantStates.Ready, updatedAt: _now.AddMinutes(-29));
        _cluster.App = App() with { Product = new ProductDeployment("sha256:empty", _now.AddHours(-1)) };

        await Round();
        Assert.Equal((true, false), (_products.Of("acme")!.Placeholder, _products.Of("acme")!.Overdue));

        _now = _now.AddMinutes(1);
        await Round();
        Assert.True(_products.Of("acme")!.Overdue);
    }

    [Fact]
    public async Task ATenantWithoutAnApplication_HasNoProduct()
    {
        Seed(TenantStates.Ready);
        _cluster.App = App() with { Product = new ProductDeployment("sha256:build", T0) };
        await Round();

        _cluster.App = null;
        await Round();

        Assert.Null(_products.Of("acme"));
    }
}

internal sealed class FakeFiles : ITenantRepository
{
    /// <summary>The tenant's file by commit.</summary>
    public Dictionary<string, string> At { get; } = [];

    /// <summary>The file at a commit that is not in <see cref="At"/>.</summary>
    public Func<string?> Of { get; set; } = () => null;

    public RepositoryHead? Head { get; set; }

    public Task<RepositoryHead> ReadHeadAsync(CancellationToken ct) => Head is { } head ? Task.FromResult(head) : throw new InvalidOperationException("Git does not answer");

    public Task<string?> FileAtAsync(string commit, string tenantId, CancellationToken ct) => Task.FromResult(At.TryGetValue(commit, out var file) ? file : commit.StartsWith('t') ? Of() : null);
}

internal sealed class RecordingSyncer : IApplicationSyncer
{
    public List<LimitedSync> Started { get; } = [];

    public Task<bool> StartAsync(LimitedSync sync, CancellationToken ct)
    {
        Started.Add(sync);
        return Task.FromResult(true);
    }
}

internal sealed class FakeCluster : IClusterReader
{
    public SyncWindows Windows { get; set; } = SyncWindows.None;

    public SyncWindows ProductWindows { get; set; } = SyncWindows.None;

    public Task<SyncWindows> SyncWindowsAsync(string project, CancellationToken ct) => Task.FromResult(project == "products" ? ProductWindows : Windows);

    /// <summary>The Application of the product, where it has one of its own.</summary>
    public ApplicationState? ProductApp { get; set; }

    public Task<IReadOnlyList<ApplicationState>> ProductApplicationsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ApplicationState>>(ProductApp is null ? [] : [ProductApp]);

    /// <summary>The Pods that have not ended; null: the list cannot be read.</summary>
    public List<string>? Pods { get; set; } = [];

    public Task<IReadOnlyList<string>?> LivingPodsAsync(string ns, CancellationToken ct)
    {
        Assert.Equal("tenant-acme", ns);
        return Task.FromResult<IReadOnlyList<string>?>(Pods?.ToList());
    }

    /// <summary>The cluster's API does not answer.</summary>
    public bool Down { get; set; }

    public Task<IReadOnlyList<ApplicationState>> TenantApplicationsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ApplicationState>>(App is null ? [] : [App]);

    public ApplicationState? App { get; set; }

    public List<JobState> Jobs { get; } = [];

    /// <summary>The tenant's only provisioning Job.</summary>
    public JobState Job
    {
        set
        {
            Jobs.Clear();
            Jobs.Add(value);
        }
    }

    public bool NamespaceExists { get; set; }

    public List<string> Volumes { get; } = [];

    public Task<ApplicationState?> GetApplicationAsync(string name, CancellationToken ct) => Down ? throw new InvalidOperationException("no answer")
        : Task.FromResult(name == "tenant-acme--product" ? ProductApp : name == "tenant-acme" ? App : null);

    public Task<IReadOnlyList<JobState>> ProvisioningJobsAsync(string tenantId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobState>>(Jobs.ToList());

    public Task<bool> NamespaceExistsAsync(string name, CancellationToken ct) => Task.FromResult(NamespaceExists);

    public Task<IReadOnlyList<string>> VolumesClaimedInAsync(string ns, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Volumes.ToList());
}

internal sealed class RecordingWriter : IGitOpsWriter
{
    public List<(string Id, PurgeVerified Proof)> Removed { get; } = [];

    public List<TenantSpec> Restored { get; } = [];

    public Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct, PushGuard? guard = null) => Task.FromResult("written-sha");

    public Task<string> RemoveTenantAsync(string id, PurgeVerified proof, CancellationToken ct)
    {
        Removed.Add((id, proof));
        return Task.FromResult("removed-sha");
    }

    public Task<string?> RestoreTenantAsync(TenantSpec spec, CancellationToken ct, PushGuard? guard = null)
    {
        Restored.Add(spec);
        return Task.FromResult<string?>($"restored-{spec.Id}");
    }
}

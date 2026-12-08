using Microsoft.Extensions.Logging.Abstractions;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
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
    private readonly PlacementOptions _placement = new() { StandardCluster = "cad", PremiumCluster = "cad" };

    private TenantObserver Observer() => new(_registry, _registry, _cluster, _writer, _placement,
        new ObserverOptions { FailedAfterMinutes = 30 }, TimeProvider.System, NullLogger<TenantObserver>.Instance);

    private Tenant Seed(string state, string tier = Tiers.Standard, int generation = 1, string? movePhase = null, DateTimeOffset? updatedAt = null)
    {
        var t = new Tenant("acme", "Acme", tier, state, generation, updatedAt ?? T0, movePhase);
        _registry.Seed(t);
        return t;
    }

    private static ApplicationState App(string sync = "Synced", string health = "Healthy", string phase = "Succeeded",
        DateTimeOffset? created = null, DateTimeOffset? finished = null, bool deleting = false) =>
        new(created ?? T0.AddSeconds(30), deleting, sync, ["p1", "t1"], health, phase, finished ?? T0.AddSeconds(90), ["p1", "t1"], "msg");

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
}

internal sealed class FakeCluster : IClusterReader
{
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

    public Task<ApplicationState?> GetApplicationAsync(string name, CancellationToken ct) => Task.FromResult(App);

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

    public Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct) => Task.FromResult("written-sha");

    public Task<string> RemoveTenantAsync(string id, PurgeVerified proof, CancellationToken ct)
    {
        Removed.Add((id, proof));
        return Task.FromResult("removed-sha");
    }

    public Task<string?> RestoreTenantAsync(TenantSpec spec, CancellationToken ct)
    {
        Restored.Add(spec);
        return Task.FromResult<string?>($"restored-{spec.Id}");
    }
}

using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.GitOps;

/// <summary>
/// The worker turns each outbox entry into at most one commit: the file is a
/// pure function of the registry row, so redoing an entry after a crash
/// between push and completion writes nothing new.
/// </summary>
public sealed class OutboxProcessorTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly GitTestRepo _repo;
    private readonly InMemoryTenantRegistry _registry = new();
    private readonly FakeOutboxStore _outbox = new();
    private readonly PlacementOptions _placement = new() { StandardCluster = "cad", PremiumCluster = "cad" };

    public OutboxProcessorTests(SigningKeyFixture keys)
    {
        _repo = new GitTestRepo(keys);
    }

    public void Dispose() => _repo.Dispose();

    private OutboxProcessor Processor() =>
        new(_registry, _outbox, new GitCliWriter(_repo.Options(), new FakePurgeLookup()), _placement);

    private void Seed(string state, string tier = Tiers.Standard, string? movePhase = null) =>
        _registry.Seed(new Tenant("acme", "Acme", tier, state, 1, DateTimeOffset.UtcNow, movePhase));

    [Fact]
    public async Task Worker_OneOutboxEntry_WritesOneCommit()
    {
        Seed(TenantStates.Provisioning);
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Onboard));

        var processed = await Processor().ProcessPendingAsync(CancellationToken.None);

        Assert.Equal(1, processed);
        var log = Assert.Single(_repo.Log());
        Assert.EndsWith("tenant(acme): onboard", log);
        var (item, sha) = Assert.Single(_outbox.Completed);
        Assert.Equal(1, item.Id);
        Assert.Equal(log[..40], sha);
        Assert.Contains("lifecycle: \"active\"", _repo.FileAtHead("tenants/acme.yaml"));
    }

    [Fact]
    public async Task Worker_RestartAfterPush_DoesNotWriteSecondCommit()
    {
        Seed(TenantStates.Provisioning);
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Onboard));
        _outbox.FailNextCompletion = true; // the process dies after the push, before the entry is completed

        await Assert.ThrowsAsync<InvalidOperationException>(() => Processor().ProcessPendingAsync(CancellationToken.None));
        Assert.Single(_repo.Log());
        Assert.Single(_outbox.Pending);

        var processed = await Processor().ProcessPendingAsync(CancellationToken.None); // a new process, a new working clone state

        Assert.Equal(1, processed);
        Assert.Single(_repo.Log());
        Assert.Empty(_outbox.Pending);
        Assert.Equal(_repo.Log()[0][..40], Assert.Single(_outbox.Completed).Sha);
    }

    [Fact]
    public async Task Worker_StatesMapToLifecycleAndMove()
    {
        Seed(TenantStates.Provisioning);
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Onboard));
        await Processor().ProcessPendingAsync(CancellationToken.None);

        Seed(TenantStates.Migrating, Tiers.Premium, MovePhases.Copy);
        _outbox.Add(new OutboxItem(2, "acme", 1, OutboxKinds.ChangeTier));
        await Processor().ProcessPendingAsync(CancellationToken.None);
        var migrating = _repo.FileAtHead("tenants/acme.yaml")!;

        Seed(TenantStates.Deleting, Tiers.Premium);
        _outbox.Add(new OutboxItem(3, "acme", 1, OutboxKinds.Purge));
        await Processor().ProcessPendingAsync(CancellationToken.None);
        var deleting = _repo.FileAtHead("tenants/acme.yaml")!;

        Assert.Contains("tier: \"premium\"\n", migrating);
        Assert.Contains("move: \"standard-to-premium\"\n", migrating);
        Assert.Contains("lifecycle: \"purge\"\n", deleting);
        Assert.DoesNotContain("move:", deleting);
        Assert.Equal(
            ["tenant(acme): onboard", "tenant(acme): change tier to premium", "tenant(acme): purge"],
            _repo.Log().Select(l => l[41..]).ToArray());
    }

    [Theory]
    [InlineData(TenantStates.Migrating, MovePhases.Copy, "standard-to-premium")]
    [InlineData(TenantStates.Migrating, MovePhases.Retire, "standard-to-premium-retire")]
    [InlineData(TenantStates.Migrating, null, null)]
    [InlineData(TenantStates.Failed, MovePhases.Copy, "standard-to-premium")]
    [InlineData(TenantStates.Ready, null, null)]
    public void SpecOf_MoveComesFromTheMovePhase(string state, string? phase, string? move)
    {
        var spec = OutboxProcessor.SpecOf(
            new Tenant("acme", "Acme", Tiers.Premium, state, 1, DateTimeOffset.UtcNow, phase), _placement);

        Assert.Equal(move, spec.Move);
    }

    [Fact]
    public async Task Worker_EntryForUnknownTenant_IsNotCompleted()
    {
        _outbox.Add(new OutboxItem(1, "ghost", 1, OutboxKinds.Onboard));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Processor().ProcessPendingAsync(CancellationToken.None));

        Assert.Empty(_repo.Log());
        Assert.Single(_outbox.Pending);
    }
}

internal sealed class FakeOutboxStore : IOutboxStore
{
    private readonly List<OutboxItem> _pending = [];

    public List<(OutboxItem Item, string Sha)> Completed { get; } = [];

    public IReadOnlyList<OutboxItem> Pending => _pending.ToList();

    public bool FailNextCompletion { get; set; }

    public void Add(OutboxItem item) => _pending.Add(item);

    public Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OutboxItem>>(_pending.OrderBy(i => i.Id).Take(max).ToList());

    public Task CompleteAsync(OutboxItem item, string commitSha, CancellationToken ct)
    {
        if (FailNextCompletion)
        {
            FailNextCompletion = false;
            throw new InvalidOperationException("simulated crash before completion");
        }
        _pending.Remove(item);
        Completed.Add((item, commitSha));
        return Task.CompletedTask;
    }
}

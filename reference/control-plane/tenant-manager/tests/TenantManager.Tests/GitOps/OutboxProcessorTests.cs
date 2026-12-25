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
    private readonly SigningKeyFixture _keys;
    private readonly GitTestRepo _repo;
    private readonly InMemoryTenantRegistry _registry = new();
    private readonly FakeOutboxStore _outbox = new();

    public OutboxProcessorTests(SigningKeyFixture keys)
    {
        _keys = keys;
        _repo = new GitTestRepo(keys);
    }

    public void Dispose() => _repo.Dispose();

    private OutboxProcessor Processor() =>
        new(_registry, _outbox, new GitCliWriter(_repo.Options(), new FakePurgeLookup()));

    private void Seed(string state, string tier = Tiers.Standard, string? movePhase = null) =>
        _registry.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, tier, "pool-a", state, 1, DateTimeOffset.UtcNow, movePhase));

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
            new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Premium, "pool-a", state, 1, DateTimeOffset.UtcNow, phase));

        Assert.Equal(move, spec.Move);
    }

    private static readonly Audit Olga = new("olga", "r");

    /// <summary>A tenant that is suspended in the registry and in Git, and that an operator has just resumed: the entry waits.</summary>
    private async Task ResumedAndNotYetWritten()
    {
        Seed(TenantStates.Suspended);
        _registry.AddEvent("acme", 1, EventKinds.Suspended, "olga");
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Suspend));
        await Processor().ProcessPendingAsync(CancellationToken.None);
        Assert.Equal(ResultKind.Accepted, (await _registry.ResumeAsync("acme", Olga, CancellationToken.None)).Kind);
        _outbox.Add(new OutboxItem(2, "acme", 1, OutboxKinds.Resume));
    }

    /// <summary>
    /// The tenant is suspended again after the worker read the resumed row and before it pushes, at the first
    /// push or at the one that follows a rejected one: the file never says active.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ASuspensionUnderThePush_IsNotOvertakenByTheOlderResume(int atPush)
    {
        await ResumedAndNotYetWritten();
        var pushes = 0;
        var writer = new GitCliWriter(_repo.Options(), new FakePurgeLookup())
        {
            BeforePushForTests = async () =>
            {
                pushes++;
                if (pushes < atPush)
                {
                    _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", _keys.Fingerprint); // this push will be rejected
                }
                else if (pushes == atPush)
                {
                    await _registry.SuspendAsync("acme", Olga, CancellationToken.None);
                    _outbox.Add(new OutboxItem(3, "acme", 1, OutboxKinds.Suspend));
                }
            },
        };

        await new OutboxProcessor(_registry, _outbox, writer).ProcessPendingAsync(CancellationToken.None);
        await new OutboxProcessor(_registry, _outbox, writer).ProcessPendingAsync(CancellationToken.None);

        Assert.Equal(atPush, pushes);
        Assert.DoesNotContain(_repo.Log(), l => l.EndsWith("tenant(acme): resume", StringComparison.Ordinal));
        Assert.Contains("lifecycle: \"suspended\"", _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Empty(_outbox.Pending);
    }

    /// <summary>A row that changes at every try is not written from an old reading: the entry waits for the next round.</summary>
    [Fact]
    public async Task ARowThatNeverStandsStill_LeavesItsEntryPending()
    {
        await ResumedAndNotYetWritten();
        var commits = _repo.Log().Length;
        var writer = new GitCliWriter(_repo.Options(), new FakePurgeLookup())
        {
            BeforePushForTests = async () => _registry.Seed((await _registry.GetAsync("acme", CancellationToken.None))!),
        };

        await Assert.ThrowsAsync<RowChangedException>(() => new OutboxProcessor(_registry, _outbox, writer).ProcessPendingAsync(CancellationToken.None));

        Assert.Single(_outbox.Pending);
        Assert.Equal(commits, _repo.Log().Length);
    }

    /// <summary>While a push runs a request for the tenant waits, so a Git host that hangs must not hold it for ever.</summary>
    [Fact]
    public async Task APushThatHangs_IsEnded_AndItsEntryStays()
    {
        Seed(TenantStates.Provisioning);
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Onboard));
        var hook = Path.Combine(_repo.Remote, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexec sleep 60\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var writer = new GitCliWriter(_repo.Options(), new FakePurgeLookup()) { PushLimit = TimeSpan.FromSeconds(2) };
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var ended = await Assert.ThrowsAsync<InvalidOperationException>(() => new OutboxProcessor(_registry, _outbox, writer).ProcessPendingAsync(CancellationToken.None));

        Assert.Contains("longer than", ended.Message);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        Assert.Single(_outbox.Pending);
    }

    /// <summary>A deleted tenant has no file. An entry that is left of it writes none, and does not stop the others.</summary>
    [Fact]
    public async Task AnEntryOfADeletedTenant_WritesNoFile_AndTheOthersGoOn()
    {
        Seed(TenantStates.Deleted);
        _registry.Seed(new Tenant("globex", "Globex", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, 1, DateTimeOffset.UtcNow));
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Resume));
        _outbox.Add(new OutboxItem(2, "globex", 1, OutboxKinds.Suspend));

        Assert.Equal(2, await Processor().ProcessPendingAsync(CancellationToken.None));

        Assert.Null(_repo.FileAtHead("tenants/acme.yaml"));
        Assert.Contains("suspended", _repo.FileAtHead("tenants/globex.yaml"));
        Assert.Null(_outbox.Completed[0].Sha);
        Assert.Throws<ArgumentException>(() => OutboxProcessor.SpecOf(_registry.GetAsync("acme", CancellationToken.None).Result!));
    }

    [Fact]
    public async Task Worker_EntryForUnknownTenant_IsNotCompleted()
    {
        _outbox.Add(new OutboxItem(1, "ghost", 1, OutboxKinds.Onboard));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Processor().ProcessPendingAsync(CancellationToken.None));

        Assert.Empty(_repo.Log());
        Assert.Single(_outbox.Pending);
    }

    /// <summary>
    /// The record store does not answer. The one file that closes a tenant is written, also behind an entry that has to wait;
    /// nothing else is. That holds on a foreign head too, which stays a foreign one.
    /// </summary>
    [Fact]
    public async Task WhileTheRecordStoreIsAway_OnlyAnOrderThatCloses_IsWritten()
    {
        var store = new TenantManager.Tests.Moves.InMemoryRecordStore();
        var guard = new TenantManager.Api.Moves.MoveGuard(_registry, null, store, new TenantManager.Api.Moves.MoveBook(TenantManager.Tests.Moves.HubInMemory.OptionsOf("site-a"), new TenantManager.Tests.Moves.WordSeal("x")));
        OutboxProcessor Guarded(TenantManager.Api.Moves.MoveGuard by) => new(_registry, _outbox, new GitCliWriter(_repo.Options(), new FakePurgeLookup(), new TenantManager.Api.Moves.GuardedHeads(_registry, by)));
        Tenant Row(string id, string state, string ring = "standard") => new(id, id, TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, 1, DateTimeOffset.UtcNow) { Ring = ring };
        foreach (var (id, n) in new[] { ("acme", 1), ("globex", 2) })
        {
            _registry.Seed(Row(id, TenantStates.Ready));
            _outbox.Add(new OutboxItem(n, id, 1, OutboxKinds.Onboard));
        }
        Assert.Equal(2, await Guarded(guard).ProcessPendingAsync(CancellationToken.None));

        store.FailReads = true;
        var away = new TenantManager.Api.Moves.MoveGuard(_registry, null, store, new TenantManager.Api.Moves.MoveBook(TenantManager.Tests.Moves.HubInMemory.OptionsOf("site-a"), new TenantManager.Tests.Moves.WordSeal("x")));
        _registry.Seed(Row("globex", TenantStates.Ready, "early"));
        _outbox.Add(new OutboxItem(3, "globex", 1, OutboxKinds.ChangeRing));
        _registry.Seed(Row("initech", TenantStates.Suspended));
        _outbox.Add(new OutboxItem(4, "initech", 1, OutboxKinds.Suspend)); // it has no file: a new one is not only a closing
        _registry.Seed(Row("acme", TenantStates.Suspended));
        _outbox.Add(new OutboxItem(5, "acme", 1, OutboxKinds.Suspend));

        await Assert.ThrowsAsync<UnknownHeadException>(() => Guarded(away).ProcessPendingAsync(CancellationToken.None));

        Assert.Contains("lifecycle: \"suspended\"", _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Contains("ring: \"standard\"", _repo.FileAtHead("tenants/globex.yaml"));
        Assert.Null(_repo.FileAtHead("tenants/initech.yaml"));
        Assert.Equal([3, 4], _outbox.Pending.Select(p => p.Id));

        _registry.Seed(Row("acme", TenantStates.Provisioning));
        _outbox.Add(new OutboxItem(6, "acme", 1, OutboxKinds.Resume));
        await Assert.ThrowsAsync<UnknownHeadException>(() => Guarded(away).ProcessPendingAsync(CancellationToken.None));
        Assert.Contains("lifecycle: \"suspended\"", _repo.FileAtHead("tenants/acme.yaml")); // it opens nobody

        _registry.Seed(Row("globex", TenantStates.Suspended));
        _repo.PushFromOtherClone("tenants/x.txt", "x", _keys.Fingerprint);
        await Assert.ThrowsAsync<UnknownHeadException>(() => Guarded(away).ProcessPendingAsync(CancellationToken.None));
        Assert.Contains("lifecycle: \"suspended\"", _repo.FileAtHead("tenants/globex.yaml"));
        Assert.Contains("ring: \"standard\"", _repo.FileAtHead("tenants/globex.yaml")); // the ring waits
        Assert.NotNull(await _registry.WhyNotAsync(_repo.Log()[0][..40], CancellationToken.None));

        // Never on a commit of somebody else.
        _registry.Seed(Row("acme", TenantStates.Ready));
        _repo.PushFromOtherClone("tenants/acme.yaml", _repo.FileAtHead("tenants/acme.yaml")!.Replace("suspended", "active"), null);
        _registry.Seed(Row("acme", TenantStates.Suspended));
        await Assert.ThrowsAsync<UnsignedHeadException>(() => Guarded(away).ProcessPendingAsync(CancellationToken.None));
    }

    [Fact]
    public void Closed_IsTheSameFile_AndNothingButClosed()
    {
        const string head = "id: \"acme\"\ngeneration: 3\nring: \"standard\"\n";
        const string open = head + "lifecycle: \"active\"\n", closed = head + "lifecycle: \"suspended\"\n";
        foreach (var (before, after) in new (string, string?)[]
        {
            (open, closed), (closed, closed), (head + "lifecycle: \"purge\"\n", null), (head, null),
            (open + "arrival: {}\nrehearsal: {}\nencryptedColumns: \"a.b.c\"\n", closed), // an order ends a rehearsal
            (open + "move: \"arriving\"\ncopied: {}\nrehearsal: {}\nencryptedColumns: \"a.b.c\"\n", closed + "move: \"arriving\"\ncopied: {}\nencryptedColumns: \"a.b.c\"\n"),
            (open + "move: \"departing\"\nstop: 1\narrival: {}\n", closed + "move: \"departing\"\nstop: 1\narrival: {}\n"),
        })
        {
            Assert.Equal(after, GitCliWriter.Closed(before));
        }
        // What removes data goes out. What only this file may know stays, until a comparison has written it down.
        const string old = closed + "move: \"prepared\"\noldCopy: true\nstop: 7\n", refused = closed + "move: \"refused\"\noldCopy: true\narrivalChart: \"x\"\n";
        Assert.Equal((closed + "move: \"prepared\"\nstop: 7\n", closed), (GitCliWriter.Closed(old), GitCliWriter.Closed(old, kept: true)));
        Assert.Equal((closed + "move: \"refused\"\narrivalChart: \"x\"\n", closed), (GitCliWriter.Closed(refused), GitCliWriter.Closed(refused, kept: true)));
        Assert.True(TenantManager.Api.Recovery.TenantFile.Parse("tenants/acme.yaml", GitCliWriter.Closed(old)!).OldCopy);
    }

    /// <summary>However many entries wait, an order that closes is read.</summary>
    [Fact]
    public async Task EntriesThatWait_KeepNoOrderThatClosesFromBeingRead()
    {
        var store = new TenantManager.Tests.Moves.InMemoryRecordStore();
        TenantManager.Api.Moves.MoveGuard Guard() => new(_registry, null, store, new TenantManager.Api.Moves.MoveBook(TenantManager.Tests.Moves.HubInMemory.OptionsOf("site-a"), new TenantManager.Tests.Moves.WordSeal("x")));
        OutboxProcessor Guarded() => new(_registry, _outbox, new GitCliWriter(_repo.Options(), new FakePurgeLookup(), new TenantManager.Api.Moves.GuardedHeads(_registry, Guard())));
        Tenant Row(string id, string state) => new(id, id, TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, 1, DateTimeOffset.UtcNow);
        _registry.Seed(Row("acme", TenantStates.Ready));
        _outbox.Add(new OutboxItem(1, "acme", 1, OutboxKinds.Onboard));
        await Guarded().ProcessPendingAsync(CancellationToken.None);
        for (var i = 0; i < 7; i++)
        {
            _registry.Seed(Row($"new{i}", TenantStates.Provisioning));
            _outbox.Add(new OutboxItem(2 + i, $"new{i}", 1, OutboxKinds.Onboard));
        }
        _registry.Seed(Row("acme", TenantStates.Suspended));
        _outbox.Add(new OutboxItem(20, "acme", 1, OutboxKinds.Suspend));
        store.FailReads = true;
        await Assert.ThrowsAsync<UnknownHeadException>(() => Guarded().ProcessPendingAsync(CancellationToken.None, max: 3));
        Assert.Contains("lifecycle: \"suspended\"", _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Equal(7, _outbox.Pending.Count);
    }
}

internal sealed class FakeOutboxStore : IOutboxStore
{
    private readonly List<OutboxItem> _pending = [];

    public List<(OutboxItem Item, string? Sha)> Completed { get; } = [];

    public IReadOnlyList<OutboxItem> Pending => _pending.ToList();

    public bool FailNextCompletion { get; set; }

    public void Add(OutboxItem item) => _pending.Add(item);

    public Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct, long after = 0) =>
        Task.FromResult<IReadOnlyList<OutboxItem>>(_pending.Where(i => i.Id > after).OrderBy(i => i.Id).Take(max).ToList());

    public Task CompleteAsync(OutboxItem item, string? commitSha, CancellationToken ct)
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

using Microsoft.Extensions.Logging;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.GitOps;

/// <summary>
/// The service writes only on a head that its registry recorded. In ordinary operation nobody notices; on any
/// other head it writes nothing, says why with both commits, and goes on when two people have confirmed it.
/// </summary>
public sealed class RepositoryHeadTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private static readonly Audit Olga = new("olga", "r");
    private readonly SigningKeyFixture _keys;
    private readonly GitTestRepo _repo;
    private readonly ReconciliationStatus _status = new();
    private readonly Lines _log = new();

    public RepositoryHeadTests(SigningKeyFixture keys)
    {
        _keys = keys;
        _repo = new GitTestRepo(keys);
    }

    public void Dispose() => _repo.Dispose();

    private sealed class Lines : ILogger<TenantReconciler>
    {
        public List<string> Text { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Text.Add(formatter(state, exception));
    }

    /// <summary>One instance: its registry, its outbox, and clones of its own.</summary>
    private sealed class Instance(RepositoryHeadTests test, string name, InMemoryTenantRegistry registry, FakeOutboxStore? outbox = null, GitOpsOptions? options = null)
    {
        private readonly GitOpsOptions _options = options ?? test._repo.Options(name);

        public InMemoryTenantRegistry Registry => registry;

        public FakeOutboxStore Outbox { get; } = outbox ?? new FakeOutboxStore();

        public GitCliWriter Writer => field ??= new GitCliWriter(_options, new FakePurgeLookup(), registry);

        private TenantReconciler Reconciler => field ??= new TenantReconciler(registry, registry, new GitTenantRepository(_options), Writer,
            new ReconcilerOptions { Confirmations = 2 }, test._status, test._log, registry);

        /// <summary>As the real store does it: an entry that is completed leaves an event with its commit.</summary>
        public async Task<int> Work()
        {
            var before = Outbox.Completed.Count;
            var n = await new OutboxProcessor(registry, Outbox, Writer).ProcessPendingAsync(CancellationToken.None);
            foreach (var (item, sha) in Outbox.Completed.Skip(before).ToList())
            {
                await registry.RecordEventAsync(item.TenantId, item.Generation, EventKinds.Committed, sha, null, CancellationToken.None);
            }
            return n;
        }

        public async Task<ReconciliationReport> Rounds(int n = 3)
        {
            for (var i = 1; i < n; i++)
            {
                await Reconciler.ReconcileOnceAsync(CancellationToken.None);
            }
            return await Reconciler.ReconcileOnceAsync(CancellationToken.None);
        }

        private int _entry;

        public async Task Onboard(string id)
        {
            await registry.OnboardAsync(new NewTenant(id, id, "prod", "standard", "pool-a", "customer", "standard"), Olga, CancellationToken.None);
            Outbox.Add(new OutboxItem(++_entry, id, 1, OutboxKinds.Onboard));
            await Work();
            registry.CompleteOutbox();
        }

        public async Task Suspend(string id, bool work = true)
        {
            await registry.SuspendAsync(id, Olga, CancellationToken.None);
            Outbox.Add(new OutboxItem(++_entry, id, 1, OutboxKinds.Suspend));
            if (work)
            {
                await Work();
                registry.CompleteOutbox();
            }
        }
    }

    /// <summary>The registry as a backup of now would bring it back.</summary>
    private static InMemoryTenantRegistry Backup(InMemoryTenantRegistry registry) => registry.Copy();

    private string File(string id) => _repo.FileAtHead($"tenants/{id}.yaml") ?? "none";

    private string Head => _repo.Log()[^1][..40];

    private async Task Confirm(InMemoryTenantRegistry registry, params string[] people)
    {
        foreach (var who in people)
        {
            await registry.ConfirmAsync(Head, new Audit(who, "r"), CancellationToken.None);
        }
    }

    /// <summary>Restored from a backup, with the recovery mode forgotten.</summary>
    [Fact]
    public async Task AnOlderRegistry_OnANewerHead_WritesNothing_AndTheReportAndTheLogSayWhy()
    {
        var before = new Instance(this, "a", new InMemoryTenantRegistry());
        await before.Onboard("acme");
        await before.Onboard("globex");
        var backup = before.Registry.Copy();
        var recorded = backup.Recorded!.Last!;
        await before.Suspend("acme");
        var head = Head;

        var restored = new Instance(this, "b", backup);
        var report = await restored.Rounds();

        Assert.Equal(head, Head);
        Assert.Contains("suspended", File("acme"));
        Assert.Equal(["acme"], report.Differing);
        Assert.Empty(report.Restored);
        Assert.Contains(head, report.Blocked);
        Assert.Contains(recorded, report.Blocked);
        Assert.Contains("Recovery:Enabled", report.Blocked);
        Assert.Contains(_log.Text, l => l.Contains(head) && l.Contains(recorded));

        // A request that the older registry takes is not written either, nor its entry closed; and an entry whose
        // file is by chance as wanted is not closed on that head. Only an order to close is written, on the file that is there.
        restored.Outbox.Add(new OutboxItem(8, "globex", 1, OutboxKinds.Onboard));
        await Assert.ThrowsAsync<UnknownHeadException>(restored.Work);
        await restored.Registry.SuspendAsync("globex", Olga, CancellationToken.None);
        await restored.Work();
        Assert.Contains("suspended", File("globex"));
        Assert.Contains("suspended", File("acme"));
        Assert.Contains(Head, (await restored.Rounds()).Blocked); // and the head is still a foreign one
    }

    /// <summary>The process dies before its push: the head is still the one it was made on.</summary>
    [Fact]
    public async Task ACrashBeforeThePush_NeedsNobody()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        one.Writer.BeforePushForTests = () => throw new TimeoutException("killed");
        await Assert.ThrowsAsync<TimeoutException>(() => one.Suspend("acme"));

        var again = new Instance(this, "b", one.Registry, one.Outbox);
        await again.Work();

        Assert.Contains("suspended", File("acme"));
        one.Registry.CompleteOutbox();
        Assert.Null((await again.Rounds()).Blocked);
    }

    /// <summary>The process dies after its push and before the event. Then somebody changes the row again: still nobody is needed.</summary>
    [Fact]
    public async Task ACrashAfterThePush_NeedsNobody()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        one.Outbox.FailNextCompletion = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => one.Suspend("acme"));
        Assert.Contains("suspended", File("acme"));
        await one.Registry.ResumeAsync("acme", Olga, CancellationToken.None);

        var again = new Instance(this, "b", one.Registry, one.Outbox);
        await again.Work();

        Assert.Contains("active", File("acme"));
        one.Registry.CompleteOutbox();
        Assert.Null((await again.Rounds()).Blocked);
    }

    /// <summary>A rolling update: both write, and one's push arrives while the other is about to push on the same head.</summary>
    [Fact]
    public async Task TwoInstancesOnOneRegistry_NeedNobody()
    {
        var registry = new InMemoryTenantRegistry();
        var (old, young) = (new Instance(this, "a", registry), new Instance(this, "b", registry));
        await old.Onboard("acme");
        await young.Onboard("globex");
        var first = true;
        young.Writer.BeforePushForTests = async () =>
        {
            if (first)
            {
                first = false;
                await old.Suspend("acme");
            }
        };

        await young.Suspend("globex"); // rejected once, and made again on the other one's commit

        Assert.False(first);
        Assert.Contains("suspended", File("acme"));
        Assert.Contains("suspended", File("globex"));
        Assert.Null((await old.Rounds()).Blocked);
        Assert.Null((await young.Rounds()).Blocked);
    }

    /// <summary>A new installation starts by itself, also when its first push fails. A registry without the row on a repository with commits, as at an upgrade, does not.</summary>
    [Fact]
    public async Task AMissingRow_IsAStartOnlyWhenBothAreEmpty()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        Assert.Null((await one.Rounds()).Blocked);
        one.Writer.BeforePushForTests = () => throw new TimeoutException("killed");
        await Assert.ThrowsAsync<TimeoutException>(() => one.Onboard("acme"));
        one.Writer.BeforePushForTests = null;
        await one.Work();
        one.Registry.CompleteOutbox();
        Assert.Contains("active", File("acme"));

        one.Registry.Recorded = null;
        Assert.Contains(Head, (await one.Rounds()).Blocked);
        await one.Suspend("acme"); // what only closes is written, and does not make the head a known one
        Assert.Contains("suspended", File("acme"));
        Assert.NotNull((await one.Rounds()).Blocked);
        Assert.NotNull((await new Instance(this, "b", new InMemoryTenantRegistry()).Rounds()).Blocked); // an empty registry

        using var empty = new GitTestRepo(_keys); // and a repository that was lost
        Assert.Contains("empty", (await new Instance(this, "c", one.Registry, options: empty.Options("c")).Rounds()).Blocked);
        await one.Registry.AcceptHeadAsync(null, CancellationToken.None); // until a recovery has accepted that it is
        Assert.Null((await new Instance(this, "d", one.Registry, options: empty.Options("d")).Rounds(1)).Blocked);
    }

    /// <summary>Two different people name the head, and the service goes on from it; not from one that comes after it.</summary>
    [Fact]
    public async Task AConfirmedHead_IsGoneOnFrom_AndAnotherOneAfterItIsNot()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        await one.Onboard("globex");
        _repo.Remove("acme", "remove acme without a purge", _keys.Fingerprint);
        Assert.NotNull((await one.Rounds()).Blocked);

        await Confirm(one.Registry, "ann");
        await Confirm(one.Registry, "ann");
        Assert.NotNull((await one.Rounds()).Blocked);
        await Confirm(one.Registry, "ben");
        Assert.Null((await one.Rounds()).Blocked);
        Assert.Contains("active", File("acme")); // written back from the registry

        await Confirm(one.Registry, "ann", "ben");
        _repo.Remove("globex", "and globex", _keys.Fingerprint);
        Assert.Contains(Head, (await one.Rounds()).Blocked);
        Assert.Equal("none", File("globex"));
    }
}

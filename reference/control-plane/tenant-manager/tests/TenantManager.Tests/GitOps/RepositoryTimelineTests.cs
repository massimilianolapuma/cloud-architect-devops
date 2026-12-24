using Microsoft.Extensions.Logging;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.GitOps;

/// <summary>
/// An instance in normal mode on a registry that is older than the tenants repository: restored from a backup,
/// with the recovery mode forgotten. It writes nothing and says why; in every ordinary case it writes as before.
/// </summary>
public sealed class RepositoryTimelineTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private static readonly Audit Olga = new("olga", "r");
    private readonly SigningKeyFixture _keys;
    private readonly GitTestRepo _repo;
    private readonly ReconciliationStatus _status = new();
    private readonly Lines _log = new();

    public RepositoryTimelineTests(SigningKeyFixture keys)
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
    private sealed class Instance(RepositoryTimelineTests test, string name, InMemoryTenantRegistry registry, FakeOutboxStore? outbox = null, GitOpsOptions? options = null)
    {
        private readonly GitOpsOptions _options = options ?? test._repo.Options(name);

        public InMemoryTenantRegistry Registry => registry;

        public FakeOutboxStore Outbox { get; } = outbox ?? new FakeOutboxStore();

        private RepositoryTimeline Timeline => field ??= new RepositoryTimeline(registry, _options);

        private GitCliWriter Writer => field ??= new GitCliWriter(_options, new FakePurgeLookup(), Timeline);

        private TenantReconciler Reconciler => field ??= new TenantReconciler(registry, registry, new GitTenantRepository(_options), Writer,
            new ReconcilerOptions { Confirmations = 2 }, test._status, test._log, Timeline);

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

    [Fact]
    public async Task OnAnOlderRegistry_NothingIsWritten_AndTheReportAndTheLogSayWhy()
    {
        var before = new Instance(this, "a", new InMemoryTenantRegistry());
        await before.Onboard("acme");
        await before.Onboard("globex");
        var backup = Backup(before.Registry);
        await before.Suspend("acme");
        var head = _repo.Log()[^1];

        var restored = new Instance(this, "b", backup); // Recovery:Enabled was forgotten
        var report = await restored.Rounds();

        Assert.Equal(head, _repo.Log()[^1]);
        Assert.Contains("suspended", File("acme"));
        Assert.Equal(["acme"], report.Differing);
        Assert.Empty(report.Restored);
        Assert.Contains("tenant(acme): suspend", report.Blocked);
        Assert.Contains("the registry is older", report.Blocked);
        Assert.Contains("Recovery:Enabled", report.Blocked);
        Assert.Contains(_log.Text, l => l.Contains("the registry is older"));
        Assert.Same(report, _status.Last);

        // A request that the older registry takes is not written over the newer state either, nor its entry closed.
        await restored.Registry.SuspendAsync("globex", Olga, CancellationToken.None);
        restored.Outbox.Add(new OutboxItem(9, "globex", 1, OutboxKinds.Suspend));
        await Assert.ThrowsAsync<OtherTimelineException>(restored.Work);
        Assert.Equal(head, _repo.Log()[^1]);
        Assert.Single(restored.Outbox.Pending);
    }

    /// <summary>The backup had an entry that waited, and the file is by chance as its row says: that too would make the registry "know" the newer head.</summary>
    [Fact]
    public async Task AnEntryThatFindsItsFileAsWanted_DoesNotAcknowledgeANewerHead()
    {
        var before = new Instance(this, "a", new InMemoryTenantRegistry());
        await before.Onboard("acme");
        await before.Onboard("globex");
        var backup = Backup(before.Registry);
        await before.Suspend("acme");
        var restored = new Instance(this, "b", backup);
        restored.Outbox.Add(new OutboxItem(1, "globex", 1, OutboxKinds.Onboard));

        await Assert.ThrowsAsync<OtherTimelineException>(restored.Work);

        Assert.NotNull((await restored.Rounds()).Blocked);
        Assert.Contains("suspended", File("acme"));
    }

    /// <summary>The process dies after the push and before its event: the commit was recorded before it left.</summary>
    [Fact]
    public async Task ACrashBetweenThePushAndTheEvent_IsNoOtherTimeline()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        await one.Registry.SuspendAsync("acme", Olga, CancellationToken.None);
        one.Outbox.Add(new OutboxItem(8, "acme", 1, OutboxKinds.Suspend));
        one.Outbox.FailNextCompletion = true;
        await Assert.ThrowsAsync<InvalidOperationException>(one.Work);
        // Before it starts again somebody changes the row: file and row differ, and it is still one timeline.
        await one.Registry.ResumeAsync("acme", Olga, CancellationToken.None);
        one.Outbox.Add(new OutboxItem(9, "acme", 1, OutboxKinds.Resume));

        var again = new Instance(this, "b", one.Registry, one.Outbox);
        await again.Work();
        one.Registry.CompleteOutbox();

        Assert.Contains("active", File("acme"));
        Assert.Null((await again.Rounds()).Blocked);
    }

    [Fact]
    public async Task TwoInstancesOnOneRegistry_KnowEachOthersCommits()
    {
        var registry = new InMemoryTenantRegistry();
        var (old, young) = (new Instance(this, "a", registry), new Instance(this, "b", registry));
        await old.Onboard("acme");
        await young.Onboard("globex");
        await old.Suspend("acme");

        Assert.Null((await young.Rounds()).Blocked);
        await young.Suspend("globex");
        Assert.Contains("suspended", File("globex"));
    }

    [Fact]
    public async Task AnEmptyRegistryWithAnEmptyRepository_Starts_AndAnEmptyRegistryWithAFullOne_DoesNot()
    {
        var first = new Instance(this, "a", new InMemoryTenantRegistry());
        Assert.Null((await first.Rounds()).Blocked);
        await first.Onboard("acme");
        Assert.Contains("active", File("acme"));

        var lost = new Instance(this, "b", new InMemoryTenantRegistry());
        Assert.NotNull((await lost.Rounds()).Blocked);
        await Assert.ThrowsAsync<OtherTimelineException>(() => lost.Onboard("globex"));
    }

    /// <summary>The Git host came back empty: the registry would fill it with what it has, without anybody having compared.</summary>
    [Fact]
    public async Task AnEmptyRepository_ThatWasNotEmptyBefore_IsNotFilled()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        using var empty = new GitTestRepo(_keys);
        var after = new Instance(this, "b", one.Registry, options: empty.Options("b"));

        Assert.Contains("empty", (await after.Rounds()).Blocked);
        Assert.Empty(empty.Log());
    }

    /// <summary>The very first push is refused, or the process dies before it: the commit is recorded and the repository was never anything but empty.</summary>
    [Fact]
    public async Task AFirstPushThatFails_LeavesNoLostRepositoryBehind()
    {
        var registry = new InMemoryTenantRegistry();
        await registry.RecordAsync("acme", "of a push that never arrived", CancellationToken.None);
        var one = new Instance(this, "a", registry);

        Assert.Null((await one.Rounds()).Blocked);
        await one.Onboard("acme");
        Assert.Contains("active", File("acme"));
    }

    /// <summary>Two people signed that the repository is right as it is, empty; a later loss is seen again.</summary>
    [Fact]
    public async Task AnEmptyRepository_ThatARecoveryAccepted_IsWrittenAgain()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        using var empty = new GitTestRepo(_keys);
        await one.Registry.AcceptHeadAsync(RepositoryTimeline.EmptyAccepted, CancellationToken.None);
        var after = new Instance(this, "b", one.Registry, options: empty.Options("b"));

        Assert.Null((await after.Rounds()).Blocked);
        await after.Onboard("globex");
        Assert.NotNull(empty.FileAtHead("tenants/globex.yaml"));

        using var again = new GitTestRepo(_keys);
        Assert.NotNull((await new Instance(this, "c", one.Registry, options: again.Options("c")).Rounds()).Blocked);
    }

    /// <summary>
    /// A person merges the head that this registry knows into a line with a newer commit of the service. The
    /// known side does not answer for the other one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMerge_DoesNotHideANewerCommitOfTheService_OnItsOtherSide(bool newerIsTheFirstParent)
    {
        var before = new Instance(this, "a", new InMemoryTenantRegistry());
        await before.Onboard("acme");
        await before.Onboard("globex");
        var older = Backup(before.Registry);
        _repo.InClone("Person", _keys.Fingerprint, (dir, git) =>
        {
            // From the first commit: the newer suspension, beside the head that the backup knows.
            git(["checkout", "--quiet", "-b", "newer", "HEAD~1"]);
            var file = Path.Combine(dir, "tenants", "acme.yaml");
            System.IO.File.WriteAllText(file, System.IO.File.ReadAllText(file).Replace("\"active\"", "\"suspended\""));
            git(["commit", "-a", "-m", "tenant(acme): suspend"]);
            if (newerIsTheFirstParent)
            {
                git(["merge", "-m", "merge", "main"]);
            }
            else
            {
                git(["checkout", "--quiet", "main"]);
                git(["merge", "-m", "merge", "newer"]);
            }
        });

        var restored = new Instance(this, "b", older);

        Assert.Contains("tenant(acme): suspend", (await restored.Rounds()).Blocked ?? "nothing");
        Assert.Contains("suspended", File("acme"));
    }

    /// <summary>Only one of the two tables comes back older: the other one would still know the newest head.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APartOfAnOlderRegistry_IsNoRegistryToWriteFrom(bool tenants)
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        await one.Onboard("globex");
        var backup = Backup(one.Registry);
        await one.Suspend("acme");
        one.Registry.RestorePart(backup, tenants);

        var report = await new Instance(this, "b", one.Registry).Rounds();

        Assert.Contains("only a part of the registry was restored", report.Blocked);
        Assert.Contains("acme", report.Blocked);
        Assert.DoesNotContain("globex", report.Blocked);
        Assert.Contains("suspended", File("acme"));

        await one.Registry.AcceptHeadAsync(_repo.Log()[^1][..40], CancellationToken.None); // a completed recovery
        Assert.Null((await new Instance(this, "c", one.Registry).Rounds(1)).Blocked);
    }

    /// <summary>
    /// The limit of the check, kept as a test so that nobody takes it for more: when the repository is as old as
    /// the registry, or older, nothing in the two tells that something was decided since. Only the cluster knows.
    /// </summary>
    [Fact]
    public async Task ARegistryAndARepositoryThatAreBothOlder_AreNotFoundOut()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        var (backup, head) = (Backup(one.Registry), _repo.Log()[^1][..40]);
        await one.Suspend("acme");
        _repo.Git(_repo.Remote, "update-ref", "refs/heads/main", head);

        Assert.Null((await new Instance(this, "b", backup).Rounds()).Blocked);
        Assert.Contains("active", File("acme"));
    }

    private static Task<IReadOnlyList<CommitLine>> NoHistory(CancellationToken ct) => throw new InvalidOperationException("not asked for");

    private sealed class Fixed(RepositoryHead? head) : ITenantRepository
    {
        public Task<RepositoryHead> ReadHeadAsync(CancellationToken ct) => head is null ? throw new InvalidOperationException("Git does not answer") : Task.FromResult(head);

        public Task<string?> FileAtAsync(string commit, string tenantId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<CommitLine>> HistoryAsync(string head, CancellationToken ct) => NoHistory(ct);
    }

    /// <summary>What a comparison found does not outlive a round that failed, a head that nobody of the service signed, or a lock that was lost.</summary>
    [Theory]
    [InlineData("the read fails")]
    [InlineData("the head is not signed")]
    [InlineData("the comparison fails")]
    [InlineData("the lock is lost and taken again")]
    [InlineData("a command holds the lock")]
    public async Task WhatWasFound_EndsWithTheFirstDoubt(string what)
    {
        var registry = new InMemoryTenantRegistry();
        await registry.RecordAsync("acme", "abc", CancellationToken.None);
        var timeline = new RepositoryTimeline(registry, new GitOpsOptions());
        var gate = new WriterGate(registry, timeline, Microsoft.Extensions.Logging.Abstractions.NullLogger<WriterGate>.Instance);
        Assert.True(await gate.MayWorkAsync("t", CancellationToken.None));
        Assert.Null(await timeline.CheckAsync("abc", NoHistory, CancellationToken.None));
        Assert.True(await gate.MayWorkAsync("t", CancellationToken.None)); // still the same lock
        Assert.Null(timeline.WhyNot);

        switch (what)
        {
            case "the read fails":
                await Assert.ThrowsAsync<InvalidOperationException>(() => timeline.ReadHeadAsync(new Fixed(null), CancellationToken.None));
                break;
            case "the head is not signed":
                Assert.NotNull(await timeline.ProveNowAsync(new Fixed(new RepositoryHead("abc", false, new Dictionary<string, string>())), CancellationToken.None));
                break;
            case "the comparison fails":
                await Assert.ThrowsAsync<InvalidOperationException>(() => timeline.CheckAsync("unknown", NoHistory, CancellationToken.None));
                break;
            case "the lock is lost and taken again":
                registry.Term++;
                Assert.True(await gate.MayWorkAsync("t", CancellationToken.None));
                break;
            default:
                await using (await registry.WithoutWritersAsync(CancellationToken.None))
                {
                    Assert.False(await gate.MayWorkAsync("t", CancellationToken.None));
                }
                break;
        }

        Assert.NotNull(timeline.WhyNot);
        Assert.Null(await timeline.CheckAsync("abc", NoHistory, CancellationToken.None)); // and the next good one ends the doubt
    }

    /// <summary>A doubt that comes while a comparison is under way is not wiped out by its result.</summary>
    [Fact]
    public async Task ADoubtDuringAComparison_Stays()
    {
        var registry = new InMemoryTenantRegistry();
        var timeline = new RepositoryTimeline(registry, new GitOpsOptions());

        var found = await timeline.CheckAsync("a head by hand", _ =>
        {
            timeline.Doubt("the lock was lost");
            return Task.FromResult<IReadOnlyList<CommitLine>>([]);
        }, CancellationToken.None);

        Assert.Equal("the lock was lost", found);
        Assert.Equal("the lock was lost", timeline.WhyNot);
    }

    /// <summary>A commit by hand with the service's key, as in A8 of the control-plane proof: repaired as before.</summary>
    [Fact]
    public async Task ACommitByHand_WithTheServicesKey_IsRepairedAsBefore()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        await one.Onboard("globex");
        _repo.Remove("acme", "remove acme without a purge", _keys.Fingerprint);

        var report = await one.Rounds();

        Assert.Null(report.Blocked);
        Assert.Contains("active", File("acme"));
    }

    /// <summary>The key was replaced: a head by another key stops the service as before; a seal by its own key on a history that it knows lets it go on.</summary>
    [Fact]
    public async Task AHeadByAnotherKey_StopsItAsBefore_AndASealLetsItGoOn()
    {
        var one = new Instance(this, "a", new InMemoryTenantRegistry());
        await one.Onboard("acme");
        _repo.PushFromOtherClone("tenants/note.yaml", "x\n", _keys.OtherFingerprint);
        Assert.Contains("not signed by the service key", (await one.Rounds()).Blocked);

        _repo.Remove("note", "seal: history read by two people", _keys.Fingerprint);

        Assert.Null((await one.Rounds()).Blocked);
        await one.Suspend("acme");
        Assert.Contains("suspended", File("acme"));
    }
}

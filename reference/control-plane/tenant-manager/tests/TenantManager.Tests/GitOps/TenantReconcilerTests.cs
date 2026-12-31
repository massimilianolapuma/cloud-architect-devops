using Microsoft.Extensions.Logging.Abstractions;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.GitOps;

/// <summary>The tenants repository as the reconciler reads it: files of the head, and whether the service signed it.</summary>
public sealed class GitTenantRepositoryTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly SigningKeyFixture _keys;
    private readonly GitTestRepo _repo;

    public GitTenantRepositoryTests(SigningKeyFixture keys)
    {
        _keys = keys;
        _repo = new GitTestRepo(keys);
    }

    public void Dispose() => _repo.Dispose();

    private GitTenantRepository Reader() => new(_repo.Options());

    [Fact]
    public async Task ReadHead_EmptyRemote_HasNoHeadAndNoFiles()
    {
        var head = await Reader().ReadHeadAsync(CancellationToken.None);

        Assert.Null(head.Sha);
        Assert.Empty(head.Files);
    }

    [Fact]
    public async Task ReadHead_ListsEveryFileWithItsContent_SignedByTheService()
    {
        _repo.PushFromOtherClone("tenants/acme.yaml", "id: \"acme\"\n", _keys.Fingerprint);
        _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", _keys.Fingerprint);

        var head = await Reader().ReadHeadAsync(CancellationToken.None);

        Assert.Equal(_repo.Log()[^1][..40], head.Sha);
        Assert.True(head.SignedByService);
        Assert.Equal(["tenants/acme.yaml", "tenants/globex.yaml"], head.Files.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("id: \"acme\"\n", head.Files["tenants/acme.yaml"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadHead_HeadNotSignedByTheService_IsReadButNotVerified(bool signedByOtherKey)
    {
        _repo.PushFromOtherClone("tenants/acme.yaml", "id: \"acme\"\n", _keys.Fingerprint);
        _repo.PushFromOtherClone("tenants/intruder.yaml", "id: \"intruder\"\n", signedByOtherKey ? _keys.OtherFingerprint : null);

        var head = await Reader().ReadHeadAsync(CancellationToken.None);

        Assert.False(head.SignedByService);
        Assert.Contains("tenants/intruder.yaml", head.Files.Keys);
    }

    [Fact]
    public async Task ReadHead_SecondRead_SeesTheNewHead()
    {
        var reader = Reader();
        _repo.PushFromOtherClone("tenants/acme.yaml", "a\n", _keys.Fingerprint);
        await reader.ReadHeadAsync(CancellationToken.None);
        _repo.PushFromOtherClone("tenants/acme.yaml", "b\n", _keys.Fingerprint);

        var head = await reader.ReadHeadAsync(CancellationToken.None);

        Assert.Equal("b\n", head.Files["tenants/acme.yaml"]);
    }
}

/// <summary>What the observer asks: the tenant's file at the commit that Argo CD compared.</summary>
public sealed class FileAtCommitTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly GitTestRepo _repo;

    public FileAtCommitTests(SigningKeyFixture keys) => _repo = new GitTestRepo(keys);

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task ReadsTheFileAsItWas_AlsoAtACommitPushedAfterTheLastFetch()
    {
        var reader = new GitTenantRepository(_repo.Options());
        _repo.PushFromOtherClone("tenants/acme.yaml", "one\n", null);
        var first = _repo.Log()[^1][..40];
        Assert.Equal("one\n", await reader.FileAtAsync(first, "acme", CancellationToken.None));
        _repo.PushFromOtherClone("tenants/acme.yaml", "two\n", null);
        var second = _repo.Log()[^1][..40];

        Assert.Equal("two\n", await reader.FileAtAsync(second, "acme", CancellationToken.None));
        Assert.Equal("one\n", await reader.FileAtAsync(first, "acme", CancellationToken.None));
        Assert.Null(await reader.FileAtAsync(second, "globex", CancellationToken.None));
    }

    [Theory]
    [InlineData("0123456789012345678901234567890123456789")] // not in the repository
    [InlineData("main")]
    [InlineData("--output=/tmp/x")]
    public async Task AnUnknownCommit_OrANameThatIsNotOne_HasNoFile(string commit)
    {
        _repo.PushFromOtherClone("tenants/acme.yaml", "one\n", null);

        Assert.Null(await new GitTenantRepository(_repo.Options()).FileAtAsync(commit, "acme", CancellationToken.None));
    }
}

/// <summary>
/// The reconciler of design D3: registry against repository, repair in one direction and
/// only by adding. A live tenant whose file is missing or differs gets it back, once the
/// difference is seen in two rounds in a row; a file without a live row is reported and
/// never removed; nothing is written on a head the service did not sign.
/// </summary>
public sealed class TenantReconcilerTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly SigningKeyFixture _keys;
    private readonly GitTestRepo _repo;
    private readonly InMemoryTenantRegistry _registry = new();
    private readonly ReconciliationStatus _status = new();
    private readonly GitCliWriter _writer;
    private readonly TenantReconciler _reconciler;

    public TenantReconcilerTests(SigningKeyFixture keys)
    {
        _keys = keys;
        _repo = new GitTestRepo(keys);
        _writer = new GitCliWriter(_repo.Options(), new FakePurgeLookup());
        _reconciler = new TenantReconciler(_registry, _registry, new GitTenantRepository(_repo.Options()), _writer,
            new ReconcilerOptions { Confirmations = 2 }, _status, NullLogger<TenantReconciler>.Instance);
    }

    public void Dispose() => _repo.Dispose();

    private Tenant Seed(string id, string state, string tier = Tiers.Standard, int generation = 1)
    {
        var t = new Tenant(id, id, TenantEnvironments.Prod, tier, "pool-a", state, generation, DateTimeOffset.UtcNow);
        _registry.Seed(t);
        return t;
    }

    private Task Write(Tenant t) => _writer.WriteTenantAsync(OutboxProcessor.SpecOf(t), CancellationToken.None);

    /// <summary>A commit outside the service, signed with its key (the A8 fault): removes a file.</summary>
    private void RemoveOutsideTheService(string path)
    {
        var dir = Path.Combine(_repo.Root, "fault");
        _repo.Git(_repo.Root, "clone", "--quiet", _repo.Remote, dir);
        _repo.Git(dir, "rm", "--quiet", path);
        _repo.Git(dir, "-c", "user.name=F", "-c", "user.email=f@cad.local", "commit", "--quiet", $"-S{_keys.Fingerprint}", "-m", "fault");
        _repo.Git(dir, "push", "--quiet", "origin", "HEAD:refs/heads/main");
    }

    private string Round() => _reconciler.ReconcileOnceAsync(CancellationToken.None).GetAwaiter().GetResult().Head ?? "";

    /// <summary>
    /// The file is written back as the row has it. A product that runs is not stopped by it, although the tenant is
    /// provisioning again; one that waits, or is held back by a phase, goes on waiting.
    /// </summary>
    [Theory]
    [InlineData(TenantStates.Ready, null, false, false)]
    [InlineData(TenantStates.Failed, null, false, false)]
    [InlineData(TenantStates.Provisioning, null, true, true)]
    [InlineData(TenantStates.Failed, null, true, true)]
    [InlineData(TenantStates.Migrating, MovePhases.Close, false, true)]
    [InlineData(TenantStates.Failed, MovePhases.Copy, false, true)]
    public async Task ALostFile_ComesBackWithTheFieldOfItsRow_AndNoOther(string state, string? phase, bool waits, bool field)
    {
        _registry.ProductApart = true;
        var acme = new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, 1, DateTimeOffset.UtcNow, phase) { ProductWaits = waits };
        _registry.Seed(acme);
        await Write(Seed("globex", TenantStates.Ready));
        await Write(acme);
        RemoveOutsideTheService("tenants/acme.yaml");

        Round();
        Round();

        Assert.Equal(field, _repo.FileAtHead("tenants/acme.yaml")!.Contains("productWaits: true\n"));
        Assert.Equal(waits, (await _registry.GetAsync("acme", CancellationToken.None))!.ProductWaits);
    }

    /// <summary>With both fields of its row (ADR 0014): a login that no file names would stay open at the next suspension. A row that is only read again is no change.</summary>
    [Theory]
    [InlineData(TenantStates.Ready)]
    [InlineData(TenantStates.Suspended)]
    [InlineData(TenantStates.Arriving)]
    public async Task ALostFile_ComesBackWithTheLoginsOfItsRow(string state)
    {
        var acme = new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, 1, DateTimeOffset.UtcNow)
        {
            Logins = ["1.8", "1.7"], LoginsLeave = ["1.6"], LoginsRequest = "0a0a0a0a",
            HubMove = state != TenantStates.Arriving ? null : new HubMove { Hub = "site-b", HubGeneration = 2, Build = "sha256:" + new string('a', 64), Paper = "x", Stored = true, Before = new DepartedBefore(1, "site-b", 2, "x", 1, ClosedMarks.None, null) { Logins = ["1.4"] } },
        };
        _registry.Seed(acme);
        await Write(acme);
        await Write(Seed("globex", TenantStates.Ready));
        RemoveOutsideTheService("tenants/acme.yaml");
        // PostgreSQL makes the lists anew at every read.
        void ReadAnew() => _registry.Seed(acme with { Logins = [.. acme.Logins!], LoginsLeave = [.. acme.LoginsLeave!], HubMove = acme.HubMove is null ? null : acme.HubMove with { Before = acme.HubMove.Before! with { Logins = ["1.4"] } } });

        ReadAnew();
        Round();
        ReadAnew();
        Round();

        Assert.Contains("logins: [\"1.8\", \"1.7\"]\nloginsLeave: [\"1.6\"]\nloginsRequest: \"0a0a0a0a\"\n", _repo.FileAtHead("tenants/acme.yaml"));
    }

    [Fact]
    public async Task MissingFileOfAReadyTenant_IsRestoredOnTheSecondRound_AndTheTenantIsProvisioningAgain()
    {
        var acme = Seed("acme", TenantStates.Ready);
        await Write(acme);
        await Write(Seed("initech", TenantStates.Ready));
        RemoveOutsideTheService("tenants/acme.yaml");

        var first = await _reconciler.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(["acme"], first.Differing);
        Assert.Empty(first.Restored);
        Assert.Null(_repo.FileAtHead("tenants/acme.yaml"));

        var second = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        var restored = Assert.Single(second.Restored);
        Assert.Equal("acme", restored.TenantId);
        Assert.Equal(GitCliWriter.Render(OutboxProcessor.SpecOf(acme)), _repo.FileAtHead("tenants/acme.yaml"));
        Assert.EndsWith("tenant(acme): restore", _repo.Log()[^1]);
        Assert.Equal(TenantStates.Provisioning, (await _registry.GetAsync("acme", CancellationToken.None))!.State);
        var evt = Assert.Single(_registry.Events, e => e.Kind == EventKinds.Restored);
        Assert.Equal(restored.Commit, evt.CommitSha);
        Assert.Same(second, _status.Last);
    }

    [Fact]
    public async Task DifferingFile_IsRestored_AfterTwoRounds()
    {
        var acme = Seed("acme", TenantStates.Ready);
        await Write(acme);
        _repo.PushFromOtherClone("tenants/acme.yaml", GitCliWriter.Render(OutboxProcessor.SpecOf(acme)).Replace("active", "purge"), _keys.Fingerprint);

        Round();
        Round();

        Assert.Contains("lifecycle: \"active\"", _repo.FileAtHead("tenants/acme.yaml"));
    }

    /// <summary>A file that says `active` again would open a tenant that is at another hub by now (ADR 0018).</summary>
    [Fact]
    public async Task TheFileOfADepartedTenant_IsWrittenBackClosed_AndTheTenantStaysDeparted()
    {
        var acme = Seed("acme", TenantStates.Ready);
        await Write(acme);
        var departed = acme with { State = TenantStates.Departed, HubMove = new HubMove { Stop = 1, Hub = "site-b", HubGeneration = 2, Paper = "x", Stored = true, HasDeparted = true } };
        _registry.Seed(departed);

        Round();
        Round();

        Assert.Contains("lifecycle: \"suspended\"\nmove: \"departed\"\nstop: 1\n", _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Equal(TenantStates.Departed, (await _registry.GetAsync("acme", CancellationToken.None))!.State);
    }

    /// <summary>A tenant in doubt keeps the file that is there, and stops the repair of nobody else.</summary>
    [Fact]
    public async Task TheFileOfATenantInDoubt_IsLeftAlone_AndTheOthersAreRepaired()
    {
        foreach (var id in new[] { "acme", "globex" })
        {
            await Write(Seed(id, TenantStates.Ready));
            _registry.Seed((await _registry.GetAsync(id, CancellationToken.None))! with { Ring = "early" });
        }
        var store = new TenantManager.Tests.Moves.InMemoryRecordStore();
        store.Files["acme/2/departure"] = "not a record";
        var guard = new TenantManager.Api.Moves.MoveGuard(_registry, null, store, new TenantManager.Api.Moves.MoveBook(TenantManager.Tests.Moves.HubInMemory.OptionsOf("site-a"), new TenantManager.Tests.Moves.WordSeal("x")));
        _registry.Recorded = new RecordedHead(_repo.Log()[^1][..40], []);
        var heads = new TenantManager.Api.Moves.GuardedHeads(_registry, guard);
        var reconciler = new TenantReconciler(_registry, _registry, new GitTenantRepository(_repo.Options("r")), new GitCliWriter(_repo.Options("w"), new FakePurgeLookup(), heads),
            new ReconcilerOptions { Confirmations = 1 }, _status, NullLogger<TenantReconciler>.Instance, heads);

        var report = await reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Equal(["globex"], report.Restored.Select(r => r.TenantId));
        Assert.Contains("ring: \"standard\"", _repo.FileAtHead("tenants/acme.yaml"));
    }

    /// <summary>The file of a tenant names the cluster in its row: no setting takes part, so none can move it.</summary>
    [Fact]
    public async Task ATenantOnAClusterThatTheSettingsNoLongerName_KeepsItsFile()
    {
        var acme = Seed("acme", TenantStates.Ready) with { Cluster = "pool-old" };
        _registry.Seed(acme);
        await Write(acme);

        Round();
        var report = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Empty(report.Differing);
        Assert.Contains("cluster: \"pool-old\"", _repo.FileAtHead("tenants/acme.yaml"));
    }

    [Fact]
    public async Task FileWithoutALiveRow_IsReported_AndNeverRemoved()
    {
        await Write(Seed("acme", TenantStates.Ready));
        var gone = Seed("umbrella", TenantStates.Ready);
        await Write(gone);
        _registry.Seed(gone with { State = TenantStates.Deleted });
        _repo.PushFromOtherClone("tenants/intruder.yaml", "id: \"intruder\"\n", _keys.Fingerprint);
        var commits = _repo.Log().Length;

        Round();
        var report = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Equal(["tenants/intruder.yaml", "tenants/umbrella.yaml"], report.OrphanFiles);
        Assert.NotNull(_repo.FileAtHead("tenants/intruder.yaml"));
        Assert.NotNull(_repo.FileAtHead("tenants/umbrella.yaml"));
        Assert.Equal(commits, _repo.Log().Length);
    }

    [Fact]
    public async Task UnsignedHead_NothingIsWritten_TheHeadIsReported()
    {
        var acme = Seed("acme", TenantStates.Ready);
        await Write(acme);
        await Write(Seed("initech", TenantStates.Ready));
        _repo.PushFromOtherClone("tenants/intruder.yaml", "id: \"intruder\"\n", signingKey: null);
        _repo.PushFromOtherClone("tenants/initech.yaml", "lifecycle: \"purge\"\n", signingKey: null);
        var head = _repo.Log()[^1][..40];

        Round();
        var report = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.False(report.HeadSignedByService);
        Assert.Equal(head, report.Head);
        Assert.Equal(["initech"], report.Differing);
        Assert.Equal(["tenants/intruder.yaml"], report.OrphanFiles);
        Assert.Empty(report.Restored);
        Assert.Contains("not signed", report.Blocked);
        Assert.Equal(head, _repo.Log()[^1][..40]);
        Assert.Equal(TenantStates.Ready, (await _registry.GetAsync("initech", CancellationToken.None))!.State);
    }

    [Fact]
    public async Task TenantWithAPendingOutboxEntry_IsLeftToTheWorker()
    {
        var acme = Seed("acme", TenantStates.Ready);
        await Write(acme);
        await _registry.SuspendAsync("acme", new Api.Registry.Audit("olga", "r"), CancellationToken.None); // file still active

        Round();
        var report = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Empty(report.Differing);
        Assert.Contains("lifecycle: \"active\"", _repo.FileAtHead("tenants/acme.yaml"));
    }

    /// <summary>The tenant is suspended after the reconciler read its row for the last time and before it pushes: no file says active.</summary>
    [Fact]
    public async Task ASuspensionUnderTheRestore_IsNotOvertaken()
    {
        await Write(Seed("anchor", TenantStates.Ready));
        Seed("acme", TenantStates.Ready); // without a file
        _writer.BeforePushForTests = async () => await _registry.SuspendAsync("acme", new Api.Registry.Audit("olga", "r"), CancellationToken.None);

        Round();
        var report = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Empty(report.Restored);
        Assert.Null(_repo.FileAtHead("tenants/acme.yaml"));
        Assert.Equal(TenantStates.Suspended, (await _registry.GetAsync("acme", CancellationToken.None))!.State);
        Assert.DoesNotContain(_registry.Events, e => e.Kind == EventKinds.Restored);
    }

    [Fact]
    public async Task DeletingTenantWithoutItsFile_IsNotRestored()
    {
        await Write(Seed("anchor", TenantStates.Ready));
        Seed("globex", TenantStates.Deleting, Tiers.Premium); // its file was removed after the verified purge

        Round();
        var report = await _reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Empty(report.Differing);
        Assert.Null(_repo.FileAtHead("tenants/globex.yaml"));
    }

    [Fact]
    public async Task SuspendedTenantMissingItsFile_IsRestored_StateKept()
    {
        var acme = Seed("acme", TenantStates.Suspended);
        await Write(acme);
        await Write(Seed("anchor", TenantStates.Ready));
        RemoveOutsideTheService("tenants/acme.yaml");

        Round();
        Round();

        Assert.Contains("lifecycle: \"suspended\"", _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Equal(TenantStates.Suspended, (await _registry.GetAsync("acme", CancellationToken.None))!.State);
        Assert.Contains(_registry.Events, e => e.Kind == EventKinds.Restored);
    }
}

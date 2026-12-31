using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Tests.GitOps;

/// <summary>Plan Task 9: the writer on a repository made with <c>git init --bare</c> and a clone.</summary>
public sealed class GitCliWriterTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly SigningKeyFixture _keys;
    private readonly GitTestRepo _repo;
    private readonly FakePurgeLookup _purges = new();

    public GitCliWriterTests(SigningKeyFixture keys)
    {
        _keys = keys;
        _repo = new GitTestRepo(keys);
    }

    public void Dispose() => _repo.Dispose();

    private GitCliWriter Writer(Func<Task>? beforePush = null)
    {
        var writer = new GitCliWriter(_repo.Options(), _purges);
        writer.BeforePushForTests = beforePush;
        return writer;
    }

    private static TenantSpec Acme(Lifecycle lifecycle = Lifecycle.Active, string tier = "standard", string? move = null) =>
        new("acme", "prod", 1, tier, "customer", "cad", "standard", lifecycle, move);

    [Fact]
    public async Task Write_CreatesFileAndOneCommit()
    {
        var sha = await Writer().WriteTenantAsync(Acme(), CancellationToken.None);

        var log = Assert.Single(_repo.Log());
        Assert.Equal($"{sha} tenant(acme): onboard", log);
        Assert.Equal(
            """
            id: "acme"
            env: "prod"
            generation: 1
            tier: "standard"
            class: "customer"
            cluster: "cad"
            ring: "standard"
            lifecycle: "active"

            """.ReplaceLineEndings("\n"),
            _repo.FileAtHead("tenants/acme.yaml"));
        var author = _repo.Git(_repo.Remote, "log", "-1", "--format=%an <%ae>", "main");
        Assert.Equal("tenant-manager <tenant-manager@cad.local>", author);
    }

    [Fact]
    public async Task Write_SameSpecTwice_SecondIsNoOp()
    {
        var writer = Writer();
        var first = await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        var second = await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Single(_repo.Log());
    }

    [Fact]
    public async Task Write_CommitIsSigned()
    {
        await Writer().WriteTenantAsync(Acme(), CancellationToken.None);

        var signature = _repo.Git(_repo.Remote, "log", "-1", "--format=%G?|%GF", "main");

        Assert.Equal($"G|{_keys.Fingerprint}", signature);
    }

    [Fact]
    public async Task Write_SuspendAndPurge_ChangeOnlyLifecycle()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);
        var active = _repo.FileAtHead("tenants/acme.yaml")!;

        await writer.WriteTenantAsync(Acme(Lifecycle.Suspended), CancellationToken.None);
        var suspended = _repo.FileAtHead("tenants/acme.yaml")!;
        await writer.WriteTenantAsync(Acme(Lifecycle.Purge), CancellationToken.None);
        var purge = _repo.FileAtHead("tenants/acme.yaml")!;

        Assert.Equal(active.Replace("lifecycle: \"active\"", "lifecycle: \"suspended\""), suspended);
        Assert.Equal(active.Replace("lifecycle: \"active\"", "lifecycle: \"purge\""), purge);
        Assert.Equal(
            ["tenant(acme): onboard", "tenant(acme): suspend", "tenant(acme): purge"],
            _repo.Log().Select(l => l[41..]).ToArray());
    }

    [Fact]
    public async Task Write_TierChange_HasMoveAndMessage()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        await writer.WriteTenantAsync(Acme(tier: "premium", move: "standard-to-premium"), CancellationToken.None);

        Assert.Equal("tenant(acme): change tier to premium", _repo.Log()[^1][41..]);
        Assert.Contains("move: \"standard-to-premium\"\n", _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Contains("tier: \"premium\"\n", _repo.FileAtHead("tenants/acme.yaml"));
    }

    [Fact]
    public async Task Write_BackToActiveAfterSuspend_IsResume()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);
        await writer.WriteTenantAsync(Acme(Lifecycle.Suspended), CancellationToken.None);

        await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        Assert.Equal("tenant(acme): resume", _repo.Log()[^1][41..]);
    }

    [Fact]
    public async Task Remove_DeletesFileWithOffboardMessage()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(Lifecycle.Purge), CancellationToken.None);
        _purges.Verified.Add(("acme", 42));

        var sha = await writer.RemoveTenantAsync("acme", new PurgeVerified(42), CancellationToken.None);

        Assert.Equal($"{sha} tenant(acme): offboard", _repo.Log()[^1]);
        Assert.Null(_repo.FileAtHead("tenants/acme.yaml"));
        Assert.Equal($"G|{_keys.Fingerprint}", _repo.Git(_repo.Remote, "log", "-1", "--format=%G?|%GF", "main"));
    }

    [Fact]
    public async Task Remove_BeforePurgeVerified_IsRefused()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(Lifecycle.Purge), CancellationToken.None);
        _purges.Verified.Add(("globex", 42)); // an event of another tenant

        await Assert.ThrowsAsync<PurgeNotVerifiedException>(() =>
            writer.RemoveTenantAsync("acme", new PurgeVerified(42), CancellationToken.None));

        Assert.NotNull(_repo.FileAtHead("tenants/acme.yaml"));
        Assert.Single(_repo.Log());
    }

    [Fact]
    public async Task Write_PushRejected_RebasesAndRetriesOnce()
    {
        var armed = false;
        var writer = Writer(beforePush: () =>
        {
            // A concurrent, signed commit of another writer lands on the remote
            // after this writer fetched: the first push is rejected.
            if (armed)
            {
                armed = false;
                _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", _keys.Fingerprint);
            }
            return Task.CompletedTask;
        });
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);
        armed = true;

        await writer.WriteTenantAsync(Acme(Lifecycle.Suspended), CancellationToken.None);

        var subjects = _repo.Log().Select(l => l[41..]).ToArray();
        Assert.Equal(["tenant(acme): onboard", "edit tenants/globex.yaml", "tenant(acme): suspend"], subjects);
        Assert.NotNull(_repo.FileAtHead("tenants/globex.yaml"));
        Assert.Equal($"G|{_keys.Fingerprint}", _repo.Git(_repo.Remote, "log", "-1", "--format=%G?|%GF", "main"));
    }

    [Fact]
    public async Task Write_OnEmptyRemote_FirstPushRaced_RetriesOnNewHead()
    {
        var armed = true;
        var writer = Writer(beforePush: () =>
        {
            // Another writer creates the branch while this one prepares the
            // repository's first commit.
            if (armed)
            {
                armed = false;
                _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", _keys.Fingerprint);
            }
            return Task.CompletedTask;
        });

        await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        Assert.Equal(["edit tenants/globex.yaml", "tenant(acme): onboard"], _repo.Log().Select(l => l[41..]).ToArray());
    }

    [Fact]
    public async Task Write_PushRejectedTwice_Throws()
    {
        var n = 0;
        var writer = Writer(beforePush: () =>
        {
            if (n > 0)
            {
                _repo.PushFromOtherClone($"tenants/other-{n}.yaml", "x\n", _keys.Fingerprint);
            }
            n++;
            return Task.CompletedTask;
        });
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        await Assert.ThrowsAsync<GitPushRejectedException>(() =>
            writer.WriteTenantAsync(Acme(Lifecycle.Suspended), CancellationToken.None));

        Assert.DoesNotContain(_repo.Log(), l => l.EndsWith("tenant(acme): suspend", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)] // unsigned
    [InlineData(true)]  // signed, but with a key that is not the service's
    public async Task Write_OnHeadNotSignedByService_DoesNotPush(bool signedByOtherKey)
    {
        await Writer().WriteTenantAsync(Acme(), CancellationToken.None);
        _repo.PushFromOtherClone("tenants/acme.yaml", "id: \"acme\"\ntier: \"premium\"\n",
            signedByOtherKey ? _keys.OtherFingerprint : null);
        var before = _repo.Log();

        await Assert.ThrowsAsync<UnsignedHeadException>(() =>
            Writer().WriteTenantAsync(Acme(Lifecycle.Suspended), CancellationToken.None));

        Assert.Equal(before, _repo.Log());
    }

    [Theory]
    [InlineData("fatal: unable to access 'https://x-access-token:tok_secret123@example.test/o/r.git/': 403",
        "fatal: unable to access 'https://***@example.test/o/r.git/': 403")]
    [InlineData("remote: https://user:p%40ss@git.local/r.git and ssh://git@host/r.git",
        "remote: https://***@git.local/r.git and ssh://***@host/r.git")]
    [InlineData("no url here", "no url here")]
    public void Redact_RemovesUserInfoFromUrls(string input, string expected)
    {
        Assert.Equal(expected, GitCliWriter.Redact(input));
    }

    // git 2.54 already strips the credentials from this message; the test guards
    // the whole path. Redact_RemovesUserInfoFromUrls proves the redaction itself,
    // for output that git does not clean (remote messages, other versions).
    [Fact]
    public async Task Write_CloneFailure_MessageHasNoCredentials()
    {
        var options = _repo.Options("cred");
        options.Remote = "https://user:s3cr3t-token@127.0.0.1:1/tenants.git";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new GitCliWriter(options, _purges).WriteTenantAsync(Acme(), CancellationToken.None));

        Assert.DoesNotContain("s3cr3t-token", error.Message);
    }

    [Fact]
    public async Task Restore_MissingFile_WritesItWithRestoreMessage_Signed()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);
        _repo.PushFromOtherClone("tenants/other.yaml", "x\n", _keys.Fingerprint);
        var dir = Path.Combine(_repo.Root, "other");
        _repo.Git(dir, "rm", "--quiet", "tenants/acme.yaml");
        _repo.Git(dir, "-c", "user.name=P", "-c", "user.email=p@cad.local", "commit", "--quiet", $"-S{_keys.Fingerprint}", "-m", "lose acme");
        _repo.Git(dir, "push", "--quiet", "origin", "HEAD:refs/heads/main");

        var sha = await writer.RestoreTenantAsync(Acme(), CancellationToken.None);

        Assert.Equal($"{sha} tenant(acme): restore", _repo.Log()[^1]);
        Assert.Equal(GitCliWriter.Render(Acme()), _repo.FileAtHead("tenants/acme.yaml"));
        Assert.Equal($"G {_keys.Fingerprint}", _repo.Git(_repo.Remote, "log", "-1", "--format=%G? %GF", "main"));
    }

    [Fact]
    public async Task Restore_FileAlreadyAsWanted_WritesNothing()
    {
        var writer = Writer();
        await writer.WriteTenantAsync(Acme(), CancellationToken.None);

        var sha = await writer.RestoreTenantAsync(Acme(), CancellationToken.None);

        Assert.Null(sha);
        Assert.Single(_repo.Log());
    }

    [Fact]
    public async Task Write_RetirePhaseOfTheMove_IsAccepted()
    {
        await Writer().WriteTenantAsync(Acme(tier: "premium", move: "standard-to-premium-retire"), CancellationToken.None);

        Assert.Contains("move: \"standard-to-premium-retire\"\n", _repo.FileAtHead("tenants/acme.yaml"));
    }

    [Fact]
    public async Task Write_MoveFromPremiumToStandard_IsRefused_NotBuilt()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Writer().WriteTenantAsync(Acme(tier: "standard", move: "premium-to-standard"), CancellationToken.None));
    }

    [Fact]
    public async Task Write_InvalidSpec_IsRefused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Writer().WriteTenantAsync(new TenantSpec("Acme", "prod", 1, "standard", "customer", "cad", "standard", Lifecycle.Active), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Writer().WriteTenantAsync(new TenantSpec("acme", "prod", 1, "standard", "customer", "cad\nlifecycle: purge", "standard", Lifecycle.Active), CancellationToken.None));
        Assert.Empty(_repo.Log());
    }

    // ---- the logins of the releases (ADR 0014)

    private static readonly LoginList Logins = ["1.8", "1.7", "owner"], Leaving = ["1.6"];

    private static TenantSpec WithLogins(LoginList? logins, LoginList? leave = null, Lifecycle lifecycle = Lifecycle.Active, string? move = null) =>
        new("acme", "prod", 1, "standard", "customer", "pool-a", "standard", lifecycle, move) { Logins = logins, LoginsLeave = leave };

    /// <summary>After `lifecycle`, `move` and `productWaits`, before `oldCopy`: one line each.</summary>
    [Fact]
    public void Render_TheLogins_HaveTheirPlace()
    {
        Assert.EndsWith("lifecycle: \"active\"\nproductWaits: true\nlogins: [\"1.8\", \"1.7\", \"owner\"]\nloginsLeave: [\"1.6\"]\n", GitCliWriter.Render(WithLogins(Logins, Leaving) with { ProductWaits = true }));
        Assert.EndsWith("move: \"prepared\"\nlogins: [\"1.6\"]\noldCopy: true\nstop: 3\n", GitCliWriter.Render(WithLogins(Leaving, move: "prepared") with { OfHubs = new HubFields(Stop: 3, OldCopy: true) }));
        Assert.DoesNotContain("logins", GitCliWriter.Render(WithLogins(null)));
        Assert.EndsWith("loginsLeave: [\"1.6\"]\nloginsRequest: \"0a0a0a0a\"\noldCopy: true\nstop: 3\n",
            GitCliWriter.Render(WithLogins(Logins, Leaving, move: "prepared") with { LoginsRequest = "0a0a0a0a", OfHubs = new HubFields(Stop: 3, OldCopy: true) }));
        Assert.EndsWith("logins: [\"1.6\"]\nloginsRequest: \"0a0a0a0a\"\n", GitCliWriter.Render(WithLogins(Leaving) with { LoginsRequest = "0a0a0a0a" }));
    }

    [Fact]
    public void Render_ListsThatTheChartWouldRefuse_AreNotWritten()
    {
        foreach (var spec in new[] { WithLogins([]), WithLogins(Logins, []), WithLogins(null, Leaving), WithLogins(Logins, ["1.7"]), WithLogins(["1.8", "1.7", "1.6", "1.5", "1.4"]), WithLogins(null) with { LoginsRequest = "0a0a0a0a" }, WithLogins(Logins) with { LoginsRequest = "0A0a0a0a" } })
        {
            Assert.Throws<ArgumentException>(() => GitCliWriter.Render(spec));
        }
    }

    /// <summary>R1: the closing file that is made of the file, and not of the row, names every login that exists too.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Closed_KeepsBothFieldsOfTheLogins(bool kept)
    {
        var closed = GitCliWriter.Render(WithLogins(Logins, Leaving, Lifecycle.Suspended) with { LoginsRequest = "0a0a0a0a" });
        Assert.Equal(closed, GitCliWriter.Closed(GitCliWriter.Render(WithLogins(Logins, Leaving) with { ProductWaits = true, LoginsRequest = "0a0a0a0a" }), kept));
        Assert.Equal(closed, GitCliWriter.Closed(closed, kept));
        Assert.Contains("logins: [\"1.6\"]\n", GitCliWriter.Closed(GitCliWriter.Render(WithLogins(Leaving, move: "prepared") with { OfHubs = new HubFields(Stop: 3, OldCopy: true) }), kept));
    }

    [Fact]
    public void Message_OfBothFilesOfAChange_AndOfWhatElseComesWithIt()
    {
        string Says(TenantSpec now, TenantSpec was) => GitCliWriter.Message("acme", GitCliWriter.Render(now), GitCliWriter.Render(was));
        Assert.Equal("tenant(acme): change logins", Says(WithLogins(Logins, Leaving), WithLogins(null)));
        Assert.Equal("tenant(acme): change logins", Says(WithLogins(Logins), WithLogins(Logins, Leaving)));
        Assert.Equal("tenant(acme): change logins", Says(WithLogins(Logins) with { LoginsRequest = "0a0a0a0b" }, WithLogins(Logins) with { LoginsRequest = "0a0a0a0a" }));
        Assert.Equal("tenant(acme): suspend", Says(WithLogins(Logins, Leaving, Lifecycle.Suspended), WithLogins(["owner"])));
        Assert.Equal("tenant(acme): open-product", Says(WithLogins(Logins), WithLogins(Logins, Leaving) with { ProductWaits = true }));
    }
}

internal sealed class FakePurgeLookup : IPurgeVerificationLookup
{
    public List<(string TenantId, long EventId)> Verified { get; } = [];

    public Task<bool> IsPurgeVerifiedAsync(string tenantId, PurgeVerified proof, CancellationToken ct) =>
        Task.FromResult(Verified.Contains((tenantId, proof.EventId)));
}

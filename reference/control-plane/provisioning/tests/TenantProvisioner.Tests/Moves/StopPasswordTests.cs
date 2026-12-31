using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>A Job that was killed at this point.</summary>
internal sealed class KilledException : Exception;

/// <summary>
/// The tenant's login and the entry in OpenBao, in memory, with a kill before or after any effect. A killed Job loses
/// its session, and with it the lock, as on the server.
/// </summary>
internal sealed class FakeStop : IMoveEntryStore, ITenantLogin
{
    public const string Old = "old password";
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string Password { get; set; } = Old;
    public MoveEntry? Entry { get; set; }
    public List<string> Effects { get; } = [];
    public int KillAt { get; set; } = -1; // 2n: before effect n; 2n+1: after it
    public int OpenSessions { get; set; }
    public int LocksTaken { get; set; }

    /// <summary>The logins of the tenant's releases that are open, at each look from 0 on.</summary>
    public Func<int, string[]>? OpenAtLook { get; set; }

    /// <summary>What the Job of a stop asks of the server, in its order: "look" and "end".</summary>
    public List<string> Asked { get; } = [];

    /// <summary>Runs before every effect of a Job: where another Job can come in between.</summary>
    public Func<string, Task>? Before { get; set; }

    private async Task EffectAsync(string name, Action act)
    {
        if (Before is { } before)
        {
            await before(name);
        }
        var at = Effects.Count * 2;
        Effects.Add(name);
        if (KillAt == at)
        {
            throw new KilledException();
        }
        act();
        if (KillAt == at + 1)
        {
            throw new KilledException();
        }
    }

    public Task<MoveEntry?> ReadAsync(CancellationToken ct) => Task.FromResult(Entry);

    public Task CreateAsync(long stop, CancellationToken ct) => EffectAsync("create entry", () =>
        Entry = Entry is null ? new MoveEntry(stop, null, 1) : throw new HttpRequestException("exists"));

    public Task UpdateAsync(MoveEntry entry, CancellationToken ct) => EffectAsync("store password", () =>
        Entry = Entry is { } e && e.Version == entry.Version ? entry with { Version = e.Version + 1 } : throw new HttpRequestException("403: may not create"));

    public Task DeleteAsync(CancellationToken ct) => EffectAsync("delete entry", () => Entry = null);

    public Task<ILoginSession?> OpenAsync(string password, CancellationToken ct)
    {
        if (password != Password)
        {
            return Task.FromResult<ILoginSession?>(null);
        }
        OpenSessions++;
        return Task.FromResult<ILoginSession?>(new Session(this));
    }

    private sealed class Session(FakeStop stop) : ILoginSession
    {
        private bool _locked;

        public async Task LockAsync(CancellationToken ct)
        {
            await stop._lock.WaitAsync(ct);
            _locked = true;
            stop.LocksTaken++;
        }

        public Task SetPasswordAsync(string password, CancellationToken ct) =>
            stop.EffectAsync("set password", () => stop.Password = _locked ? password : throw new InvalidOperationException("without the lock"));

        public Task<long> EndOwnSessionsAsync(CancellationToken ct)
        {
            stop.Asked.Add("end");
            return Task.FromResult(0L);
        }

        public Task<IReadOnlyList<string>> OpenLoginsAsync(CancellationToken ct)
        {
            stop.Asked.Add("look");
            return Task.FromResult<IReadOnlyList<string>>(stop.OpenAtLook?.Invoke(stop.Asked.Count(a => a == "look") - 1) ?? []);
        }

        public Task<long> OtherSessionsAsync(CancellationToken ct) => Task.FromResult((long)stop.OpenSessions - 1);

        public ValueTask DisposeAsync()
        {
            stop.OpenSessions--;
            if (_locked)
            {
                stop._lock.Release();
            }
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// The one login of a tenant at a stop (annex K, X1, and annex O of the provider migration): the new password is in
/// OpenBao before it is set, and every later Job sets the old one back. Nobody is locked out at any point.
/// </summary>
public class StopPasswordTests
{
    private static StopPassword Job(FakeStop stop) => new(stop, stop, FakeStop.Old) { Pause = TimeSpan.Zero };

    private static async Task CloseAsync(FakeStop stop, long number = 7)
    {
        var closed = await Job(stop).CloseAsync(number, CancellationToken.None);
        await closed.DisposeAsync();
    }

    private static async Task<FakeStop> BegunAsync()
    {
        var stop = new FakeStop();
        await Job(stop).BeginAsync(7, CancellationToken.None);
        stop.Effects.Clear();
        return stop;
    }

    [Fact]
    public async Task TheStop_ClosesTheOldPassword_AndStoresTheNewOneFirst()
    {
        var stop = await BegunAsync();

        await CloseAsync(stop);

        Assert.Equal(["store password", "set password"], stop.Effects);
        Assert.NotEqual(FakeStop.Old, stop.Password);
        Assert.Equal(stop.Password, stop.Entry!.Password);
        Assert.Equal(0, stop.OpenSessions);
    }

    [Fact]
    public async Task ASecondRun_ChangesNothing()
    {
        var stop = await BegunAsync();
        await CloseAsync(stop);
        var password = stop.Password;
        stop.Effects.Clear();

        await CloseAsync(stop);

        Assert.Empty(stop.Effects);
        Assert.Equal(password, stop.Password);
    }

    [Fact]
    public async Task TheEnd_SetsTheOldPasswordBack_ThenDeletesTheStoredOne()
    {
        var stop = await BegunAsync();
        await CloseAsync(stop);
        stop.Effects.Clear();

        await Job(stop).ReopenAsync(7, CancellationToken.None);

        Assert.Equal(["set password", "delete entry"], stop.Effects);
        Assert.Equal((FakeStop.Old, null), (stop.Password, stop.Entry));
        await Job(stop).ReopenAsync(7, CancellationToken.None); // once more: nothing to do
        Assert.Equal(2, stop.Effects.Count);
    }

    /// <summary>Killed before and after each effect of the stop. A later Job finishes it, or ends it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task KilledAtTheStop_NobodyIsLockedOut(int at)
    {
        var again = await KilledStopAsync(at);
        await CloseAsync(again);
        Assert.Equal(again.Password, again.Entry!.Password);
        Assert.NotEqual(FakeStop.Old, again.Password);

        var ended = await KilledStopAsync(at);
        await Job(ended).ReopenAsync(7, CancellationToken.None);
        Assert.Equal((FakeStop.Old, null), (ended.Password, ended.Entry));
    }

    private static async Task<FakeStop> KilledStopAsync(int at)
    {
        var stop = await BegunAsync();
        stop.KillAt = at;
        await Assert.ThrowsAsync<KilledException>(() => CloseAsync(stop));
        AssertSomebodyCanOpen(stop);
        stop.KillAt = -1;
        return stop;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task KilledAtTheEnd_TheNextJobFinishes(int at)
    {
        var stop = await BegunAsync();
        await CloseAsync(stop);
        stop.Effects.Clear();
        stop.KillAt = at;
        await Assert.ThrowsAsync<KilledException>(() => Job(stop).ReopenAsync(7, CancellationToken.None));
        AssertSomebodyCanOpen(stop);
        stop.KillAt = -1;

        await Job(stop).ReopenAsync(7, CancellationToken.None);

        Assert.Equal((FakeStop.Old, null), (stop.Password, stop.Entry));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task KilledWhenTheStopBegins_TheNextJobFinishes(int at)
    {
        var stop = new FakeStop { KillAt = at };
        await Assert.ThrowsAsync<KilledException>(() => Job(stop).BeginAsync(7, CancellationToken.None));
        stop.KillAt = -1;

        await Job(stop).BeginAsync(7, CancellationToken.None);

        Assert.Equal(new MoveEntry(7, null, 1), stop.Entry);
        Assert.Equal(FakeStop.Old, stop.Password);
    }

    /// <summary>The password that opens is always one that a later Job knows.</summary>
    private static void AssertSomebodyCanOpen(FakeStop stop)
    {
        Assert.Contains(stop.Password, new[] { FakeStop.Old, stop.Entry?.Password });
        Assert.Equal(0, stop.OpenSessions);
    }

    /// <summary>Called off while the Job of the stop runs, at each of its effects: the Job of the end waits for the lock.</summary>
    [Theory]
    [InlineData("store password")]
    [InlineData("set password")]
    public async Task CalledOffWhileItRuns_TheEndHasTheLastWord(string at)
    {
        var stop = await BegunAsync();
        Task? end = null;
        stop.Before = async effect =>
        {
            if (effect == at && end is null)
            {
                end = Job(stop).ReopenAsync(7, CancellationToken.None);
                await Task.Delay(20);
                Assert.False(end.IsCompleted);
            }
        };

        await CloseAsync(stop);
        await end!;

        Assert.Equal((FakeStop.Old, null), (stop.Password, stop.Entry));
        Assert.Equal(0, stop.OpenSessions);
    }

    /// <summary>The Job of the stop waits at the lock while the end does its work. Then it finds no entry, and may not make one.</summary>
    [Fact]
    public async Task ALateStop_FindsNoEntry_AndSetsNothing()
    {
        var stop = await BegunAsync();
        await CloseAsync(stop);
        Task? late = null;
        stop.Before = async effect =>
        {
            if (effect == "delete entry")
            {
                late = CloseAsync(stop);
                await Task.Delay(20);
                Assert.False(late.IsCompleted);
            }
        };

        await Job(stop).ReopenAsync(7, CancellationToken.None);

        await Assert.ThrowsAsync<MoveRefusedException>(() => late!);
        await Assert.ThrowsAsync<MoveRefusedException>(() => CloseAsync(stop));
        Assert.Equal((FakeStop.Old, null), (stop.Password, stop.Entry));
    }

    [Fact]
    public async Task AJobOfAnotherStop_TouchesNothing()
    {
        var stop = await BegunAsync();

        await Assert.ThrowsAsync<MoveRefusedException>(() => CloseAsync(stop, 6));
        await Assert.ThrowsAsync<MoveRefusedException>(() => CloseAsync(stop, 8));
        await Assert.ThrowsAsync<MoveRefusedException>(() => Job(stop).ReopenAsync(6, CancellationToken.None)); // a late end of an older stop
        await Assert.ThrowsAsync<MoveRefusedException>(() => Job(stop).BeginAsync(8, CancellationToken.None)); // the older stop has not ended

        Assert.Equal((FakeStop.Old, new MoveEntry(7, null, 1)), (stop.Password, stop.Entry));
        Assert.Empty(stop.Effects);
    }

    /// <summary>OpenBao came back older than the change (annex O): no Job can help, and none may look as if it had.</summary>
    [Fact]
    public async Task WhenNoKnownPasswordOpens_TheJobFails_AndDeletesNothing()
    {
        var stop = await BegunAsync();
        stop.Password = "in no copy";

        await Assert.ThrowsAsync<PostconditionException>(() => CloseAsync(stop));
        await Assert.ThrowsAsync<PostconditionException>(() => Job(stop).ReopenAsync(7, CancellationToken.None));
        Assert.NotNull(stop.Entry);
        stop.Entry = null;
        await Assert.ThrowsAsync<PostconditionException>(() => Job(stop).ReopenAsync(7, CancellationToken.None));
    }

    /// <summary>A server that lets everybody in must not pass for a closed login.</summary>
    [Fact]
    public async Task WhenTheOldPasswordStillOpens_TheStopFails()
    {
        var stop = await BegunAsync();
        var job = new StopPassword(stop, stop, FakeStop.Old) { Pause = TimeSpan.Zero, NewPassword = () => FakeStop.Old };

        await Assert.ThrowsAsync<PostconditionException>(() => job.CloseAsync(7, CancellationToken.None));
    }

    /// <summary>The server's log can show a statement, so the password goes there as a verifier. Made with Python for this salt.</summary>
    [Fact]
    public void TheVerifier_IsTheOneOfScramSha256() =>
        Assert.Equal("SCRAM-SHA-256$4096:AAECAwQFBgcICQoLDA0ODw==$zHCdol2044/ZyWzPLi7oxApCkamKw9Z+E4U/QApd/5Y=:dd5peBOitVnLNFu7VmwP+HiDaaw4OUCv396eVCWhYiE=",
            ScramVerifier.Of("pencil", [.. Enumerable.Range(0, 16).Select(i => (byte)i)]));

    [Fact]
    public void AnEntry_ShowsNoPassword() => Assert.DoesNotContain("hidden", new MoveEntry(7, "hidden", 2).ToString(), StringComparison.Ordinal);
}

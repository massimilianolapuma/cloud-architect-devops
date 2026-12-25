using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>
/// The Jobs of a move on stand-ins for database, OpenBao and Kubernetes, with real files in real folders. Every call to
/// something outside can be killed: the tests count the calls and stop the Job at each of them in turn.
/// </summary>
public sealed class MoveJobsTests : IClassFixture<KeyPairs>, IDisposable
{
    private const string Pair = "tenant-acme--move-5";
    private const string NoErasures = """{"since":"2026-01-01T00:00:00Z","lines":[]}""";
    private const string OneErasure = """{"since":"2026-01-01T00:00:00Z","lines":[{"at":"2026-02-01T00:00:00Z","table":"persons","column":"id","value":"9001"}]}""";
    private static readonly ListHeader Stop = new("acme", 4, 7);
    private static readonly ListHeader Rehearsal = new("acme", 4, null);
    private static readonly EncryptedColumn[] Declared = [new("public.orders", "secret")];

    private readonly KeyPairs _pairs;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("move");
    private readonly Calls _calls = new();
    private readonly FakeStop _stop = new() { Entry = new MoveEntry(7, null, 1) };
    private readonly FakeTransit _sourceBao = new() { Site = "source" };
    private readonly FakeTransit _targetBao = new() { Site = "target" };
    private readonly Source _source;
    private readonly Target _target;
    private int _folders;

    public MoveJobsTests(KeyPairs pairs)
    {
        _pairs = pairs;
        _source = new Source(FakeDatabase.Example(_sourceBao, "tenant-acme"), _stop, _calls);
        _target = new Target(_calls);
        MakePair();
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private void MakePair()
    {
        _targetBao.Keys[Pair] = new JsonObject { ["type"] = "rsa-4096", ["exportable"] = false, ["latest_version"] = 1,
            ["keys"] = new JsonObject { ["1"] = new JsonObject { ["public_key"] = _pairs.Right.ExportSubjectPublicKeyInfoPem() } } };
        _targetBao.Pairs[Pair] = wrapped => _pairs.Right.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
    }

    /// <summary>Throws at one call, counted over everything that a Job uses.</summary>
    private sealed class Calls
    {
        public int Count { get; private set; }
        public int KillAt { get; set; } = -1;

        public void Next()
        {
            if (Count++ == KillAt)
            {
                throw new KilledException();
            }
        }
    }

    private sealed class Cipher(IFieldCipher inner, Calls calls) : IFieldCipher
    {
        public Task<IReadOnlyList<byte[]>> OpenAsync(string key, IReadOnlyList<string> ciphertexts, CancellationToken ct)
        {
            calls.Next();
            return inner.OpenAsync(key, ciphertexts, ct);
        }

        public Task<IReadOnlyList<string>> CloseAsync(string key, IReadOnlyList<byte[]> plaintexts, CancellationToken ct)
        {
            calls.Next();
            return inner.CloseAsync(key, plaintexts, ct);
        }
    }

    /// <summary>What a dump holds. The stand-in writes a number, and the load finds the data by it.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FakeDatabase> Dumps = [];

    private sealed class Source(FakeDatabase data, FakeStop stop, Calls calls) : ITenantPods, ITenantData
    {
        public FakeDatabase Data => data;
        public int Pods { get; set; }
        public Func<int, int>? PodsAtCall { get; set; }
        private int _asked;

        public Task<int> LivingAsync(string ns, CancellationToken ct)
        {
            calls.Next();
            Assert.Equal("tenant-acme", ns);
            return Task.FromResult(PodsAtCall?.Invoke(_asked++) ?? Pods);
        }

        public Task<IListSource> OpenAsync(string password, CancellationToken ct)
        {
            calls.Next();
            Assert.Equal(stop.Password, password);
            return Task.FromResult<IListSource>(data);
        }

        public async Task DumpAsync(string password, string snapshot, Func<Stream, CancellationToken, Task> to, CancellationToken ct)
        {
            calls.Next();
            Assert.Equal((stop.Password, data.Snapshot), (password, snapshot));
            var id = Guid.NewGuid().ToString();
            Dumps[id] = data.Copy();
            await to(new MemoryStream(Encoding.UTF8.GetBytes(id + new string('x', 3_000_000))), ct); // three pieces
            calls.Next();
        }
    }

    /// <summary>The empty database of the arriving tenant, with its lock and its mark.</summary>
    private sealed class Target(Calls calls) : IArrivalDatabase, ITenantData, IFieldWriter
    {
        private readonly SemaphoreSlim _lock = new(1, 1);

        public FakeDatabase Data { get; private set; } = new();
        public bool Loading { get; set; }
        public List<string> Log { get; } = [];
        public string Tool { get; set; } = "17.12";
        public bool LockLost { get; set; }

        /// <summary>The tenant's own code, which runs while its dump is loaded.</summary>
        public Action<Target>? TenantCode { get; set; }

        public Task<string> ToolAsync(CancellationToken ct) => Task.FromResult(Tool);

        public async Task<IArrivalLock> LockAsync(string password, CancellationToken ct)
        {
            calls.Next();
            await _lock.WaitAsync(ct);
            return new Held(this, calls);
        }

        public async Task LoadAsync(string password, Func<Stream, CancellationToken, Task> dump, CancellationToken ct)
        {
            calls.Next();
            using var bytes = new MemoryStream();
            await dump(bytes, ct);
            Assert.Empty(Data.Tables);
            Data = Dumps[Encoding.UTF8.GetString(bytes.GetBuffer(), 0, 36)].Copy();
            Data.Settings.Add("database: timezone=Europe/Rome"); // set by hand: no dump carries it
            Data.Settings.RemoveAt(0);
            Log.Add("load");
            TenantCode?.Invoke(this);
            calls.Next();
        }

        public Task<IListSource> OpenAsync(string password, CancellationToken ct)
        {
            calls.Next();
            return Task.FromResult<IListSource>(Data);
        }

        public Task DumpAsync(string password, string snapshot, Func<Stream, CancellationToken, Task> to, CancellationToken ct) => throw new NotSupportedException();

        public async Task<IFieldWrite> BeginAsync(CancellationToken ct)
        {
            calls.Next();
            return new Write(await Data.BeginAsync(ct), calls);
        }

        private sealed class Held(Target target, Calls calls) : IArrivalLock
        {
            public Task<ArrivalState> StateAsync(CancellationToken ct)
            {
                calls.Next();
                return Task.FromResult(new ArrivalState(target.Data.Tables.Count > 0, target.Loading));
            }

            public Task MarkAsync(bool loading, CancellationToken ct) => Effect(loading ? "mark" : "unmark", () => target.Loading = loading);

            public Task EmptyAsync(CancellationToken ct) => Effect("empty", () => target.Data = new FakeDatabase());

            public Task EndOthersAsync(CancellationToken ct) => Effect("end others", () => { });

            public Task CheckHeldAsync(CancellationToken ct) => target.LockLost ? throw new PostconditionException("the lock of the load was lost") : Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                target._lock.Release();
                return ValueTask.CompletedTask;
            }

            private Task Effect(string name, Action act)
            {
                calls.Next();
                act();
                target.Log.Add(name);
                calls.Next();
                return Task.CompletedTask;
            }
        }

        private sealed class Write(IFieldWrite inner, Calls calls) : IFieldWrite
        {
            public IReadOnlyList<TableShape> Tables => inner.Tables;

            public Task<long> WriteAsync(TableShape table, ColumnShape column, IReadOnlyList<StoredField> fields, CancellationToken ct)
            {
                calls.Next();
                return inner.WriteAsync(table, column, fields, ct);
            }

            public async Task CommitAsync(CancellationToken ct)
            {
                calls.Next(); // before
                await inner.CommitAsync(ct);
                calls.Next(); // and after
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    // ---- the Jobs and their folders

    private string NewFolder(string? erasures = NoErasures)
    {
        var folder = _temp.CreateSubdirectory($"{_folders++}").FullName;
        if (erasures is not null)
        {
            File.WriteAllText(Path.Combine(folder, MoveFolder.OwnErasures), erasures);
        }
        return folder;
    }

    private MoveFolder Files(string folder) => new(folder, _temp.FullName) { Pause = TimeSpan.FromMilliseconds(5) };

    private TargetKey Key => new(Pair, KeyPairs.Text(_pairs.Right));

    private Task<SourceResult> RunOutAsync(string folder, ListHeader? header = null) =>
        new OutJob(new StopPassword(_stop, _stop, FakeStop.Old) { Pause = TimeSpan.Zero }, _source, _source, new Cipher(_sourceBao.Fields(), _calls), Files(folder))
        {
            Wait = TimeSpan.FromMilliseconds(30), Pause = TimeSpan.FromMilliseconds(1),
        }.RunAsync(new MoveTask(header ?? Stop, Declared), Key, CancellationToken.None);

    private Task<SourceResult> RehearseAsync(string folder, ListHeader? header = null) =>
        new RehearsalJob(_source, new Cipher(_sourceBao.Fields(), _calls), Files(folder)).RunAsync(new MoveTask(header ?? Rehearsal, Declared), FakeStop.Old, Key, CancellationToken.None);

    /// <summary>The way from hub to hub: the four files, and nothing else.</summary>
    private string Carry(string from, string? erasures = NoErasures)
    {
        var to = NewFolder(erasures);
        foreach (var name in new[] { MoveFolder.Lists, MoveFolder.Sealed, MoveFolder.Dump, MoveFolder.Result })
        {
            File.Copy(Path.Combine(from, name), Path.Combine(to, name));
        }
        return to;
    }

    private Task<Arrival> RunInAsync(string folder, string signedHash, ListHeader? header = null, CancellationToken ct = default) =>
        new InJob(new MovePair(_targetBao.Client(), "transit", Pair), new Cipher(_targetBao.Fields(), _calls), _target, _target, _target, Files(folder))
            .RunAsync(new MoveTask(header ?? Stop, Declared), "password of the target", signedHash, ct);

    private Task AcceptAsync(Report? report = null) =>
        Acceptance.RunAsync(_target, "password of the target", new MovePair(_targetBao.Client(), "transit", Pair), report ?? new Report(), CancellationToken.None);

    // ---- the source

    [Fact]
    public async Task Out_ThenIn_GiveEqualLists_UnderTheTargetsKey()
    {
        var folder = NewFolder();
        var result = await RunOutAsync(folder);
        var arrival = await RunInAsync(Carry(folder), result.Hash);

        Assert.True(arrival.Comparison.Equal);
        Assert.Equal(result.ListsSha256, arrival.Lists.Hash);
        Assert.Equal(["mark", "load", "mark"], _target.Log);
        Assert.True(_target.Loading); // until the acceptance
        Assert.NotEqual(FakeStop.Old, _stop.Password); // the login at the source stays closed after the Job
        Assert.Equal(0, _stop.OpenSessions);
        Assert.Equal(["encrypt/tenant-acme", "decrypt/tenant-acme"], _targetBao.Requests.Select(r => r.Path));
        Assert.Equal(result.ToString(), await File.ReadAllTextAsync(Path.Combine(folder, "result")));
    }

    /// <summary>What a person who carries the files can read: names and numbers, no data and no key.</summary>
    [Fact]
    public async Task TheFiles_ShowNoData()
    {
        var folder = NewFolder(OneErasure);
        await RunOutAsync(folder);

        foreach (var name in new[] { "lists", "sealed", "dump", "result" })
        {
            var text = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(Path.Combine(folder, name)));
            Assert.DoesNotContain("9001", text, StringComparison.Ordinal);
            Assert.DoesNotContain("xxxxxxxx", text, StringComparison.Ordinal); // the dump
            Assert.DoesNotContain("zwei", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Out_WithAPodOrASessionLeft_MakesNoResult()
    {
        var folder = NewFolder();
        _source.Pods = 1;
        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder));
        _source.Pods = 0;
        _stop.OpenSessions = 1; // of another role: this Job cannot end it
        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder));

        Assert.Empty(_sourceBao.Requests); // nothing was read
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    /// <summary>A Pod that came while the lists were made may have written; so may somebody with the old password.</summary>
    [Fact]
    public async Task Out_WhenSomethingOpenedMeanwhile_MakesNoResult()
    {
        var folder = NewFolder();
        _source.PodsAtCall = call => call == 0 ? 0 : 1;
        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder));
        _source.PodsAtCall = _ =>
        {
            _stop.Password = _sourceBao.Requests.Count < 2 ? _stop.Password : FakeStop.Old;
            return 0;
        };
        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder));

        Assert.NotEmpty(_sourceBao.Requests);
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    [Fact]
    public async Task Out_AfterACallOff_ChangesNothing()
    {
        _stop.Entry = null;

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunOutAsync(NewFolder()));

        Assert.Equal(FakeStop.Old, _stop.Password);
    }

    /// <summary>A tenant without erasures has a list without lines. No list at all means that nobody looked.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"since":"2026-01-01T00:00:00Z","lines":[{"value":"9001"}]}""")]
    public async Task Out_WithoutAReadableListOfErasures_MakesNoResult(string? erasures)
    {
        var folder = NewFolder(erasures);

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => RunOutAsync(folder));

        Assert.DoesNotContain("9001", e.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    [Fact]
    public async Task Out_KilledAtAnyCall_LeavesNoResult_AndIsFinishedByTheNextJob()
    {
        await RunOutAsync(NewFolder());
        var calls = _calls.Count;
        Assert.Equal(6, calls); // Pods, database, fields, dump twice, Pods

        for (var at = 0; at < calls; at++)
        {
            var folder = NewFolder();
            await RunOutAsync(folder); // the result of an earlier run is there
            await KillAsync(at, () => RunOutAsync(folder));
            Assert.False(File.Exists(Path.Combine(folder, "result")));
            Assert.Equal(0, _stop.OpenSessions);

            var result = await RunOutAsync(folder);
            Assert.True((await RunInAsync(Carry(folder), result.Hash)).Comparison.Equal);
        }
    }

    // ---- the target

    [Fact]
    public async Task In_KilledAtAnyCall_IsFinishedByTheNextJob()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        var before = _calls.Count;
        await RunInAsync(Carry(folder), hash);
        var calls = _calls.Count - before;
        Assert.True(calls > 12);

        for (var at = 0; at < calls; at++)
        {
            await KillAsync(at, () => RunInAsync(Carry(folder), hash));
            Assert.True(_target.Loading || _target.Data.Tables.Count == 0);

            Assert.True((await RunInAsync(Carry(folder), hash)).Comparison.Equal);
        }
    }

    /// <summary>Somebody's data, for all that this Job knows.</summary>
    [Fact]
    public async Task In_OverADatabaseWithObjectsAndNoMark_EmptiesNothing()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        await RunInAsync(Carry(folder), hash);
        _target.Loading = false;
        _target.Log.Clear();

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(folder), hash));

        Assert.Empty(_target.Log);
        Assert.NotEmpty(_target.Data.Tables);
        _target.Loading = true; // the control
        Assert.True((await RunInAsync(Carry(folder), hash)).Comparison.Equal);
        Assert.Equal(["mark", "empty", "load", "mark"], _target.Log);
    }

    /// <summary>
    /// After the acceptance the product writes here, and its role owns the database: it can set the mark itself. The pair
    /// is gone, so a Job that comes late, or that is made again, stops before it empties anything.
    /// </summary>
    [Fact]
    public async Task In_AfterTheAcceptance_EmptiesNothing_AlsoIfTheTenantSetTheMark()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        await RunInAsync(Carry(folder), hash);
        await AcceptAsync();
        _target.Log.Clear();
        _target.Loading = true;

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(folder), hash));

        Assert.Empty(_target.Log);
        Assert.NotEmpty(_target.Data.Tables);
    }

    [Fact]
    public async Task In_WithTheWrongPrivateHalf_EmptiesNothing()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        await RunInAsync(Carry(folder), hash);
        _target.Log.Clear();
        _targetBao.Pairs[Pair] = wrapped => _pairs.Wrong.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);

        await Assert.ThrowsAsync<HttpRequestException>(() => RunInAsync(Carry(folder), hash));

        Assert.Empty(_target.Log);
    }

    /// <summary>Each file is another one than the signed. The last lines are the control.</summary>
    [Fact]
    public async Task In_WithAnythingThatIsNotTheSigned_AsksNothingAndTouchesNothing()
    {
        var (folder, other) = (NewFolder(), NewFolder());
        var hash = (await RunOutAsync(folder)).Hash;
        _source.Data.Rows("public.orders")[0][1] = "forged";
        var forged = await RunOutAsync(other); // whole and fitting, but not signed

        await RefusedAsync(Carry(folder), forged.Hash);
        await RefusedAsync(Carry(folder), "");
        await RefusedAsync(Carry(folder), hash, Stop with { Stop = 8 });
        foreach (var name in new[] { MoveFolder.Result, MoveFolder.Lists, MoveFolder.Sealed, MoveFolder.Dump })
        {
            var mixed = Carry(folder);
            File.Copy(Path.Combine(other, name), Path.Combine(mixed, name), overwrite: true);
            await RefusedAsync(mixed, hash);
            var cut = Carry(folder);
            await File.WriteAllBytesAsync(Path.Combine(cut, name), (await File.ReadAllBytesAsync(Path.Combine(cut, name)))[..^1]);
            await RefusedAsync(cut, hash);
        }

        Assert.Empty(_targetBao.Requests);
        Assert.Empty(_target.Log);
        await RunInAsync(Carry(folder), hash);
        Assert.Equal(["mark", "load", "mark"], _target.Log);

        async Task RefusedAsync(string files, string signed, ListHeader? header = null) =>
            await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(files, signed, header));
    }

    [Fact]
    public async Task In_WithAnotherPgDump_TouchesNothing()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        _target.Tool = "17.13";

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(folder), hash));

        Assert.Empty(_target.Log);
    }

    [Fact]
    public async Task In_WithAChangedCharacter_SaysWhere_AndGivesNoResult()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        _target.TenantCode = t => t.Data.Rows("public.orders")[0][1] = "acmf";

        var arrival = await RunInAsync(Carry(folder), hash);

        Assert.Equal(["table public.orders: not equal"], arrival.Comparison.Differences);
        Assert.Contains("public.orders", Assert.Throws<PostconditionException>(() => JobSays.Of(hash, arrival)).Message, StringComparison.Ordinal);
    }

    /// <summary>The tenant's code runs in the load, under the role that owns the database.</summary>
    [Fact]
    public async Task In_WhenTheTenantsCodeTakesTheMarkAway_ItIsSetAgain()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        _target.TenantCode = t => t.Loading = false;

        Assert.True((await RunInAsync(Carry(folder), hash)).Comparison.Equal);

        Assert.True(_target.Loading);
    }

    [Fact]
    public async Task In_WhenTheTenantsCodeEndsTheSessionWithTheLock_Fails()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        _target.TenantCode = t => t.LockLost = true;

        await Assert.ThrowsAsync<PostconditionException>(() => RunInAsync(Carry(folder), hash));

        Assert.Empty(_targetBao.Requests); // noticed right after the load
    }

    /// <summary>The result is carried last, so the Job waits for it, and only then looks at the others.</summary>
    [Fact]
    public async Task In_WaitsForTheResult()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        var carried = Carry(folder);
        var result = Path.Combine(carried, "result");
        File.Move(result, result + ".later");

        var run = RunInAsync(carried, hash);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        File.Move(result + ".later", result);

        Assert.True((await run).Comparison.Equal);
    }

    [Fact]
    public async Task In_EndsOnlyWhenTheHubsListHasEveryErasureOfTheSource()
    {
        var folder = NewFolder(OneErasure);
        var hash = (await RunOutAsync(folder)).Hash;
        var carried = Carry(folder); // this hub's own list has no line

        var run = RunInAsync(carried, hash);
        while (!File.Exists(Path.Combine(carried, MoveFolder.SourceErasures)))
        {
            await Task.Delay(5);
        }
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        await File.WriteAllTextAsync(Path.Combine(carried, MoveFolder.OwnErasures), OneErasure[..60]); // half carried
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        await File.WriteAllTextAsync(Path.Combine(carried, MoveFolder.OwnErasures), OneErasure);

        Assert.True((await run).Comparison.Equal);
    }

    // ---- the rehearsal

    /// <summary>The tenant goes on working: its password is not touched and its Pods are not counted. At the target nothing stays.</summary>
    [Fact]
    public async Task ARehearsal_LeavesTheTenantAlone_AndTheCopyEmpty()
    {
        _source.Pods = 3;
        var folder = NewFolder(OneErasure);

        var result = await RehearseAsync(folder);
        var arrival = await RunInAsync(Carry(folder), result.Hash, Rehearsal); // no wait for erasures: nothing stays

        Assert.True(arrival.Comparison.Equal);
        Assert.Equal((FakeStop.Old, new MoveEntry(7, null, 1)), (_stop.Password, _stop.Entry));
        Assert.Equal(["mark", "load", "mark", "empty"], _target.Log);
        Assert.Empty(_target.Data.Tables);
        Assert.True(_target.Loading);
        Assert.Contains(" purpose=rehearsal ", result.ToString(), StringComparison.Ordinal);
        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(folder), result.Hash, Stop));
    }

    [Fact]
    public async Task AStopAfterARehearsal_LoadsIntoTheSameDatabase()
    {
        var (rehearsed, stopped) = (NewFolder(), NewFolder());
        var rehearsal = (await RehearseAsync(rehearsed)).Hash;
        await RunInAsync(Carry(rehearsed), rehearsal, Rehearsal);
        // A second one, killed at the target when it was loaded and not yet emptied.
        _target.TenantCode = _ => throw new KilledException();
        await Assert.ThrowsAsync<KilledException>(() => RunInAsync(Carry(rehearsed), rehearsal, Rehearsal));
        _target.TenantCode = null;
        Assert.NotEmpty(_target.Data.Tables);

        var stop = (await RunOutAsync(stopped)).Hash;
        Assert.True((await RunInAsync(Carry(stopped), stop)).Comparison.Equal);
    }

    [Fact]
    public async Task EachMode_RefusesTheHeaderOfTheOther()
    {
        await Assert.ThrowsAsync<MoveRefusedException>(() => RunOutAsync(NewFolder(), Rehearsal));
        await Assert.ThrowsAsync<MoveRefusedException>(() => RehearseAsync(NewFolder(), Stop));
    }

    // ---- the acceptance

    [Fact]
    public async Task TheAcceptance_DeletesThePair_EndsTheSessions_TakesTheMarkAway()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        await RunInAsync(Carry(folder), hash);
        _target.Log.Clear();

        await AcceptAsync();

        Assert.Equal(["end others", "unmark"], _target.Log);
        Assert.False(_targetBao.Keys.ContainsKey(Pair));
        Assert.False(_target.Loading);
        Assert.NotEmpty(_target.Data.Tables);
    }

    /// <summary>The provisioning Job runs again in every later state, when the product is alive: its sessions are not touched.</summary>
    [Fact]
    public async Task TheAcceptance_AgainLater_TouchesNothing()
    {
        await AcceptAsync();
        _target.Log.Clear();
        var report = new Report();

        await AcceptAsync(report);

        Assert.Empty(_target.Log);
        Assert.Empty(report.Changes);
    }

    [Fact]
    public async Task TheAcceptance_KilledAtAnyCall_IsFinishedByTheNextJob()
    {
        _target.Loading = true;
        await AcceptAsync();
        var calls = _calls.Count;
        for (var at = 0; at < calls; at++)
        {
            MakePair();
            (_target.Loading, var log) = (true, _target.Log);
            await KillAsync(at, () => AcceptAsync());
            log.Clear();

            await AcceptAsync();

            Assert.False(_target.Loading);
            Assert.False(_targetBao.Keys.ContainsKey(Pair));
        }
    }

    /// <summary>A load that is under way holds the lock. When the acceptance has it, the pair goes, and the next load cannot begin.</summary>
    [Fact]
    public async Task TheAcceptance_WaitsForALoadThatRuns()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        Task? accepted = null;
        _target.TenantCode = t =>
        {
            accepted = AcceptAsync();
            Thread.Sleep(30);
            Assert.False(accepted.IsCompleted);
            Assert.True(_targetBao.Keys.ContainsKey(Pair));
        };

        await RunInAsync(Carry(folder), hash);
        await accepted!;

        Assert.False(_target.Loading);
        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(folder), hash));
    }

    // ---- what the Jobs say

    [Fact]
    public async Task WhatAJobSays_HasTheNamesOfTheService_AndNothingOfAnotherMode()
    {
        var folder = NewFolder();
        var result = await RunOutAsync(folder);
        var arrival = await RunInAsync(Carry(folder), result.Hash);

        Assert.Equal($$"""{"line":"{{result}}"}""", JobSays.Of(result).ToText());
        Assert.Equal($$"""{"source":"sha256:{{result.Hash}}","lists":"sha256:{{result.ListsSha256}}","fieldsOpen":true,"erasuresAdded":true}""", JobSays.Of(result.Hash, arrival).ToText());
        Assert.Equal("""{"publicKey":"a"}""", new JobSays(PublicKey: "a").ToText());
        Assert.True(JobSays.Of(result).ToText().Length < 4096);
    }

    private async Task KillAsync(int at, Func<Task> run)
    {
        _calls.KillAt = _calls.Count + at;
        await Assert.ThrowsAsync<KilledException>(run);
        _calls.KillAt = -1;
    }
}

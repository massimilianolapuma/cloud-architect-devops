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
        public string? Comment { get; set; }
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
                return Task.FromResult(new ArrivalState(target.Data.Tables.Count > 0, target.Comment));
            }

            public Task MarkAsync(LoadMark? mark, CancellationToken ct) => Effect(mark is null ? "unmark" : "mark", () => target.Comment = mark?.ToString());

            public Task<IReadOnlyDictionary<string, long>> RowsAsync(CancellationToken ct)
            {
                calls.Next();
                return Task.FromResult<IReadOnlyDictionary<string, long>>(target.Data.Tables.ToDictionary(t => t.Shape.Name, t => (long)t.Rows.Count));
            }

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

    private readonly List<string> _said = [];

    private Task<SourceResult> RunOutAsync(string folder, ListHeader? header = null, int podsWaitMs = 0, int sayEveryMs = 60_000, int waitMs = 30) =>
        new OutJob(new StopPassword(_stop, _stop, FakeStop.Old) { Pause = TimeSpan.Zero }, _source, _source, new Cipher(_sourceBao.Fields(), _calls), Files(folder))
        {
            Wait = TimeSpan.FromMilliseconds(waitMs), Pause = TimeSpan.FromMilliseconds(1),
            PodsWait = TimeSpan.FromMilliseconds(podsWaitMs), PodsPause = TimeSpan.FromMilliseconds(1), SayEvery = TimeSpan.FromMilliseconds(sayEveryMs), Say = _said.Add,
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

    private static LoadMark Mark(string hash, ListHeader? header = null, long? number = null) =>
        new((header ?? Stop).IsRehearsal, number ?? (header ?? Stop).Stop ?? 5, hash); // a rehearsal, number 5, comes before stop 7

    private Task<Arrival> RunInAsync(string folder, string signedHash, ListHeader? header = null, long? number = null, CancellationToken ct = default) =>
        new InJob(new MovePair(_targetBao.Client(), "transit", Pair), new Cipher(_targetBao.Fields(), _calls), _target, _target, _target, Files(folder))
            .RunAsync(new MoveTask(header ?? Stop, Declared), "password of the target", Mark(signedHash, header, number), ct);

    /// <param name="files">The folder with the source's lists, if the Job can see it.</param>
    private Task AcceptAsync(string? hash, Report? report = null, string? files = null) =>
        Acceptance.RunAsync(_target, "password of the target", new MovePair(_targetBao.Client(), "transit", Pair), hash is null ? null : Mark(hash),
            async ct => files is null ? null : TenantLists.Checked(await Files(files).ListsAsync(ct), SourceResult.Checked(await Files(files).ResultAsync(ct), hash!, Stop)),
            report ?? new Report(), CancellationToken.None);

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
        Assert.Equal($"loading:stop:7:{result.Hash}", _target.Comment); // until the acceptance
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
        await Assert.ThrowsAsync<PodsLeftException>(() => RunOutAsync(folder));
        _source.Pods = 0;
        _stop.OpenSessions = 1; // of another role: this Job cannot end it
        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder));

        Assert.Empty(_sourceBao.Requests); // nothing was read
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    /// <summary>The product may finish what it does: its login is open for as long as one of its Pods is there.</summary>
    [Fact]
    public async Task Out_WaitsForThePods_BeforeItClosesTheLogin()
    {
        var seen = new List<(string, int)>();
        _source.PodsAtCall = call =>
        {
            seen.Add((_stop.Password, _stop.Effects.Count));
            return call < 3 ? 1 : 0;
        };

        await RunOutAsync(NewFolder(), podsWaitMs: 60_000);

        Assert.Equal(Enumerable.Repeat((FakeStop.Old, 0), 4), seen.Take(4)); // three times a Pod, then none
        Assert.Equal(6, seen.Count); // and as before the wait existed: once before the files, once after them
        Assert.All(seen.Skip(4), s => Assert.NotEqual(FakeStop.Old, s.Item1));
        Assert.NotEqual(FakeStop.Old, _stop.Password);
    }

    [Theory]
    [InlineData(0)] // without the argument it looks once
    [InlineData(40)]
    public async Task Out_WithAPodThatDoesNotEnd_NeverTouchesTheLogin(int waitMs)
    {
        var folder = NewFolder();
        var asked = 0;
        _source.PodsAtCall = _ => { asked++; return 2; };

        var e = await Assert.ThrowsAsync<PodsLeftException>(() => RunOutAsync(folder, podsWaitMs: waitMs));

        Assert.Equal("PodsLeftException: tenant acme still has 2 Pod(s)", JobSays.Refusing(e).Refused); // what the service shows
        Assert.Equal((FakeStop.Old, 0, 0), (_stop.Password, _stop.Effects.Count, _stop.LocksTaken));
        Assert.Equal(waitMs == 0, asked == 1);
        Assert.Empty(_sourceBao.Requests);
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    /// <summary>One wait: a Pod that is there again once the login is closed is no reason to wait, and no exit code of its own.</summary>
    [Fact]
    public async Task Out_WhenAPodComesBackAfterTheWait_EndsAtOnce_WithTheLoginClosed()
    {
        _source.PodsAtCall = call => call == 1 ? 0 : 1; // there, gone, there again

        var e = await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(NewFolder(), podsWaitMs: 60_000));

        Assert.Equal("tenant acme still has 1 Pod(s)", e.Message);
        Assert.NotEqual(FakeStop.Old, _stop.Password);
    }

    [Fact]
    public async Task Out_SaysAtOnce_AndAgainInTurn_ForHowManyPodsItWaits()
    {
        _source.PodsAtCall = call => call < 5 ? 3 : 0;
        await RunOutAsync(NewFolder(), podsWaitMs: 60_000);
        Assert.Equal(["waits for 3 Pod(s) of tenant acme to end"], _said);

        _said.Clear();
        _source.PodsAtCall = call => call < 12 ? 3 : 0; // the count goes on from the run before
        await RunOutAsync(NewFolder(), podsWaitMs: 60_000, sayEveryMs: 0);
        Assert.InRange(_said.Count, 2, 12);
    }

    /// <summary>A login that is still open would open the next session at once: no session is ended before all are closed (S13).</summary>
    [Fact]
    public async Task Out_WaitsUntilTheLoginsOfTheReleasesAreClosed_AndOnlyThenEndsSessions()
    {
        _stop.OpenAtLook = look => look < 3 ? ["tenant_acme__r_1_8"] : [];
        var folder = NewFolder();

        await RunOutAsync(folder, waitMs: 60_000);

        Assert.Equal(["look", "look", "look", "look", "end"], _stop.Asked.Take(5));
        Assert.Equal("look", _stop.Asked[^1]); // the last thing before the files are finished
        Assert.True(File.Exists(Path.Combine(folder, "result")));
    }

    [Fact]
    public async Task Out_WithALoginThatStaysOpen_NamesIt_AndMakesNoResult()
    {
        _stop.OpenAtLook = _ => ["tenant_acme__r_1_8", "tenant_acme__r_1_7"];
        var folder = NewFolder();

        var e = await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder));

        Assert.Contains("tenant_acme__r_1_8, tenant_acme__r_1_7", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("end", _stop.Asked);
        Assert.Empty(_sourceBao.Requests); // nothing was read
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    /// <summary>It may have written behind the files, so nobody waits until it is closed again.</summary>
    [Theory]
    [InlineData(1)] // seen before the sessions are asked for again
    [InlineData(2)] // opened while the last sessions ended
    public async Task Out_WhenALoginWasOpenedMeanwhile_FailsAtOnce(int at)
    {
        _stop.OpenAtLook = look => look == at ? ["tenant_acme__r_1_8"] : [];
        var folder = NewFolder();

        var e = await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(folder, waitMs: 60_000));

        Assert.Contains("tenant_acme__r_1_8", e.Message, StringComparison.Ordinal);
        Assert.Equal(at + 1, _stop.Asked.Count(a => a == "look"));
        Assert.NotEmpty(_sourceBao.Requests); // the files were made, and are not finished
        Assert.False(File.Exists(Path.Combine(folder, "result")));
    }

    [Fact]
    public async Task Out_AfterAKill_LooksAtTheLoginsAgain()
    {
        var folder = NewFolder();
        await KillAsync(4, () => RunOutAsync(folder)); // in the dump: the first look was good
        Assert.Equal(["look", "end"], _stop.Asked);
        _stop.Asked.Clear();

        await RunOutAsync(folder);

        Assert.Equal(["look", "end", "look", "end", "look"], _stop.Asked);
    }

    /// <summary>A Pod that came while the lists were made may have written; so may somebody with the old password.</summary>
    [Fact]
    public async Task Out_WhenSomethingOpenedMeanwhile_MakesNoResult()
    {
        var folder = NewFolder();
        _source.PodsAtCall = call => call < 2 ? 0 : 1; // the wait, and the look before the files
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

    /// <summary>A tenant without erasures has a list without lines.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"since":"2026-01-01T00:00:00Z","lines":[{"value":"9001"}]}""")]
    public async Task Out_WithoutAReadableListOfErasures_TouchesNothing(string erasures)
    {
        var folder = NewFolder(erasures);

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => RunOutAsync(folder));

        Assert.DoesNotContain("9001", e.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder, "result")));
        Assert.Equal(FakeStop.Old, _stop.Password);
    }

    /// <summary>Argo CD makes folder and Job together, and only then can a person put the list there. The tenant's login is open until then.</summary>
    [Fact]
    public async Task Out_WaitsForTheListOfErasures_BeforeItClosesTheLogin()
    {
        var folder = NewFolder(null);
        var run = RunOutAsync(folder);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.Equal((FakeStop.Old, 0), (_stop.Password, _stop.Effects.Count));

        // Whole or not at all, as move.sh puts it there: a half list is refused (seen in CI on 2026-12-27).
        var list = Path.Combine(folder, MoveFolder.OwnErasures);
        await File.WriteAllTextAsync(list + ".new", NoErasures);
        File.Move(list + ".new", list);

        await run;
        Assert.NotEqual(FakeStop.Old, _stop.Password);
    }

    [Fact]
    public async Task Out_KilledAtAnyCall_LeavesNoResult_AndIsFinishedByTheNextJob()
    {
        await RunOutAsync(NewFolder());
        var calls = _calls.Count;
        Assert.Equal(7, calls); // the wait for the Pods, Pods, database, fields, dump twice, Pods

        for (var at = 0; at < calls; at++)
        {
            var folder = NewFolder();
            await RunOutAsync(folder); // the result of an earlier run is there
            await KillAsync(at, () => RunOutAsync(folder));
            Assert.False(File.Exists(Path.Combine(folder, "result")));
            Assert.Equal(0, _stop.OpenSessions);

            var result = await RunOutAsync(folder);
            _target.Comment = _target.Comment is null ? null : Mark(result.Hash).ToString(); // each turn stands for a stop of its own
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
            Assert.True(_target.Comment is not null || _target.Data.Tables.Count == 0);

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
        _target.Comment = null;
        _target.Log.Clear();

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(folder), hash));

        Assert.Empty(_target.Log);
        Assert.NotEmpty(_target.Data.Tables);
        _target.Comment = Mark(hash).ToString(); // the control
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
        await AcceptAsync(hash);
        _target.Log.Clear();
        _target.Comment = Mark(hash).ToString();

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
        _target.TenantCode = t => t.Comment = null;

        Assert.True((await RunInAsync(Carry(folder), hash)).Comparison.Equal);

        Assert.Equal(Mark(hash).ToString(), _target.Comment);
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

    // ---- the erasures

    private Task<(string Sha256, int Lines)> RunErasuresAsync(string folder, string signedHash, CancellationToken ct = default) =>
        new ErasuresJob(Files(folder)) { Pause = TimeSpan.FromMilliseconds(5) }.RunAsync(signedHash, ct);

    /// <summary>No person is waited for while the lock is held. The erasures are the last thing that is written, and only of a right load.</summary>
    [Fact]
    public async Task In_WritesTheErasuresOut_AndEnds()
    {
        var folder = NewFolder(OneErasure);
        var hash = (await RunOutAsync(folder)).Hash;
        var (carried, spoilt) = (Carry(folder), Carry(folder)); // this hub's own list has no line

        _target.TenantCode = t => t.Data.Rows("public.log").RemoveAt(0);
        Assert.Null((await RunInAsync(spoilt, hash)).Erasures);
        Assert.False(File.Exists(Path.Combine(spoilt, MoveFolder.FromSource)));
        _target.TenantCode = null;
        var arrival = await RunInAsync(carried, hash);

        Assert.True(arrival.Comparison.Equal);
        var file = Path.Combine(carried, MoveFolder.FromSource);
        Assert.Contains("9001", await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        Assert.Equal(SourceErasures.Sha256(await File.ReadAllBytesAsync(file)), arrival.Erasures);
        Assert.Equal(arrival.Erasures, (await RunInAsync(carried, hash)).Erasures); // the same bytes again
    }

    [Fact]
    public async Task Erasures_EndsOnlyWhenThisHubsListHasEveryLine_AndSaysWhatItCompared()
    {
        var folder = NewFolder(OneErasure);
        var hash = (await RunOutAsync(folder)).Hash;
        var carried = Carry(folder);
        var own = Path.Combine(carried, MoveFolder.OwnErasures);

        var run = RunErasuresAsync(carried, hash); // before `in` has ended
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        var arrival = await RunInAsync(carried, hash);
        await Task.Delay(50);
        Assert.False(run.IsCompleted); // the list from before
        await File.WriteAllTextAsync(own, OneErasure[..60]); // half carried
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        await File.WriteAllTextAsync(own, OneErasure.Replace("\"lines\":[", "\"lines\":[{\"at\":\"2026-03-01T00:00:00Z\",\"table\":\"t\",\"column\":\"c\",\"value\":\"of this hub\"},", StringComparison.Ordinal));

        Assert.Equal((arrival.Erasures!, 1), await run);
        Assert.Equal((arrival.Erasures!, 1), await RunErasuresAsync(carried, hash)); // and again at any time
    }

    /// <summary>Whoever carries the files can write there. A line that was taken out changes the hash, and the service sees it.</summary>
    [Fact]
    public async Task Erasures_OfAChangedFile_SaysAnotherHashThanIn()
    {
        var folder = NewFolder(OneErasure);
        var hash = (await RunOutAsync(folder)).Hash;
        var carried = Carry(folder);
        var arrival = await RunInAsync(carried, hash);
        var file = Path.Combine(carried, MoveFolder.FromSource);
        var text = await File.ReadAllTextAsync(file);

        await File.WriteAllTextAsync(file, text[..text.IndexOf("{\"at\"", StringComparison.Ordinal)] + "]}}");
        Assert.NotEqual(arrival.Erasures, (await RunErasuresAsync(carried, hash)).Sha256);
        await Assert.ThrowsAsync<MoveRefusedException>(() => RunErasuresAsync(carried, A)); // of another result
        await File.WriteAllTextAsync(file, "{\"9001\"");
        Assert.DoesNotContain("9001", (await Assert.ThrowsAsync<MoveRefusedException>(() => RunErasuresAsync(carried, hash))).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Erasures_WithoutALine_AsksForNothingMore()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        var carried = Carry(folder);
        await RunInAsync(carried, hash);

        Assert.Equal(0, (await RunErasuresAsync(carried, hash)).Lines);
    }

    [Fact]
    public async Task Carry_WaitsUntilItIsToldToEnd_OrItsTimeIsUp()
    {
        using var stop = new CancellationTokenSource();
        var carry = MoveProgram.CarryAsync(TimeSpan.FromDays(7), stop.Token);
        await Task.Delay(20);
        Assert.False(carry.IsCompleted);
        await stop.CancelAsync();
        await carry;
        await MoveProgram.CarryAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);
    }

    // ---- the rehearsal

    /// <summary>The tenant goes on working: its password is not touched and its Pods are not counted. At the target nothing stays.</summary>
    [Fact]
    public async Task ARehearsal_LeavesTheTenantAlone_AndTheCopyEmpty()
    {
        _source.Pods = 3;
        var folder = NewFolder(OneErasure);

        var result = await RehearseAsync(folder);
        var arrival = await RunInAsync(Carry(folder), result.Hash, Rehearsal);
        Assert.Null(arrival.Erasures); // nothing stays, so nobody is brought back

        Assert.True(arrival.Comparison.Equal);
        Assert.Equal((FakeStop.Old, new MoveEntry(7, null, 1)), (_stop.Password, _stop.Entry));
        Assert.Equal(["mark", "load", "mark", "empty"], _target.Log);
        Assert.Empty(_target.Data.Tables);
        Assert.Equal($"loading:rehearsal:5:{result.Hash}", _target.Comment);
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

    /// <summary>
    /// A rehearsal's Job that is made again after the stop was loaded. It would empty the tenant's data, and the
    /// acceptance after it trusted a result that was true before: the tenant would open empty.
    /// </summary>
    [Theory]
    [InlineData(5L)] // older, as the service numbers them
    [InlineData(9L)] // and whatever its number is
    public async Task ALateRehearsal_TouchesNoLoadOfAStop_AndTheAcceptanceOpensWhatWasLoaded(long number)
    {
        var (rehearsed, stopped) = (NewFolder(), NewFolder());
        var rehearsal = (await RehearseAsync(rehearsed)).Hash;
        await RunInAsync(Carry(rehearsed), rehearsal, Rehearsal);
        var stop = (await RunOutAsync(stopped)).Hash;
        await RunInAsync(Carry(stopped), stop);
        _target.Log.Clear();

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(Carry(rehearsed), rehearsal, Rehearsal, number));

        Assert.Empty(_target.Log);
        await AcceptAsync(stop, files: Carry(stopped));
        Assert.Equal(3, _target.Data.Rows("public.orders").Count);
        Assert.Null(_target.Comment);
    }

    /// <summary>The same, if the rehearsal had emptied it: the acceptance looks itself, and does not open.</summary>
    [Fact]
    public async Task WhatARehearsalLeft_IsNeverAccepted()
    {
        var (rehearsed, stopped) = (NewFolder(), NewFolder());
        var rehearsal = (await RehearseAsync(rehearsed)).Hash;
        var stop = (await RunOutAsync(stopped)).Hash;
        await RunInAsync(Carry(rehearsed), rehearsal, Rehearsal);

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => AcceptAsync(stop));

        Assert.Contains("rehearsal 5", e.Message, StringComparison.Ordinal);
        AssertStillClosed();
        _target.Comment = Mark(stop).ToString(); // the right mark, and still nothing in it
        await Assert.ThrowsAsync<MoveRefusedException>(() => AcceptAsync(stop));
        AssertStillClosed();
    }

    private void AssertStillClosed()
    {
        Assert.True(_targetBao.Keys.ContainsKey(Pair));
        Assert.NotNull(_target.Comment);
        Assert.DoesNotContain("end others", _target.Log);
        Assert.DoesNotContain("unmark", _target.Log);
    }

    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);

    [Theory]
    [InlineData(false, 7, null, false, true)] // empty, no mark
    [InlineData(false, 7, null, true, false)] // somebody's data
    [InlineData(false, 7, "stop:7:a", true, true)] // the same load again
    [InlineData(false, 7, "stop:6:b", true, true)] // an older stop, called off
    [InlineData(false, 7, "stop:8:b", true, false)]
    [InlineData(false, 7, "stop:8:b", false, false)] // also if its load was killed
    [InlineData(false, 7, "stop:7:b", true, false)] // one number, two results
    [InlineData(false, 7, "rehearsal:5:b", true, true)]
    [InlineData(false, 7, "rehearsal:8:b", true, false)]
    [InlineData(true, 7, "rehearsal:7:a", true, true)]
    [InlineData(true, 7, "rehearsal:5:b", true, true)]
    [InlineData(true, 7, "rehearsal:8:b", true, false)]
    [InlineData(true, 7, "stop:6:b", true, false)]
    [InlineData(true, 7, "stop:6:b", false, false)]
    [InlineData(false, 7, "stop:07:a", true, false)] // unreadable
    [InlineData(false, 7, "", false, false)]
    [InlineData(false, 7, "stop:99999999999999999999:a", true, false)]
    public void WhatALoadMayReplace(bool rehearsal, long number, string? there, bool objects, bool allowed)
    {
        var comment = there is null ? null : $"loading:{there}"[..^(there.Length > 0 ? 1 : 0)] + (there.EndsWith('a') ? A : there.EndsWith('b') ? B : "");

        Assert.Equal(allowed, new LoadMark(rehearsal, number, A).WhyNotOver(new ArrivalState(objects, comment)) is null);
    }

    [Fact]
    public void ACommentOfSomebodyElse_IsNotOverwritten()
    {
        Assert.NotNull(Mark(A).WhyNotOver(new ArrivalState(false, "the shop's database")));
        Assert.Null(LoadMark.Read("loading"));
        Assert.Null(LoadMark.Read(Mark(A) + "\n"));
        Assert.Equal(Mark(A), LoadMark.Read(Mark(A).ToString()));
    }

    // ---- the acceptance

    private async Task<(string Hash, string Folder)> LoadedAsync()
    {
        var folder = NewFolder();
        var hash = (await RunOutAsync(folder)).Hash;
        await RunInAsync(Carry(folder), hash);
        _target.Log.Clear();
        return (hash, folder);
    }

    [Fact]
    public async Task TheAcceptance_DeletesThePair_EndsTheSessions_TakesTheMarkAway()
    {
        var (hash, folder) = await LoadedAsync();
        var report = new Report();

        await AcceptAsync(hash, report, folder);

        Assert.Equal(["end others", "unmark"], _target.Log);
        Assert.False(_targetBao.Keys.ContainsKey(Pair));
        Assert.Null(_target.Comment);
        Assert.NotEmpty(_target.Data.Tables);
        Assert.Contains("2 tables with 5 rows, as in the signed lists", report.Verified);
    }

    /// <summary>Each state that is not the end of a load, with its own reason. The pair goes before the mark.</summary>
    [Theory]
    [InlineData(true, "none", "pair is there, and the database has no mark")]
    [InlineData(true, "unreadable", "pair is there, and the comment")]
    [InlineData(true, "another stop", "pair is there, and the database has the mark of stop 7")]
    [InlineData(true, "a rehearsal", "pair is there, and the database has the mark of rehearsal 7")]
    [InlineData(true, "not told", "pair is there, the load is open, and this Job was not told")]
    [InlineData(false, "unreadable", "pair is gone, and the comment")]
    [InlineData(false, "another stop", "pair is gone, and the database has the mark of stop 7")]
    [InlineData(false, "a rehearsal", "pair is gone, and the database has the mark of rehearsal 7")]
    [InlineData(false, "not told", "pair is gone, the load is open, and this Job was not told")]
    public async Task TheAcceptance_OfWhatIsNotTheAcceptedLoad_ChangesNothing_AndSaysWhy(bool pair, string mark, string why)
    {
        var (hash, _) = await LoadedAsync();
        var comment = mark switch
        {
            "none" => null,
            "unreadable" => "loading",
            "another stop" => "loading:stop:7:" + A,
            "a rehearsal" => "loading:rehearsal:7:" + hash,
            _ => _target.Comment,
        };
        _target.Comment = comment;
        if (!pair)
        {
            _targetBao.Keys.Clear();
        }

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => AcceptAsync(mark == "not told" ? null : hash));

        Assert.Contains(why, e.Message, StringComparison.Ordinal);
        Assert.Empty(_target.Log);
        Assert.Equal((pair, comment), (_targetBao.Keys.ContainsKey(Pair), _target.Comment));
    }

    /// <summary>What a Job leaves that was killed after the pair went. Whether the pair is gone is only what OpenBao says, so the data are looked at again.</summary>
    [Fact]
    public async Task TheAcceptedMarkWithoutThePair_IsFinished_IfTheDataAreThere()
    {
        var (hash, folder) = await LoadedAsync();
        _targetBao.Keys.Clear();
        var row = _target.Data.Rows("public.log")[0];
        _target.Data.Rows("public.log").RemoveAt(0);
        await Assert.ThrowsAsync<MoveRefusedException>(() => AcceptAsync(hash, files: folder));
        Assert.Empty(_target.Log);

        _target.Data.Rows("public.log").Add(row);
        await AcceptAsync(hash, files: folder);

        Assert.Null(_target.Comment);
    }

    [Theory]
    [InlineData("a row gone")]
    [InlineData("a table gone")]
    [InlineData("a table more")]
    public async Task TheAcceptance_CountsAgain(string change)
    {
        var (hash, folder) = await LoadedAsync();
        switch (change)
        {
            case "a row gone": _target.Data.Rows("public.log").RemoveAt(0); break;
            case "a table gone": _target.Data.Tables.RemoveAt(1); break;
            default: _target.Data.Tables.Add(new(new TableShape("public.more", [], []), [])); break;
        }

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => AcceptAsync(hash, files: folder));

        Assert.Contains(change == "a table more" ? "public.more" : "public.log", e.Message, StringComparison.Ordinal);
        AssertStillClosed();
        var report = new Report(); // without the files it can only say what it did not look at
        await AcceptAsync(hash, report);
        Assert.Contains(report.Verified, v => v.Contains("NOT compared", StringComparison.Ordinal));
    }

    /// <summary>
    /// The provisioning Job runs again in every later state, when the product is alive: its sessions are not touched, and
    /// a comment of the tenant's own stays.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("our shop")]
    public async Task TheAcceptance_AgainLater_TouchesNothing(string? comment)
    {
        var (hash, _) = await LoadedAsync();
        await AcceptAsync(hash);
        _target.Log.Clear();
        _target.Comment = comment;
        _target.Data.Rows("public.orders").Clear(); // the product works
        var report = new Report();

        await AcceptAsync(hash, report);
        await AcceptAsync(null, report);

        Assert.Empty(_target.Log);
        Assert.Empty(report.Changes);
        Assert.Equal(comment, _target.Comment);
    }

    /// <summary>The living tenant writes a mark into its own database: nothing is emptied, and only its own next Job is held up.</summary>
    [Fact]
    public async Task AMarkThatTheLivingTenantWrote_IsRefused_AndNothingIsChanged()
    {
        var (hash, _) = await LoadedAsync();
        await AcceptAsync(hash);
        _target.Log.Clear();
        _target.Comment = Mark(A).ToString();

        await Assert.ThrowsAsync<MoveRefusedException>(() => AcceptAsync(hash));

        Assert.Empty(_target.Log);
        Assert.NotEmpty(_target.Data.Tables);
    }

    [Fact]
    public async Task TheAcceptance_KilledAtAnyCall_IsFinishedByTheNextJob()
    {
        var (hash, folder) = await LoadedAsync();
        var before = _calls.Count;
        await AcceptAsync(hash, files: folder);
        var calls = _calls.Count - before;
        Assert.Equal(8, calls); // lock, state, rows, end twice, unmark twice, state
        for (var at = 0; at < calls; at++)
        {
            MakePair();
            _target.Comment = Mark(hash).ToString();
            await KillAsync(at, () => AcceptAsync(hash, files: folder));

            await AcceptAsync(hash, files: folder);

            Assert.Null(_target.Comment);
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
            accepted = AcceptAsync(hash);
            Thread.Sleep(30);
            Assert.False(accepted.IsCompleted);
            Assert.True(_targetBao.Keys.ContainsKey(Pair));
        };

        await RunInAsync(Carry(folder), hash);
        await accepted!;

        Assert.Null(_target.Comment);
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
        Assert.Equal($$"""{"source":"sha256:{{result.Hash}}","lists":"sha256:{{result.ListsSha256}}","fieldsOpen":true,"erasures":"sha256:{{arrival.Erasures}}"}""", JobSays.Of(result.Hash, arrival).ToText());
        Assert.Equal($$"""{"source":"sha256:{{A}}","erasures":"sha256:{{B}}","erasuresAdded":true}""", JobSays.Of(A, B).ToText());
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

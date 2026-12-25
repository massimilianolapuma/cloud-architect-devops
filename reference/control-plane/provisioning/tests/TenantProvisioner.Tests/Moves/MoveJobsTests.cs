using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>
/// The three modes of the Job of a move, on fakes. Every call to something outside can be killed: the test counts the
/// calls and stops the Job at each of them in turn.
/// </summary>
public class MoveJobsTests(KeyPairs pairs) : IClassFixture<KeyPairs>
{
    private const string Pair = "tenant-acme--move-5";
    private static readonly ListHeader Stop = new("acme", 4, 7);
    private static readonly ListHeader Rehearsal = new("acme", 4, null);
    private static readonly EncryptedColumn[] Declared = [new("public.orders", "secret")];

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

    /// <summary>A tenant's database at one side, with its Pods and its login.</summary>
    private sealed class Side(FakeDatabase data, FakeStop stop, Calls calls) : ITenantPods, ITenantData, IFieldWriter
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

        public async Task<string> DumpAsync(string password, Func<IListSource, Task> beside, CancellationToken ct)
        {
            calls.Next();
            await beside(data);
            return "dump";
        }

        public async Task<IFieldWrite> BeginAsync(CancellationToken ct)
        {
            calls.Next();
            return new Write(await data.BeginAsync(ct), calls);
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

    private readonly Calls _calls = new();
    private readonly FakeStop _stop = new() { Entry = new MoveEntry(7, null, 1) };
    private readonly FakeTransit _sourceBao = new() { Site = "source" };
    private readonly FakeTransit _targetBao = new() { Site = "target" };

    private TargetKey Target => new(Pair, pairs.Right.ExportSubjectPublicKeyInfoPem());

    private Side Source() => new(FakeDatabase.Example(_sourceBao, "tenant-acme"), _stop, _calls);

    private Side CopyOf(Side source) => new(source.Data.Copy(), _stop, _calls);

    private Task<SourceOutput> RunOutAsync(Side side, Stream file, ListHeader? header = null) =>
        new OutJob(new StopPassword(_stop, _stop, FakeStop.Old) { Pause = TimeSpan.Zero }, side, side, new Cipher(_sourceBao.Fields(), _calls))
        {
            Wait = TimeSpan.FromMilliseconds(30), Pause = TimeSpan.FromMilliseconds(1),
        }.RunAsync(new MoveTask(header ?? Stop, Declared), Target, file, CancellationToken.None);

    private Task<Arrival> RunInAsync(Side side, FromSource from, ListHeader? header = null)
    {
        _targetBao.Keys[Pair] = new JsonObject { ["type"] = "rsa-4096", ["exportable"] = false, ["latest_version"] = 1,
            ["keys"] = new JsonObject { ["1"] = new JsonObject { ["public_key"] = pairs.Right.ExportSubjectPublicKeyInfoPem() } } };
        _targetBao.Pairs[Pair] = wrapped => pairs.Right.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
        return new InJob(new MovePair(_targetBao.Client(), "transit", Pair), new Cipher(_targetBao.Fields(), _calls), side, side)
            .RunAsync(new MoveTask(header ?? Stop, Declared), _stop.Password, from, CancellationToken.None);
    }

    /// <summary>What the target gets, with the hash that the source's service signed.</summary>
    private static FromSource Signed(SourceOutput output, MemoryStream file) =>
        new(output.Result.Hash, output.Result.ToString(), output.Lists.ToText(), new MemoryStream(file.ToArray()));

    [Fact]
    public async Task Out_ThenIn_GiveEqualLists_ThatServeADeparture()
    {
        var (source, file) = (Source(), new MemoryStream());

        var output = await RunOutAsync(source, file);
        var arrival = await RunInAsync(CopyOf(source), Signed(output, file));

        Assert.True(arrival.Comparison.Equal);
        Assert.Equal(output.Result.ListsSha256, arrival.Lists.Hash);
        Assert.Equal(output.Result.Hash, SourceResult.HashForDeparture(output.Result.ToString(), "acme", 4, 7));
        Assert.NotEqual(FakeStop.Old, _stop.Password); // the login stays closed after the Job
        Assert.Equal(0, _stop.OpenSessions);
    }

    [Fact]
    public async Task Out_WithAPodLeft_MakesNoList()
    {
        var side = Source();
        side.Pods = 1;

        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(side, new MemoryStream()));

        Assert.Empty(_sourceBao.Requests); // nothing was read
        Assert.Equal(0, _stop.OpenSessions);
    }

    [Fact]
    public async Task Out_WithASessionLeft_MakesNoList()
    {
        _stop.OpenSessions = 1; // of another role: this Job cannot end it

        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(Source(), new MemoryStream()));

        Assert.Empty(_sourceBao.Requests);
    }

    /// <summary>A Pod that came while the lists were made may have written.</summary>
    [Fact]
    public async Task Out_WithAPodThatCameMeanwhile_Fails()
    {
        var side = Source();
        side.PodsAtCall = call => call == 0 ? 0 : 1;

        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(side, new MemoryStream()));

        Assert.NotEmpty(_sourceBao.Requests);
    }

    /// <summary>Somebody, the database operator for one, set the old password back while the lists were made.</summary>
    [Fact]
    public async Task Out_WhenTheOldPasswordOpensAgain_Fails()
    {
        var side = Source();
        side.PodsAtCall = call =>
        {
            _stop.Password = call == 0 ? _stop.Password : FakeStop.Old;
            return 0;
        };

        await Assert.ThrowsAsync<PostconditionException>(() => RunOutAsync(side, new MemoryStream()));
    }

    [Fact]
    public async Task Out_AfterACallOff_MakesNoList()
    {
        _stop.Entry = null;

        await Assert.ThrowsAsync<MoveRefusedException>(() => RunOutAsync(Source(), new MemoryStream()));

        Assert.Equal(FakeStop.Old, _stop.Password);
    }

    [Fact]
    public async Task Out_KilledAtAnyCall_IsFinishedByTheNextJob()
    {
        var calls = await CallsOfAsync(() => RunOutAsync(Source(), new MemoryStream()));
        Assert.Equal(4, calls); // Pods, database, fields, Pods

        for (var at = 0; at < calls; at++)
        {
            var (side, left, file) = (Source(), new MemoryStream(), new MemoryStream());
            await KillAsync(at, () => RunOutAsync(side, left));
            Assert.Equal(0, _stop.OpenSessions);

            var output = await RunOutAsync(side, file);

            Assert.True((await RunInAsync(CopyOf(side), Signed(output, file))).Comparison.Equal);
            // What the killed Job left does not pass for the file of this result.
            await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(CopyOf(side), Signed(output, left)));
        }
    }

    [Fact]
    public async Task In_KilledAtAnyCall_IsFinishedByTheNextJob()
    {
        var (source, file) = (Source(), new MemoryStream());
        var output = await RunOutAsync(source, file);
        var calls = await CallsOfAsync(() => RunInAsync(CopyOf(source), Signed(output, file)));
        Assert.Equal(7, calls); // begin, encrypt, write, commit twice, database, decrypt

        for (var at = 0; at < calls; at++)
        {
            var side = CopyOf(source);
            await KillAsync(at, () => RunInAsync(side, Signed(output, file)));

            Assert.True((await RunInAsync(side, Signed(output, file))).Comparison.Equal);
        }
    }

    [Fact]
    public async Task In_WithAChangedCharacter_SaysWhere()
    {
        var (source, file) = (Source(), new MemoryStream());
        var output = await RunOutAsync(source, file);
        var copy = CopyOf(source);
        copy.Data.Rows("public.orders")[0][1] = "acmf";

        var arrival = await RunInAsync(copy, Signed(output, file));

        Assert.Equal(["table public.orders: not equal"], arrival.Comparison.Differences);
    }

    /// <summary>Each thing that came is another one than the signed. The last line is the control.</summary>
    [Fact]
    public async Task In_WithAnythingThatIsNotTheSigned_AsksNothingAndWritesNothing()
    {
        var (source, file, otherFile) = (Source(), new MemoryStream(), new MemoryStream());
        var output = await RunOutAsync(source, file);
        source.Data.Rows("public.orders")[0][1] = "forged";
        var other = await RunOutAsync(source, otherFile); // whole and fitting, but not signed
        var good = Signed(output, file);
        var copy = CopyOf(source);

        await RefusedAsync(good with { SignedHash = other.Result.Hash });
        await RefusedAsync(good with { SignedHash = "" });
        await RefusedAsync(good with { Result = other.Result.ToString() });
        await RefusedAsync(good with { Lists = other.Lists.ToText() });
        await RefusedAsync(good with { Lists = "" });
        await RefusedAsync(good with { SealedFile = new MemoryStream(otherFile.ToArray()) });
        await RefusedAsync(good, Stop with { Stop = 8 });

        Assert.Empty(_targetBao.Requests);
        Assert.Equal(0, copy.Data.Writes);
        await RunInAsync(copy, Signed(output, file));
        Assert.Equal(1, copy.Data.Writes);

        async Task RefusedAsync(FromSource from, ListHeader? header = null) =>
            await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(copy, from, header));
    }

    /// <summary>The tenant goes on working: its password is not touched and its Pods are not counted.</summary>
    [Fact]
    public async Task ARehearsal_LeavesTheTenantAlone_AndItsResultServesNoDeparture()
    {
        var (source, file) = (Source(), new MemoryStream());
        source.Pods = 3;

        var (output, dump) = await new RehearsalJob(source, new Cipher(_sourceBao.Fields(), _calls))
            .RunAsync(new MoveTask(Rehearsal, Declared), FakeStop.Old, Target, file, CancellationToken.None);
        var arrival = await RunInAsync(CopyOf(source), Signed(output, file), Rehearsal);

        Assert.True(arrival.Comparison.Equal);
        Assert.Equal("dump", dump);
        Assert.Equal((FakeStop.Old, new MoveEntry(7, null, 1)), (_stop.Password, _stop.Entry));
        Assert.All(_targetBao.Requests, r => Assert.EndsWith("/tenant-acme--rehearsal", r.Path, StringComparison.Ordinal)); // never the tenant's own key
        Assert.Throws<MoveRefusedException>(() => SourceResult.HashForDeparture(output.Result.ToString(), "acme", 4, 7));
        await Assert.ThrowsAsync<MoveRefusedException>(() => RunInAsync(CopyOf(source), Signed(output, file), Stop));
    }

    [Fact]
    public async Task EachMode_RefusesTheHeaderOfTheOther()
    {
        await Assert.ThrowsAsync<MoveRefusedException>(() => RunOutAsync(Source(), new MemoryStream(), Rehearsal));
        await Assert.ThrowsAsync<MoveRefusedException>(() => new RehearsalJob(Source(), _sourceBao.Fields())
            .RunAsync(new MoveTask(Stop, Declared), FakeStop.Old, Target, new MemoryStream(), CancellationToken.None));
    }

    private async Task<int> CallsOfAsync(Func<Task> run)
    {
        var before = _calls.Count;
        await run();
        return _calls.Count - before;
    }

    private async Task KillAsync(int at, Func<Task> run)
    {
        _calls.KillAt = _calls.Count + at;
        await Assert.ThrowsAsync<KilledException>(run);
        _calls.KillAt = -1;
    }
}

using System.Security.Cryptography;
using System.Text;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>Two key pairs of a target, made once for all tests: 4096 bits take a moment. The private halves stay in memory.</summary>
public sealed class KeyPairs : IDisposable
{
    public RSA Right { get; } = RSA.Create(4096);
    public RSA Wrong { get; } = RSA.Create(4096);

    /// <summary>As the records and the tenant file have it.</summary>
    public static string Text(RSA key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    public void Dispose()
    {
        Right.Dispose();
        Wrong.Dispose();
    }
}

/// <summary>
/// The encrypted fields between two Jobs that never meet (design of the provider migration, "Keys"): opened at the
/// source, sealed for the target's key pair, encrypted again there, and read back.
/// </summary>
public class SealedFieldsTests(KeyPairs pairs) : IClassFixture<KeyPairs>
{
    private const string Pair = "tenant-acme--move-5";
    private static readonly byte[] Gone = [.. "{}"u8]; // not looked at here
    private static readonly EncryptedColumn[] Declared = [new("public.orders", "secret")];
    private static readonly ListHeader Stop = new("acme", 4, 7);
    private readonly FakeTransit _source = new() { Site = "source" };
    private readonly FakeTransit _target = new() { Site = "target" };

    /// <summary>The target's OpenBao, with the private half of a pair. It opens as OpenBao does: OAEP with SHA-256.</summary>
    private MovePair TargetPair(RSA? key = null, RSA? publicOf = null)
    {
        key ??= pairs.Right;
        _target.Keys[Pair] = new() { ["type"] = "rsa-4096", ["exportable"] = false, ["latest_version"] = 1,
            ["keys"] = new System.Text.Json.Nodes.JsonObject { ["1"] = new System.Text.Json.Nodes.JsonObject { ["public_key"] = (publicOf ?? key).ExportSubjectPublicKeyInfoPem() } } };
        _target.Pairs[Pair] = wrapped => key.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
        return new MovePair(_target.Client(), "transit", Pair);
    }

    /// <summary>The Job at the source: its list, and the sealed file.</summary>
    private async Task<(TenantLists List, string File)> SealAsync(FakeDatabase database, ListHeader? header = null)
    {
        var file = new MemoryStream();
        using var writer = new SealedWriter(file, header ?? Stop, Pair, KeyPairs.Text(pairs.Right), Gone);
        var list = await ListBuilder.BuildAsync(database, header ?? Stop, Declared,
            new FieldReading(_source.Fields(), "tenant-acme", writer.HashKey, writer.AddAsync), CancellationToken.None);
        var sha256 = await writer.CompleteAsync(CancellationToken.None);
        var text = Encoding.UTF8.GetString(file.ToArray());
        Assert.Equal(Sha256(text), sha256);
        return (list, text);
    }

    private static string Sha256(string file) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file)));

    /// <summary>A file with fields of the caller's choice. The public half is enough to make one.</summary>
    private async Task<string> FileOfAsync(params ClearField[] fields)
    {
        var file = new MemoryStream();
        using var writer = new SealedWriter(file, Stop, Pair, KeyPairs.Text(pairs.Right), Gone);
        foreach (var field in fields)
        {
            await writer.AddAsync(field, CancellationToken.None);
        }
        await writer.CompleteAsync(CancellationToken.None);
        return Encoding.UTF8.GetString(file.ToArray());
    }

    /// <summary>Opens a file as if the source had signed exactly these bytes, unless a test names another hash.</summary>
    private Task<SealedReader> OpenAsync(string file, ListHeader? header = null, MovePair? pair = null, string? signed = null) =>
        SealedReader.OpenAsync(new MemoryStream(Encoding.UTF8.GetBytes(file)), signed ?? Sha256(file), header ?? Stop, pair ?? TargetPair(), CancellationToken.None);

    private async Task WriteBackAsync(FakeDatabase copy, string file, ListHeader? header = null, string? signed = null, EncryptedColumn[]? declared = null, FieldsLine[]? listed = null)
    {
        using var reader = await OpenAsync(file, header, signed: signed);
        await reader.WriteBackAsync(_target.Fields(), "tenant-acme", copy, declared ?? Declared,
            listed ?? [new("public.orders", "secret", copy.Rows("public.orders").Count, new string('0', 64))], CancellationToken.None);
    }

    /// <summary>The Job at the target: fields encrypted again and written, then the same list from what stands in the database.</summary>
    private async Task<TenantLists> ArriveAsync(FakeDatabase copy, string file, ListHeader? header = null, Action? beforeTheList = null)
    {
        await WriteBackAsync(copy, file, header);
        using var reader = await OpenAsync(file, header);
        beforeTheList?.Invoke();
        return await ListBuilder.BuildAsync(copy, header ?? Stop, Declared, new FieldReading(_target.Fields(), "tenant-acme", reader.HashKey), CancellationToken.None);
    }

    /// <summary>Refused, the database as it was. The same call with the true file passes and writes.</summary>
    private async Task AssertRefusedAsync(string bad, string? signed = null, bool openBaoAsked = true, int writes = 0)
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (_, good) = await SealAsync(database);
        var copy = database.Copy();
        TargetPair();
        var opened = 0;
        var open = _target.Pairs[Pair];
        var pair = new MovePair(_target.Client(), "transit", Pair);
        _target.Pairs[Pair] = wrapped => { opened++; return open(wrapped); };

        await Assert.ThrowsAsync<MoveRefusedException>(async () =>
        {
            using var reader = await OpenAsync(bad, pair: pair, signed: signed);
            await reader.WriteBackAsync(_target.Fields(), "tenant-acme", copy, Declared, [new("public.orders", "secret", 3, new string('0', 64))], CancellationToken.None);
        });

        Assert.Equal(openBaoAsked, opened > 0);
        Assert.Equal(writes, copy.Writes);
        Assert.Equal(database.Rows("public.orders").Select(r => r[3]), copy.Rows("public.orders").Select(r => r[3]));
        await WriteBackAsync(copy, good, signed: Sha256(good));
        Assert.NotEqual(database.Rows("public.orders")[0][3], copy.Rows("public.orders")[0][3]);
    }

    private static ClearField Field(string id, string value = "forged", string table = "public.orders", string column = "secret") =>
        new(table, column, [id], Encoding.UTF8.GetBytes(value));

    // ---- who made the file

    /// <summary>The public half is no secret. A whole and fitting file of somebody else opens, and only the signed hash stops it.</summary>
    [Fact]
    public async Task AFileForgedWithThePublicHalf_IsRefusedBeforeOpenBaoIsAsked()
    {
        var forged = await FileOfAsync(Field("1"), Field("2"), Field("10"));
        var (_, good) = await SealAsync(FakeDatabase.Example(_source, "tenant-acme"));

        await AssertRefusedAsync(forged, signed: Sha256(good), openBaoAsked: false);

        // The control: without the signed hash nothing in the file itself would give it away.
        var copy = FakeDatabase.Example(_source, "tenant-acme").Copy();
        await WriteBackAsync(copy, forged);
        Assert.Equal(1, copy.Writes);
    }

    [Fact]
    public async Task ATrueFileOfAnEarlierStop_IsRefused()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (_, earlier) = await SealAsync(database, Stop with { Stop = 6 });
        var (_, good) = await SealAsync(database);

        await AssertRefusedAsync(earlier, signed: Sha256(good), openBaoAsked: false);
        await AssertRefusedAsync(earlier, openBaoAsked: false); // also if its own hash were signed: the head names stop 6
    }

    [Theory]
    [InlineData("public.orders", "who")]
    [InlineData("public.log", "what")]
    [InlineData("public.orders; DROP TABLE public.orders", "secret")]
    [InlineData("public.orders", "secret = 'x' --")]
    public async Task AFieldOfAColumnThatIsNotDeclared_IsRefused(string table, string column) =>
        await AssertRefusedAsync(await FileOfAsync(Field("1"), Field("2"), Field("10"), Field("10", table: table, column: column)));

    [Fact]
    public async Task AFieldTwice_IsRefused() => await AssertRefusedAsync(await FileOfAsync(Field("1"), Field("2"), Field("2", "another")));

    [Fact]
    public async Task ADeclaredColumnThatIsMissingOrShort_IsRefused()
    {
        await AssertRefusedAsync(await FileOfAsync());
        await AssertRefusedAsync(await FileOfAsync(Field("1"), Field("2")));
    }

    [Fact]
    public async Task AFieldWithoutAWholeKey_IsRefused() =>
        await AssertRefusedAsync(await FileOfAsync(Field("1"), Field("2"), new ClearField("public.orders", "secret", ["10", "11"], [1])));

    /// <summary>Only the database can tell. The other rows of the same transaction go back.</summary>
    [Fact]
    public async Task ARowThatDoesNotExist_IsRefused_AndNothingStays() =>
        await AssertRefusedAsync(await FileOfAsync(Field("1"), Field("2"), Field("99")), writes: 1);

    [Fact]
    public async Task ColumnsOfTheListThatAreNotTheDeclaredOnes_AreRefused()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (_, file) = await SealAsync(database);
        var copy = database.Copy();

        await Assert.ThrowsAsync<MoveRefusedException>(() => WriteBackAsync(copy, file, listed: []));
        await Assert.ThrowsAsync<MoveRefusedException>(() => WriteBackAsync(copy, file, declared: []));
        await Assert.ThrowsAsync<MoveRefusedException>(() => WriteBackAsync(copy, file, declared: [.. Declared, new("public.orders", "gone")]));

        Assert.Equal(0, copy.Writes);
        await WriteBackAsync(copy, file);
        Assert.Equal(1, copy.Writes);
    }

    [Fact]
    public void APairOfAnotherTenant_IsNotSealedFor() =>
        Assert.Throws<MoveRefusedException>(() => new SealedWriter(new MemoryStream(), Stop, "tenant-globex--move-5", KeyPairs.Text(pairs.Right), Gone));

    // ---- the two sides

    [Fact]
    public async Task FieldsSealedAtTheSource_AreUnderTheTargetsKey_AndTheListsAreEqual()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (list, file) = await SealAsync(database);
        var copy = database.Copy();

        var arrived = await ArriveAsync(copy, file);

        Assert.True(ListComparison.Of(list, arrived).Equal);
        Assert.Equal(list.Hash, arrived.Hash);
        Assert.NotEqual(database.Rows("public.orders")[0][3], copy.Rows("public.orders")[0][3]);
        Assert.Null(copy.Rows("public.orders")[2][3]);
    }

    [Fact]
    public async Task TheFile_HoldsNoPlaintext_AndNoTwoFilesAreAlike()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (list, file) = await SealAsync(database);
        var (again, second) = await SealAsync(database);

        Assert.DoesNotContain("first", file, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String("first"u8), file, StringComparison.Ordinal);
        Assert.NotEqual(file, second);
        Assert.NotEqual(list.Fields[0].Hmac, again.Fields[0].Hmac); // a new hash key for each Job
    }

    [Fact]
    public async Task AChangedCharacterInAnEncryptedValue_IsFound()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (list, file) = await SealAsync(database);
        var copy = database.Copy();

        var arrived = await ArriveAsync(copy, file, beforeTheList: () => copy.Rows("public.orders")[0][3] = _target.Seal("tenant-acme", "First"));

        Assert.Equal(["encrypted column public.orders.secret: not equal"], ListComparison.Of(list, arrived).Differences);
    }

    /// <summary>A field that the second Job missed: it still has the source's text, and the target's key does not open it.</summary>
    [Fact]
    public async Task AFieldLeftUnderTheSourcesKey_DoesNotOpen()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        var (_, file) = await SealAsync(database);
        var copy = database.Copy();

        await Assert.ThrowsAsync<HttpRequestException>(() => ArriveAsync(copy, file,
            beforeTheList: () => copy.Rows("public.orders")[0][3] = database.Rows("public.orders")[0][3]));
    }

    [Fact]
    public async Task TheWrongPair_IsRefusedBeforeOpenBaoIsAsked()
    {
        var (_, file) = await SealAsync(FakeDatabase.Example(_source, "tenant-acme"));
        var pair = TargetPair(pairs.Wrong);
        _target.Pairs[Pair] = _ => throw new InvalidOperationException("asked");

        await Assert.ThrowsAsync<MoveRefusedException>(() => OpenAsync(file, pair: pair));
    }

    /// <summary>Even if the public half says that it is the right one, the private half decides.</summary>
    [Fact]
    public async Task TheWrongPrivateHalf_DoesNotOpenTheFile()
    {
        var (_, file) = await SealAsync(FakeDatabase.Example(_source, "tenant-acme"));
        var pair = TargetPair(pairs.Wrong, pairs.Right);

        await Assert.ThrowsAsync<HttpRequestException>(() => OpenAsync(file, pair: pair));
    }

    [Theory]
    [InlineData("globex", 4L, 7L)]
    [InlineData("acme", 5L, 7L)]
    [InlineData("acme", 4L, 8L)]
    [InlineData("acme", 4L, null)] // the fields of a stop are not those of a rehearsal, nor the reverse
    public async Task AFileOfAnotherPurpose_IsRefused(string tenant, long generation, long? stop)
    {
        var (_, file) = await SealAsync(FakeDatabase.Example(_source, "tenant-acme"));

        await Assert.ThrowsAsync<MoveRefusedException>(() =>
            OpenAsync(file, new ListHeader(tenant, generation, stop)));
    }

    public static TheoryData<string> Damage => new()
    {
        "nothing", "the last batch gone", "a batch gone", "two batches exchanged", "a batch twice", "one character", "the head of another stop", "a line more",
        "no base64", "a short batch", "the erasures gone", "the erasures as fields",
    };

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task AFileThatWasCutOrChanged_IsRefused(string damage)
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        database.Rows("public.orders").Clear();
        database.Rows("public.orders").AddRange(Enumerable.Range(1, 1001).Select(i => new string?[] { $"{i}", "w", "n", _source.Seal("tenant-acme", $"{i}") }));
        var (_, file) = await SealAsync(database);
        var lines = file.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        Assert.Equal(5, lines.Count); // the head, the erasures and three batches
        var header = Stop;
        switch (damage)
        {
            case "nothing": lines.Clear(); break;
            case "the last batch gone": lines.RemoveAt(4); break;
            case "a batch gone": lines.RemoveAt(2); break;
            case "two batches exchanged": (lines[2], lines[3]) = (lines[3], lines[2]); break;
            case "a batch twice": lines.Insert(3, lines[2]); break;
            case "one character": lines[2] = lines[2][..50] + (lines[2][50] == 'A' ? 'B' : 'A') + lines[2][51..]; break;
            case "the head of another stop": lines[0] = lines[0].Replace("\"stop\":7", "\"stop\":8", StringComparison.Ordinal); header = Stop with { Stop = 8 }; break;
            case "a line more": lines.Add(lines[4]); break;
            case "no base64": lines[2] = "last ???"; break;
            case "a short batch": lines[2] = "more AAAA"; break;
            case "the erasures gone": lines.RemoveAt(1); break;
            case "the erasures as fields": lines[1] = "more" + lines[1][4..]; break;
            default: throw new ArgumentException(damage);
        }

        await Assert.ThrowsAsync<MoveRefusedException>(() => ArriveAsync(database.Copy(), string.Concat(lines.Select(l => l + "\n")), header: header));
    }

    [Fact]
    public async Task FourHundredAndOneFields_AreEncryptedAgainInTwoRequests()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        database.Rows("public.orders").Clear();
        database.Rows("public.orders").AddRange(Enumerable.Range(1, 401).Select(i => new string?[] { $"{i}", "w", "n", _source.Seal("tenant-acme", $"{i}") }));
        var (_, file) = await SealAsync(database);

        await ArriveAsync(database.Copy(), file);

        Assert.Equal([("encrypt/tenant-acme", 400), ("encrypt/tenant-acme", 1), ("decrypt/tenant-acme", 400), ("decrypt/tenant-acme", 1)], _target.Requests);
    }

    [Fact]
    public async Task ATenantWithoutEncryptedFields_HasAFileToo()
    {
        await WriteBackAsync(new FakeDatabase(), await FileOfAsync(), declared: [], listed: []);

        Assert.Empty(_target.Requests);
    }

    /// <summary>A declared column in a table without rows has no field in the file. That is not a missing column.</summary>
    [Fact]
    public async Task ADeclaredColumnWithoutRows_Passes()
    {
        var database = FakeDatabase.Example(_source, "tenant-acme");
        database.Rows("public.orders").Clear();
        var (list, file) = await SealAsync(database);

        Assert.True(ListComparison.Of(list, await ArriveAsync(database.Copy(), file)).Equal);
    }

    [Fact]
    public void AShortKey_IsRefused()
    {
        using var small = RSA.Create(2048);

        Assert.Throws<MoveRefusedException>(() => new SealedWriter(new MemoryStream(), Stop, Pair, KeyPairs.Text(small), Gone));
        Assert.Throws<MoveRefusedException>(() => new SealedWriter(new MemoryStream(), Stop, Pair, "no key", Gone));
    }

    // ---- the pair in the target's OpenBao

    [Fact]
    public async Task ThePair_IsMadeOnce_AndNeverExportable()
    {
        var pair = new MovePair(_target.Client(), "transit", Pair);

        var first = await pair.EnsureAsync(CancellationToken.None);

        Assert.Equal("rsa-4096", _target.Keys[Pair]["type"]!.GetValue<string>());
        Assert.Equal(first, await pair.EnsureAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("aes256-gcm96", false, 1)]
    [InlineData("rsa-4096", true, 1)]
    [InlineData("rsa-4096", false, 2)] // turned since: the signed arrival names the first version
    public async Task APairOfAnotherKind_IsRefused(string type, bool exportable, int version)
    {
        var pair = TargetPair();
        _target.Keys[Pair]["type"] = type;
        _target.Keys[Pair]["exportable"] = exportable;
        _target.Keys[Pair]["latest_version"] = version;

        await Assert.ThrowsAsync<MoveRefusedException>(() => pair.EnsureAsync(CancellationToken.None));
    }

    [Fact]
    public void Names_StartWithTwoHyphensAfterTheId()
    {
        Assert.Equal("tenant-acme--move-5", MoveNames.Pair("acme", 5));
        Assert.Equal("tenant-acme--rehearsal", MoveNames.RehearsalKey("acme"));
        Assert.Equal("tenant_acme_shop__move", MoveNames.Database("acme-shop"));
        Assert.Equal("tenant_acme_shop__rehearsal", MoveNames.RehearsalDatabase("acme-shop"));
        Assert.Throws<ArgumentException>(() => MoveNames.Pair("acme--move", 5));
    }

    /// <summary>What a log could show of the objects that hold secrets.</summary>
    [Fact]
    public void NoSecret_StandsInAText()
    {
        Assert.DoesNotContain("c2VjcmV0", new ClearField("t", "c", ["secret-key"], Encoding.UTF8.GetBytes("secret")).ToString(), StringComparison.Ordinal);
        Assert.Equal("FieldReading { KeyName = k }", new FieldReading(_source.Fields(), "k", [1, 2, 3]).ToString());
    }
}

using System.Text;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>
/// The lists that say that a tenant's data is equal on both sides (design of the provider migration, step 7 and
/// "Keys"). The hashes written here were made with Python from the bytes that PostgreSQL's COPY gives.
/// </summary>
public class ListsTests
{
    private const string OrdersHash = "6f7b2ed2c63b2a0bf2bb6b320afc72a6d6d463aa058ec98b374963d081cb7355";
    private const string ListHash = "2b9f4ef5e9c95de1ac242c01866a9a8c2822a62952010bfd152a90a90e17efb9";
    private const string ExampleText =
        "tenant-lists\t2\n" +
        "tenant\tacme\n" +
        "generation\t4\n" +
        "purpose\tstop\t7\n" +
        "pg_dump\t17.12\n" +
        "table\tpublic.log\trows=2\thmac-sha256=a92899ca18e30846f3b1a31106d1dca8a07697ebe942abbdaedf9d38bf510353\tleft-out=\n" +
        "table\tpublic.orders\trows=3\thmac-sha256=" + OrdersHash + "\tleft-out=secret\n" +
        "fields\tpublic.orders\tsecret\trows=3\thmac-sha256=c7e06e9fb022a1980b89e401b61d237441a42d5c01ebbb7cfaca7464e7bb3669\n" +
        "sequence\tpublic.invoice_no\tlast=4711\tcalled=true\n" +
        "large-objects\tcount=2\thmac-sha256=44116cdd0eaa0bc89157ae4078c155ef1ff49a2f86c9ba2214a2d45c4f696781\n" +
        "settings\tcount=1\thmac-sha256=2741500aed79c90b6cedca787d856710e237ccdf75ea2978b5ac60c5193f0285\n" +
        "schema\thmac-sha256=464bc5f380502a50b1035e58c0f3dfcee946082d5335f33e277252e34742da36\n" +
        "end\tlines=12\tsha256=660b39bd5c659d74ef31dc66c515df4389ec79690ae5e95233d97c689a74bf24\n";

    private static readonly EncryptedColumn[] Declared = [new("public.orders", "secret")];
    private static readonly ListHeader Stop = new("acme", 4, 7);
    private static readonly ListHeader Rehearsal = new("acme", 4, null);
    private readonly FakeTransit _transit = new();

    private static byte[] HashKey => [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    private FakeDatabase Example() => FakeDatabase.Example(_transit, "tenant-acme");

    private Task<TenantLists> ListAsync(FakeDatabase database, ListHeader? header = null, EncryptedColumn[]? declared = null) =>
        ListBuilder.BuildAsync(database, header ?? Stop, declared ?? Declared, new FieldReading(_transit.Fields(), "tenant-acme", HashKey), CancellationToken.None);

    [Fact]
    public async Task TheFixedExample_HasTheHashesThatPythonMade()
    {
        var list = await ListAsync(Example());

        Assert.Equal(ExampleText, list.ToText());
        Assert.Equal(ListHash, list.Hash);
    }

    [Fact]
    public async Task TheSameData_MakeEqualLists_AlsoWhenEveryFieldWasEncryptedAgain()
    {
        var comparison = ListComparison.Of(await ListAsync(Example()), await ListAsync(Example())); // each has its own ciphertexts

        Assert.True(comparison.Equal);
        Assert.Empty(comparison.Differences);
    }

    public static TheoryData<string, string> Changes => new()
    {
        { "a character", "table public.orders" },
        { "a space at the end", "table public.orders" },
        { "an empty text for NULL", "table public.orders" },
        { "two values exchanged", "table public.orders" },
        { "one of two equal rows gone", "table public.log" },
        { "a character in an encrypted value", "encrypted column public.orders.secret" },
        { "an encrypted value emptied to NULL", "encrypted column public.orders.secret" },
        { "two encrypted values exchanged", "encrypted column public.orders.secret" },
        { "a sequence one further", "sequence public.invoice_no" },
        { "a sequence at its value but not used", "sequence public.invoice_no" },
        { "a sequence gone", "sequence public.invoice_no" },
        { "one byte of a large object", "large objects" },
        { "a large object gone", "large objects" },
        { "the schema", "schema" },
        { "a table gone", "table public.log" },
        { "a table more", "table public.more" },
        { "a setting gone", "settings" },
        { "another pg_dump", "pg_dump" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task EveryChange_IsFound_AndNamed(string change, string where)
    {
        var target = Example();
        var orders = target.Rows("public.orders");
        switch (change)
        {
            case "a character": orders[0][1] = "acmf"; break;
            case "a space at the end": orders[0][1] = "acme "; break;
            case "an empty text for NULL": orders[0][2] = ""; break;
            case "two values exchanged": (orders[0][1], orders[1][1]) = (orders[1][1], orders[0][1]); break;
            case "one of two equal rows gone": target.Rows("public.log").RemoveAt(0); break;
            case "a character in an encrypted value": orders[0][3] = _transit.Seal("tenant-acme", "First"); break;
            case "an encrypted value emptied to NULL": orders[0][3] = null; break;
            case "two encrypted values exchanged": (orders[0][3], orders[1][3]) = (orders[1][3], orders[0][3]); break;
            case "a sequence one further": target.Sequences[0] = new("public.invoice_no", 4712, true); break;
            case "a sequence at its value but not used": target.Sequences[0] = new("public.invoice_no", 4711, false); break;
            case "a sequence gone": target.Sequences.Clear(); break;
            case "one byte of a large object": target.LargeObjects[16401][1000] = 0; break;
            case "a large object gone": target.LargeObjects.Remove(16402); break;
            case "the schema": target.Schema += "CREATE INDEX i ON public.orders (who);\n"; break;
            case "a table gone": target.Tables.RemoveAt(1); break;
            case "a table more": target.Tables.Add(new(new TableShape("public.more", [new("a", "text", true)], []), [])); break;
            case "a setting gone": target.Settings.Clear(); break;
            case "another pg_dump": target.Tool = "17.13"; break;
            default: throw new ArgumentException(change);
        }

        var comparison = ListComparison.Of(await ListAsync(Example()), await ListAsync(target));

        Assert.False(comparison.Equal);
        Assert.StartsWith(where, Assert.Single(comparison.Differences), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangedCharacter_HasTheHashThatPythonMade()
    {
        var database = Example();
        database.Rows("public.orders")[0][1] = "acmf";
        database.Rows("public.orders")[0][3] = _transit.Seal("tenant-acme", "First");

        var text = (await ListAsync(database)).ToText();

        Assert.Contains("hmac-sha256=6aadcfcb8d227b700eb8d9a7e7bbf83420edf32c786fe077adf5a8121ed4860c\tleft-out=secret", text, StringComparison.Ordinal);
        Assert.Contains("hmac-sha256=5bfdcbcc335477040a2a8fe8d56ab8a53afaf39b8bc77b8dfb8d52955b4a2dd9", text, StringComparison.Ordinal);
    }

    /// <summary>A plain hash of a small table tells its content to whoever can guess it.</summary>
    [Fact]
    public async Task EveryHash_IsKeyed_AndSaysWhatItIsOf()
    {
        var other = await ListBuilder.BuildAsync(Example(), Stop, Declared, new FieldReading(_transit.Fields(), "tenant-acme", new byte[32]), CancellationToken.None);

        var list = await ListAsync(Example());
        Assert.Empty(Hashes(list).Intersect(Hashes(other)));
        Assert.Equal(6, Hashes(list).Distinct().Count());

        var twins = Example(); // two tables with the same rows do not show that they are equal
        twins.Tables.Add(new(new TableShape("public.log2", twins.Tables[1].Shape.Columns, []), twins.Rows("public.log")));
        Assert.Equal(7, Hashes(await ListAsync(twins)).Distinct().Count());

        static IEnumerable<string> Hashes(TenantLists l) =>
            [.. l.Tables.Select(t => t.Hmac), .. l.Fields.Select(f => f.Hmac), l.LargeObjects.Hmac, l.Settings.Hmac, l.SchemaHmac];
    }

    /// <summary>Two servers of different minor versions say so in the head of a dump. That is no difference of the schema.</summary>
    [Fact]
    public async Task TheVersionsInTheHeadOfADump_AreLeftOut_AndNothingElse()
    {
        var database = Example();
        database.Schema = database.Schema.Replace("\nSET ", "\n-- Dumped from database version 17.12\n-- Dumped by pg_dump version 17.12\nSET ", StringComparison.Ordinal);
        Assert.True(ListComparison.Of(await ListAsync(Example()), await ListAsync(database)).Equal);

        database.Schema += "-- Dumped by pg_dump version 1\n"; // in the body it may be text of the tenant
        Assert.False(ListComparison.Of(await ListAsync(Example()), await ListAsync(database)).Equal);
    }

    [Fact]
    public async Task ADumpWithoutTheFixedRestrictKey_IsRefused()
    {
        var database = Example();
        database.Schema = database.Schema.Replace("tenantlists", "gR4nd0m", StringComparison.Ordinal);

        await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(database));
    }

    [Fact]
    public async Task AFieldUnderAnotherKey_IsRefused()
    {
        var database = Example();
        database.Rows("public.orders")[1][3] = _transit.Seal("tenant-globex", "zweiß");

        await Assert.ThrowsAsync<HttpRequestException>(() => ListAsync(database));
    }

    /// <summary>A value that is not encrypted stands in the column: neither list may pass over it in silence.</summary>
    [Fact]
    public async Task APlainValueInADeclaredColumn_IsRefused_AndNotRepeated()
    {
        var database = Example();
        database.Rows("public.orders")[1][3] = "plain words";

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(database));

        Assert.Contains("public.orders.secret", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("plain words", e.Message, StringComparison.Ordinal);
    }

    /// <summary>It would be copied under the source's key, the lists would be equal, and nobody could ever open it again.</summary>
    [Theory]
    [InlineData(1)] // the first field that is cut at a chunk's end
    [InlineData(7)]
    [InlineData(4096)]
    public async Task AnEncryptedColumnThatNobodyDeclared_IsRefused(int chunk)
    {
        var database = Example();
        database.ChunkBytes = chunk;

        var e = await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(database, declared: []));

        Assert.Contains("public.orders", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextThatOnlyMentionsAnEncryptedValue_IsNoReasonToRefuse()
    {
        var database = Example();
        database.Rows("public.log")[0][1] = "see vault:v1:abc";
        database.Rows("public.log")[1][1] = "vault:values";

        await ListAsync(database);
    }

    public static TheoryData<EncryptedColumn[]> WrongDeclarations => new()
    {
        { [new("public.orders", "secret"), new("public.orders", "secret")] },
        { [new("public.orders", "secret"), new("public.gone", "secret")] },
        { [new("public.orders", "secret"), new("public.orders", "gone")] },
        { [new("public.orders", "secret"), new("public.orders", "id")] }, // the key
        { [new("public.orders", "secret"), new("public.log", "what")] }, // no key to find the row by
    };

    [Theory]
    [MemberData(nameof(WrongDeclarations))]
    public async Task ADeclarationThatDoesNotFit_IsRefused(EncryptedColumn[] declared) =>
        await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(Example(), declared: declared));

    [Fact]
    public async Task ADatabaseWithoutATable_MakesNoList()
    {
        await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(new FakeDatabase { Schema = Example().Schema }, declared: []));
    }

    [Fact]
    public void AListWrittenAndRead_IsTheSame() => Assert.Equal(ExampleText, TenantLists.Parse(ExampleText).ToText());

    [Fact]
    public async Task ANameWithATabAndALineFeed_IsReadBack()
    {
        var database = Example();
        database.Tables.Add(new(new TableShape("public.\"a\tb\nc\\d\"", [new("a", "text", true)], []), []));
        var list = await ListAsync(database);

        Assert.True(ListComparison.Of(list, TenantLists.Parse(list.ToText())).Equal);
    }

    public static TheoryData<string, string> Unreadable => new()
    {
        { "nothing", "" },
        { "a line feed", "\n" },
        { "another text", "all equal\n" },
        { "another version", ExampleText.Replace("tenant-lists\t2", "tenant-lists\t1", StringComparison.Ordinal) },
        { "cut before the end", ExampleText[..ExampleText.IndexOf("end\t", StringComparison.Ordinal)] },
        { "cut in the last line", ExampleText[..^10] },
        { "the last line feed gone", ExampleText[..^1] },
        { "a table's line gone", Without("table\tpublic.log") },
        { "a sequence's line gone", Without("sequence") },
        { "one character", ExampleText.Replace("rows=3\thmac-sha256=6", "rows=3\thmac-sha256=1", StringComparison.Ordinal) },
        { "Windows line ends", ExampleText.Replace("\n", "\r\n", StringComparison.Ordinal) },
        { "something after the end", ExampleText + "table\n" },
        { "a table twice", Closed(ExampleText.Replace("table\tpublic.orders", "table\tpublic.log", StringComparison.Ordinal)) },
        { "no table at all", Closed(string.Concat(ExampleText.Split('\n').Where(l => !l.StartsWith("table", StringComparison.Ordinal) && !l.StartsWith("fields", StringComparison.Ordinal)).Select(l => l + "\n"))) },
        { "no schema", Closed(Without("schema")) },
        { "no large objects", Closed(Without("large-objects")) },
        { "no settings", Closed(Without("settings")) },
        { "no version", Closed(Without("pg_dump")) },
        { "a column left out and not hashed", Closed(Without("fields")) },
        { "a hash that is none", Closed(ExampleText.Replace(OrdersHash, "same", StringComparison.Ordinal)) },
        { "fewer than no rows", Closed(ExampleText.Replace("rows=2", "rows=-2", StringComparison.Ordinal)) },
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void AListThatIsEmptyCutOrChanged_IsRefused(string what, string text)
    {
        Assert.NotEqual(ExampleText, text);
        Assert.True(Assert.Throws<MoveRefusedException>(() => TenantLists.Parse(text)) is not null, what);
    }

    private static string Without(string start) =>
        string.Join('\n', ExampleText.Split('\n').Where(l => !l.StartsWith(start, StringComparison.Ordinal)));

    /// <summary>The same with a last line that fits, as from a writer with a fault.</summary>
    private static string Closed(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("end", StringComparison.Ordinal)).ToList();
        var body = string.Concat(lines.Select(l => l + "\n"));
        return body + $"end\tlines={lines.Count}\tsha256={Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body)))}\n";
    }

    [Theory]
    [InlineData("globex", 4L, 7L)]
    [InlineData("acme", 5L, 7L)]
    [InlineData("acme", 4L, 8L)]
    [InlineData("acme", 4L, null)]
    public async Task ListsOfTwoPurposes_AreNotCompared(string tenant, long generation, long? stop)
    {
        var source = await ListAsync(Example());
        var target = await ListAsync(Example(), new ListHeader(tenant, generation, stop));

        Assert.Throws<MoveRefusedException>(() => ListComparison.Of(source, target));
    }

    [Fact]
    public async Task ARehearsalsList_IsMarked_AndHasAnotherHash()
    {
        var list = await ListAsync(Example(), Rehearsal);

        Assert.Contains("\npurpose\trehearsal\n", list.ToText(), StringComparison.Ordinal);
        Assert.Equal("4fdeda2b05bd887b7f1a723625f3f3f5e24d3ed0ae9be8a4dd0a096e667cfcb0", list.Hash);
    }

    /// <summary>Sequences do not belong to a snapshot: 190 in the list, 230 in the copy (trial T4).</summary>
    [Fact]
    public async Task InARehearsal_ASequencesValueIsNotCompared_ButItsAbsenceIs()
    {
        var target = Example();
        target.Sequences[0] = new("public.invoice_no", 5000, true);
        Assert.True(ListComparison.Of(await ListAsync(Example(), Rehearsal), await ListAsync(target, Rehearsal)).Equal);

        target.Sequences.Clear();
        Assert.False(ListComparison.Of(await ListAsync(Example(), Rehearsal), await ListAsync(target, Rehearsal)).Equal);
    }

    /// <summary>A word of SQL as a name: the tenant file writes it plainly, the server with quotes.</summary>
    [Fact]
    public async Task ADeclaredName_IsFoundInTheCatalog_AlsoIfTheServerQuotesIt()
    {
        var database = Example();
        var table = database.Tables[0];
        database.Tables[0] = new(new TableShape("public.\"order\"", [.. table.Shape.Columns.Select(c => c.Name == "secret" ? c with { Name = "\"check\"" } : c)], ["id"]), table.Rows);

        var list = await ListAsync(database, declared: [new("public.order", "check")]);

        Assert.Equal(("public.\"order\"", "\"check\""), (list.Fields[0].Table, list.Fields[0].Column));
        database.Tables[0] = new(table.Shape with { Name = "public.\"a.b\"" }, table.Rows); // other quotes mean something
        await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(database, declared: [new("public.a.b", "secret")]));
    }

    // ---- the source's result, whose hash is signed

    private static readonly string Dump = new('d', 64);
    private static readonly string SealedFile = new('5', 64);
    private static readonly string Gone = new('e', 64);
    private static readonly string Result =
        $"move-result/1 purpose=stop:7 tenant=acme generation=4 dump-sha256={Dump} erasures-sha256={Gone} lists-sha256={ListHash} sealed-sha256={SealedFile}";

    /// <summary>The service reads this very form (Moves/ResultLine.cs of tenant-manager).</summary>
    [Fact]
    public void TheResult_IsOneLine_WithTheHashThatPythonMade()
    {
        var result = new SourceResult(Stop, ListHash, Dump, SealedFile, Gone);

        Assert.Equal(Result, result.ToString());
        Assert.Equal("c1e45901728eee9fed891f217533d79b70981aea72650ec729152b6cdc64c3c8", result.Hash);
        Assert.Equal(result, SourceResult.Parse(Result));
        Assert.True(SourceResult.Parse(Result.Replace("stop:7", "rehearsal", StringComparison.Ordinal)).Header.IsRehearsal);
        Assert.Matches("^move-result/1 purpose=(rehearsal|stop:([0-9]+)) tenant=([a-z0-9-]+) generation=([0-9]+)( ([a-z]+)-sha256=([0-9a-f]{64}))+\\z", result.ToString());
    }

    [Fact]
    public void AResult_IsTakenOnlyWithTheSignedHash()
    {
        var signed = SourceResult.Parse(Result).Hash;
        Assert.Equal(ListHash, SourceResult.Checked(Result, signed, Stop).ListsSha256);

        Assert.Throws<MoveRefusedException>(() => SourceResult.Checked(Result.Replace(SealedFile, Dump, StringComparison.Ordinal), signed, Stop));
        Assert.Throws<MoveRefusedException>(() => SourceResult.Checked(Result, signed, Stop with { Stop = 8 }));
        Assert.Throws<MoveRefusedException>(() => SourceResult.Checked(Result, signed, Rehearsal));
        Assert.Throws<MoveRefusedException>(() => SourceResult.Checked("", signed, Stop));
    }

    [Fact]
    public void AResultThatCannotBeRead_IsRefused()
    {
        foreach (var text in new[] { "", "move-result/1", Result + "\n", Result + " more", Result.Replace($" dump-sha256={Dump}", "", StringComparison.Ordinal), Result.Replace("generation=4", "generation=99999999999999999999", StringComparison.Ordinal) })
        {
            Assert.Throws<MoveRefusedException>(() => SourceResult.Parse(text));
        }
    }

    // ---- batches

    [Theory]
    [InlineData(400, new[] { 400 })]
    [InlineData(401, new[] { 400, 1 })]
    [InlineData(0, new int[0])]
    public async Task Fields_GoInBatchesOfAtMost400(int count, int[] requests)
    {
        var plain = Enumerable.Range(0, count).Select(i => Encoding.UTF8.GetBytes($"secret {i}")).ToList();
        var fields = _transit.Fields();

        var closed = await fields.CloseAsync("tenant-acme", plain, CancellationToken.None);
        Assert.Equal(requests, _transit.Requests.Select(r => r.Fields));
        var opened = await fields.OpenAsync("tenant-acme", closed, CancellationToken.None);

        Assert.Equal([.. requests, .. requests], _transit.Requests.Select(r => r.Fields));
        Assert.Equal(plain, opened);
    }

    /// <summary>The number is not the only limit: a request also has a size.</summary>
    [Fact]
    public async Task LargeFields_GoInSmallerBatches()
    {
        var plain = Enumerable.Range(0, 5).Select(_ => new byte[3 * 1024 * 1024]).ToList(); // 4 MiB each in base64

        await _transit.Fields().CloseAsync("tenant-acme", plain, CancellationToken.None);

        Assert.Equal([2, 2, 1], _transit.Requests.Select(r => r.Fields));
    }

    [Fact]
    public async Task AListWith401Fields_MakesTwoRequests()
    {
        var database = Example();
        database.Rows("public.orders").Clear();
        database.Rows("public.orders").AddRange(Enumerable.Range(1, 401).Select(i => new string?[] { $"{i}", "w", "n", _transit.Seal("tenant-acme", $"{i}") }));

        await ListAsync(database);

        Assert.Equal([("decrypt/tenant-acme", 400), ("decrypt/tenant-acme", 1)], _transit.Requests);
    }

    // ---- what PostgreSQL is asked

    [Fact]
    public void TheSettings_AreFixed() =>
        Assert.Equal(
            "SET timezone = 'UTC'; SET datestyle = 'ISO, YMD'; SET intervalstyle = 'iso_8601'; SET extra_float_digits = 1; " +
            "SET bytea_output = 'hex'; SET client_encoding = 'UTF8'; SET lc_monetary = 'C'; SET search_path = ''; " +
            "SET quote_all_identifiers = off; SET row_security = off; SET statement_timeout = 0; SET idle_in_transaction_session_timeout = 0",
            ListSql.Settings);

    private static readonly TableShape Shape = new("public.orders",
        [new("id", "bigint", false), new("\"Code\"", "text", true), new("secret", "text", true)], ["id", "\"Code\""]);

    [Fact]
    public void TheExport_IsOrderedByTheKey_UnderCollationC() =>
        Assert.Equal(
            "COPY (SELECT t.id, t.\"Code\" FROM ONLY public.orders t ORDER BY t.id, t.\"Code\"::text COLLATE \"C\") TO STDOUT",
            ListSql.Export(Shape, ["id", "\"Code\""]));

    /// <summary>The order must not come from a column that is left out: its text is another one at the target.</summary>
    [Fact]
    public void TheExportOfATableWithoutAKey_IsOrderedByTheColumnsInTheList() =>
        Assert.Equal(
            "COPY (SELECT t.id FROM ONLY public.orders t ORDER BY ROW(t.id)::text COLLATE \"C\") TO STDOUT",
            ListSql.Export(Shape with { Key = [] }, ["id"]));

    [Fact]
    public void TheUpdate_FindsARowByItsKey_InTheKeysOwnType() =>
        Assert.Equal(
            "UPDATE ONLY public.orders t SET secret = v.value FROM unnest($1::text[], $2::text[], $3::text[]) AS v(k0, k1, value) " +
            "WHERE t.id = v.k0::bigint AND t.\"Code\" = v.k1::text",
            ListSql.Update(Shape, "secret"));
}

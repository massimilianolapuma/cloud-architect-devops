using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>A tenant's database in memory. It gives rows in the order of the key, as the real one does by its ORDER BY.</summary>
internal sealed class FakeDatabase : IListSource, IFieldWriter
{
    public sealed record Table(TableShape Shape, List<string?[]> Rows);

    public List<Table> Tables { get; } = [];
    public List<SequenceValue> Sequences { get; } = [];
    public SortedDictionary<uint, byte[]> LargeObjects { get; } = [];
    public string Schema { get; set; } = "";
    public List<string> Settings { get; } = [];
    public string Tool { get; set; } = "17.12";
    public string Snapshot => "0003-1";
    public int ChunkBytes { get; set; } = 7; // small, so that a value is cut in the middle

    /// <summary>The database of the fixed examples. Its hashes were made with Python, not with the code under test.</summary>
    public static FakeDatabase Example(FakeTransit transit, string key) => new()
    {
        Tables =
        {
            new(new TableShape("public.orders", [new("id", "bigint", false), new("who", "text", true), new("note", "text", true), new("secret", "text", true)], ["id"]),
            [
                ["1", "acme", null, transit.Seal(key, "first")],
                ["2", "a\tb", "", transit.Seal(key, "zweiß")],
                ["10", "x", "y", null],
            ]),
            new(new TableShape("public.log", [new("at", "timestamp with time zone", false), new("what", "text", true)], []),
                [["2026-01-01 00:00:00+00", "same"], ["2026-01-01 00:00:00+00", "same"]]),
        },
        Sequences = { new("public.invoice_no", 4711, true) },
        Settings = { "database: timezone=Europe/Rome" },
        LargeObjects = { [16401] = [.. Enumerable.Repeat((byte)0xab, 300000)], [16402] = [] },
        Schema = "--\n-- PostgreSQL database dump\n--\n\n\\restrict tenantlists\n\nSET statement_timeout = 0;\nCREATE TABLE public.orders (id bigint);\n\\unrestrict tenantlists\n",
    };

    /// <summary>What a dump and a load do: the same bytes at the other side, encrypted values included.</summary>
    public FakeDatabase Copy()
    {
        var copy = new FakeDatabase { Schema = Schema };
        copy.Tables.AddRange(Tables.Select(t => new Table(t.Shape, [.. t.Rows.Select(r => (string?[])r.Clone())])));
        copy.Sequences.AddRange(Sequences);
        copy.Settings.AddRange(Settings);
        foreach (var (id, data) in LargeObjects)
        {
            copy.LargeObjects[id] = (byte[])data.Clone();
        }
        return copy;
    }

    public List<string?[]> Rows(string table) => Tables.Single(t => t.Shape.Name == table).Rows;

    public Task<IReadOnlyList<TableShape>> TablesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TableShape>>([.. Tables.Select(t => t.Shape)]);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ExportAsync(TableShape table, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        var at = columns.Select(c => Index(table, c)).ToArray();
        var text = string.Concat(Rows(table.Name).Select(r => string.Join('\t', at.Select(i => Escape(r[i]))) + "\n"));
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < bytes.Length; i += ChunkBytes)
        {
            yield return bytes.AsMemory(i, Math.Min(ChunkBytes, bytes.Length - i));
        }
    }

    public async IAsyncEnumerable<StoredField> EncryptedAsync(TableShape table, string column, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        var value = Index(table, column);
        foreach (var row in Rows(table.Name))
        {
            yield return new StoredField([.. table.Key.Select(k => row[Index(table, k)]!)], row[value]);
        }
    }

    public Task<IReadOnlyList<SequenceValue>> SequencesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SequenceValue>>(Sequences);

    public Task<IReadOnlyList<uint>> LargeObjectsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<uint>>([.. LargeObjects.Keys]);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> LargeObjectAsync(uint id, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        var data = LargeObjects[id];
        for (var i = 0; i < data.Length; i += 65536)
        {
            yield return data.AsMemory(i, Math.Min(65536, data.Length - i));
        }
    }

    public Task<IReadOnlyList<string>> SettingsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Settings);

    public Task<string> SchemaAsync(CancellationToken ct) => Task.FromResult(Schema);

    /// <summary>How many batches reached the database, committed or not.</summary>
    public int Writes { get; private set; }

    public Task<IFieldWrite> BeginAsync(CancellationToken ct) => Task.FromResult<IFieldWrite>(new Transaction(this));

    /// <summary>Works on a copy. As in the real one, a write that is not committed leaves nothing.</summary>
    private sealed class Transaction(FakeDatabase database) : IFieldWrite
    {
        private readonly FakeDatabase _copy = database.Copy();

        public IReadOnlyList<TableShape> Tables => [.. database.Tables.Select(t => t.Shape)];

        public Task<long> WriteAsync(TableShape table, ColumnShape column, IReadOnlyList<StoredField> fields, CancellationToken ct)
        {
            database.Writes++;
            long found = 0;
            foreach (var field in fields)
            {
                foreach (var row in _copy.Rows(table.Name).Where(r => table.Key.Select(k => r[Index(table, k)]).SequenceEqual(field.Key)))
                {
                    row[Index(table, column.Name)] = field.Value;
                    found++;
                }
            }
            return Task.FromResult(found);
        }

        public Task CommitAsync(CancellationToken ct)
        {
            foreach (var table in database.Tables)
            {
                table.Rows.Clear();
                table.Rows.AddRange(_copy.Rows(table.Shape.Name));
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static int Index(TableShape table, string column) => table.Columns.ToList().FindIndex(c => c.Name == column);

    private static string Escape(string? value) =>
        value?.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) ?? "\\N";
}

/// <summary>
/// OpenBao's transit engine as far as a move uses it, behind HTTP: a value opens only with the key that closed it,
/// and a request with more than 400 of them is refused, as the real one refused 500 (trial T4).
/// </summary>
internal sealed class FakeTransit : HttpMessageHandler
{
    public List<(string Path, int Fields)> Requests { get; } = [];
    public Dictionary<string, JsonObject> Keys { get; } = [];
    public Dictionary<string, Func<byte[], byte[]>> Pairs { get; } = [];

    public HashSet<string> Deletable { get; } = [];
    private static readonly System.Security.Cryptography.RSA SomeKey = System.Security.Cryptography.RSA.Create(2048);

    /// <summary>Whose OpenBao it is: both sides have a key of the same name, and they are two keys.</summary>
    public string Site { get; init; } = "";

    /// <summary>A nonce, so that the same value is never the same text twice, as with the real key.</summary>
    private int _nonce;

    public string Seal(string key, string plaintext) => Seal(key, Encoding.UTF8.GetBytes(plaintext));

    public string Seal(string key, byte[] plaintext) =>
        "vault:v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Site}/{key}|{_nonce++}|{Convert.ToBase64String(plaintext)}"));

    public OpenBaoClient Client() => new(new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("http://openbao.invalid/") });

    public TransitFields Fields() => new(Client(), "transit");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath["/v1/transit/".Length..];
        var name = path.Split('/')[1];
        if (request.Method == HttpMethod.Delete)
        {
            Assert.True(Deletable.Remove(name));
            Keys.Remove(name);
            Pairs.Remove(name);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Get)
        {
            return Keys.TryGetValue(name, out var key) ? Json(new { data = key }) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        var body = (await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
        if (path.EndsWith("/config", StringComparison.Ordinal))
        {
            Deletable.Add(name);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (path.StartsWith("keys/", StringComparison.Ordinal))
        {
            // The policies `tenant-move` and `provisioner` of the bootstrap allow this one parameter at the creation of a key.
            if (body.Any(p => p.Key != "type"))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            Keys[name] = new JsonObject
            {
                ["type"] = body["type"]!.GetValue<string>(), ["exportable"] = false, ["latest_version"] = 1,
                ["keys"] = new JsonObject { ["1"] = new JsonObject { ["public_key"] = SomeKey.ExportSubjectPublicKeyInfoPem() } },
            };
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (body["ciphertext"] is { } single)
        {
            if (!Pairs.ContainsKey(name))
            {
                return Json(new { errors = new[] { "encryption key not found" } }, HttpStatusCode.BadRequest);
            }
            try
            {
                return Json(new { data = new { plaintext = Convert.ToBase64String(Pairs[name](Convert.FromBase64String(single.GetValue<string>()["vault:v1:".Length..]))) } });
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return Json(new { errors = new[] { "cipher: decryption failed" } }, HttpStatusCode.BadRequest);
            }
        }
        var batch = body["batch_input"]!.AsArray();
        Requests.Add((path, batch.Count));
        if (batch.Count > 400)
        {
            return Json(new { errors = new[] { "exceeded maximum number of strings" } }, HttpStatusCode.BadRequest);
        }
        var results = batch.Select(item => path.StartsWith("encrypt/", StringComparison.Ordinal)
            ? new Dictionary<string, string> { ["ciphertext"] = Seal(name, Convert.FromBase64String(item!["plaintext"]!.GetValue<string>())) }
            : Open(name, item!["ciphertext"]!.GetValue<string>())).ToList();
        return Json(new { data = new { batch_results = results } }, results.Any(r => r.ContainsKey("error")) ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
    }

    private Dictionary<string, string> Open(string key, string ciphertext)
    {
        var parts = Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext["vault:v1:".Length..])).Split('|');
        return parts[0] == $"{Site}/{key}" ? new() { ["plaintext"] = parts[2] } : new() { ["error"] = "cipher: message authentication failed" };
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}

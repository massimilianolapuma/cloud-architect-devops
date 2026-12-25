using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TenantProvisioner.Moves;

/// <summary>A column as the server names it, quoted where it has to be. <paramref name="IsText"/>: it can hold a ciphertext.</summary>
public sealed record ColumnShape(string Name, string Type, bool IsText);

/// <summary>A table with its schema's name, quoted by the server. <paramref name="Key"/> is the primary key, or empty.</summary>
public sealed record TableShape(string Name, IReadOnlyList<ColumnShape> Columns, IReadOnlyList<string> Key);

/// <summary>A column whose values are encrypted with the tenant's key, as declared at step 1 of the move.</summary>
public sealed record EncryptedColumn(string Table, string Column);

/// <summary>A value of an encrypted column with the key of its row.</summary>
public sealed record StoredField(IReadOnlyList<string> Key, string? Value);

/// <summary>A field in clear, with where it belongs. It exists in memory and inside the sealed file only.</summary>
public sealed record ClearField(string Table, string Column, IReadOnlyList<string> Key, byte[]? Value)
{
    public override string ToString() => $"ClearField {{ {Table}.{Column} }}";
}

/// <summary>A tenant's database, read at one moment. Every order and format is fixed by <see cref="ListSql"/>.</summary>
public interface IListSource : IAsyncDisposable
{
    Task<IReadOnlyList<TableShape>> TablesAsync(CancellationToken ct);

    /// <summary>The bytes of an ordered COPY in text form, cut anywhere.</summary>
    IAsyncEnumerable<ReadOnlyMemory<byte>> ExportAsync(TableShape table, IReadOnlyList<string> columns, CancellationToken ct);

    /// <summary>Every row's value of one column, in the order of the key.</summary>
    IAsyncEnumerable<StoredField> EncryptedAsync(TableShape table, string column, CancellationToken ct);

    Task<IReadOnlyList<SequenceValue>> SequencesAsync(CancellationToken ct);

    /// <summary>The numbers of the large objects, ascending.</summary>
    Task<IReadOnlyList<uint>> LargeObjectsAsync(CancellationToken ct);

    IAsyncEnumerable<ReadOnlyMemory<byte>> LargeObjectAsync(uint id, CancellationToken ct);

    /// <summary>What ALTER DATABASE and ALTER ROLE have set for this database and role, one text each, sorted.</summary>
    Task<IReadOnlyList<string>> SettingsAsync(CancellationToken ct);

    /// <summary>The snapshot that everything here is read from, for a dump beside it.</summary>
    string Snapshot { get; }

    /// <summary>The version of pg_dump at this side.</summary>
    string Tool { get; }

    /// <summary>The schema as pg_dump writes it, with <see cref="ListSql.RestrictKey"/>.</summary>
    Task<string> SchemaAsync(CancellationToken ct);
}

/// <summary>Where fields that were encrypted again are written.</summary>
public interface IFieldWriter
{
    Task<IFieldWrite> BeginAsync(CancellationToken ct);
}

/// <summary>One transaction. Without <see cref="CommitAsync"/> nothing of it stays.</summary>
public interface IFieldWrite : IAsyncDisposable
{
    /// <summary>The tables from the database's catalog. Only these objects may name what is written.</summary>
    IReadOnlyList<TableShape> Tables { get; }

    /// <returns>How many rows were found and changed.</returns>
    Task<long> WriteAsync(TableShape table, ColumnShape column, IReadOnlyList<StoredField> fields, CancellationToken ct);

    Task CommitAsync(CancellationToken ct);
}

/// <summary>
/// How the encrypted columns are read: opened with <paramref name="KeyName"/> in this side's OpenBao and hashed with
/// <paramref name="HashKey"/>. <paramref name="Sink"/> gets each field in clear: at the source, the sealed file.
/// </summary>
public sealed record FieldReading(IFieldCipher Cipher, string KeyName, byte[] HashKey, Func<ClearField, CancellationToken, Task>? Sink = null)
{
    public override string ToString() => $"FieldReading {{ KeyName = {KeyName} }}";
}

/// <summary>Makes the lists of one side. The same program runs at both.</summary>
public static class ListBuilder
{
    public static async Task<TenantLists> BuildAsync(IListSource source, ListHeader header, IReadOnlyCollection<EncryptedColumn> declared,
        FieldReading fields, CancellationToken ct)
    {
        var shapes = await source.TablesAsync(ct);
        declared = InCatalog(shapes, declared);
        CheckDeclaration(shapes, declared);
        var tables = new List<TableLine>();
        var second = new List<FieldsLine>();
        foreach (var shape in shapes.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var leftOut = declared.Where(d => d.Table == shape.Name).Select(d => d.Column).Order(StringComparer.Ordinal).ToList();
            using var export = new ExportHash(fields.HashKey, shape.Name);
            await foreach (var chunk in source.ExportAsync(shape, [.. shape.Columns.Select(c => c.Name).Except(leftOut, StringComparer.Ordinal)], ct))
            {
                export.Add(chunk.Span);
            }
            tables.Add(new TableLine(shape.Name, export.Rows, export.Finish(), string.Join(',', leftOut)));
            foreach (var column in leftOut)
            {
                second.Add(await HashFieldsAsync(source, shape, column, fields, ct));
            }
        }
        var (count, objects) = await HashLargeObjectsAsync(source, fields.HashKey, ct);
        var settings = await source.SettingsAsync(ct);
        using var set = new KeyedHash(fields.HashKey, "settings");
        foreach (var setting in settings)
        {
            set.Part(Encoding.UTF8.GetBytes(setting));
        }
        var sequences = await source.SequencesAsync(ct);
        return new TenantLists(header, source.Tool, tables, second, sequences, new KeyedCount(count, objects), new KeyedCount(settings.Count, set.Finish()),
            HashSchema(fields.HashKey, await source.SchemaAsync(ct)));
    }

    /// <summary>
    /// The declared columns with the names of the catalog. A tenant file writes <c>public.order.card</c>, and the server
    /// calls that table <c>public."order"</c>, because it is a word of SQL. A name that is not there stays as it is, and
    /// is refused by <see cref="CheckDeclaration"/>.
    /// </summary>
    internal static IReadOnlyCollection<EncryptedColumn> InCatalog(IReadOnlyList<TableShape> shapes, IReadOnlyCollection<EncryptedColumn> declared) =>
        [.. declared.Select(d => shapes.FirstOrDefault(s => s.Name == d.Table || Plain(s.Name) == d.Table) is { } shape
            ? new EncryptedColumn(shape.Name, shape.Columns.FirstOrDefault(c => c.Name == d.Column || Plain(c.Name) == d.Column)?.Name ?? d.Column)
            : d)];

    /// <summary>A name whose quotes are there only for a word of SQL or a first digit; any other stays quoted.</summary>
    private static string Plain(string quoted) =>
        quoted.Split('"') is var parts && parts.All(p => p.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '.')) && !parts.Where((_, i) => i % 2 == 1).Any(p => p.Contains('.'))
            ? string.Concat(parts) : quoted;

    /// <summary>
    /// Each column must exist once, hold text, and be in a table with a key that it is not part of: the target finds
    /// the row by that key.
    /// </summary>
    internal static void CheckDeclaration(IReadOnlyList<TableShape> shapes, IReadOnlyCollection<EncryptedColumn> declared)
    {
        if (declared.Distinct().Count() != declared.Count)
        {
            throw new MoveRefusedException("an encrypted column is declared twice");
        }
        foreach (var (table, column) in declared)
        {
            var shape = shapes.SingleOrDefault(s => s.Name == table) ?? throw new MoveRefusedException($"declared encrypted column {table}.{column}: no such table");
            if (shape.Columns.SingleOrDefault(c => c.Name == column) is not { IsText: true })
            {
                throw new MoveRefusedException($"declared encrypted column {table}.{column}: no such column, or it holds no text");
            }
            if (shape.Key.Count == 0 || shape.Key.Contains(column, StringComparer.Ordinal))
            {
                throw new MoveRefusedException($"declared encrypted column {table}.{column}: the table needs a primary key without it");
            }
        }
    }

    private static async Task<FieldsLine> HashFieldsAsync(IListSource source, TableShape table, string column, FieldReading reading, CancellationToken ct)
    {
        using var hash = new KeyedHash(reading.HashKey, "fields", table.Name, column);
        var batch = new List<StoredField>();
        long rows = 0;
        await foreach (var field in source.EncryptedAsync(table, column, ct))
        {
            if (field.Value is { } v && !v.StartsWith("vault:v", StringComparison.Ordinal))
            {
                throw new MoveRefusedException($"encrypted column {table.Name}.{column}: a value in it is not encrypted");
            }
            batch.Add(field);
            rows++;
            if (batch.Count == TransitFields.MostInOneRequest)
            {
                await FlushAsync();
            }
        }
        await FlushAsync();
        return new FieldsLine(table.Name, column, rows, hash.Finish());

        async Task FlushAsync()
        {
            var opened = new Queue<byte[]>(await reading.Cipher.OpenAsync(reading.KeyName, [.. batch.Where(f => f.Value is not null).Select(f => f.Value!)], ct));
            foreach (var field in batch)
            {
                var clear = field.Value is null ? null : opened.Dequeue();
                foreach (var part in field.Key)
                {
                    hash.Part(Encoding.UTF8.GetBytes(part));
                }
                hash.Part(clear);
                if (reading.Sink is { } sink)
                {
                    await sink(new ClearField(table.Name, column, field.Key, clear), ct);
                }
            }
            batch.Clear();
        }
    }

    /// <summary>One hash of all: a line for each object with its number, its size and the SHA-256 of its content.</summary>
    private static async Task<(long Count, string Hmac)> HashLargeObjectsAsync(IListSource source, byte[] key, CancellationToken ct)
    {
        var ids = await source.LargeObjectsAsync(ct);
        using var all = new KeyedHash(key, "large-objects");
        foreach (var id in ids)
        {
            using var one = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await foreach (var chunk in source.LargeObjectAsync(id, ct))
            {
                one.AppendData(chunk.Span);
                size += chunk.Length;
            }
            all.Raw(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{id} {size} {Convert.ToHexStringLower(one.GetHashAndReset())}\n")));
        }
        return (ids.Count, all.Finish());
    }

    /// <summary>
    /// The schema's hash. Out of the head, before the first SET, go the two comments with the versions of server and
    /// pg_dump: two hubs may differ in a minor version.
    /// </summary>
    private static string HashSchema(byte[] key, string dump)
    {
        // A random key would make every list differ, also from itself (trial T5).
        if (!dump.Contains($"\\restrict {ListSql.RestrictKey}\n", StringComparison.Ordinal))
        {
            throw new MoveRefusedException("the schema was not dumped with the fixed restrict key");
        }
        var head = dump.IndexOf("\nSET ", StringComparison.Ordinal) + 1;
        var kept = string.Join('\n', dump[..head].Split('\n').Where(l =>
            !l.StartsWith("-- Dumped from database version ", StringComparison.Ordinal) && !l.StartsWith("-- Dumped by pg_dump version ", StringComparison.Ordinal)));
        using var hash = new KeyedHash(key, "schema");
        hash.Raw(Encoding.UTF8.GetBytes(kept + dump[head..]));
        return hash.Finish();
    }

    /// <summary>
    /// Hashes an export and counts its rows: in COPY's text form a line feed ends a row and nothing else. It also looks
    /// at the start of each value for a ciphertext of OpenBao: such a column was not declared, would be copied under the
    /// source's key with equal lists, and could not be opened once the source is closed.
    /// </summary>
    private sealed class ExportHash(byte[] key, string table) : IDisposable
    {
        private static readonly byte[] Ciphertext = "vault:v"u8.ToArray();
        private readonly KeyedHash _hash = new(key, "table", table);
        private int _seen; // how much of the prefix this value has shown so far; -1: it is another text

        public long Rows { get; private set; }

        public void Add(ReadOnlySpan<byte> bytes)
        {
            _hash.Raw(bytes);
            foreach (var b in bytes)
            {
                if (b is (byte)'\t' or (byte)'\n')
                {
                    Rows += b == '\n' ? 1 : 0;
                    _seen = 0;
                }
                else if (_seen == Ciphertext.Length && b is >= (byte)'0' and <= (byte)'9')
                {
                    throw new MoveRefusedException($"table {table} holds encrypted values in a column that is not declared");
                }
                else
                {
                    _seen = _seen >= 0 && _seen < Ciphertext.Length && b == Ciphertext[_seen] ? _seen + 1 : -1;
                }
            }
        }

        public string Finish() => _hash.Finish();

        public void Dispose() => _hash.Dispose();
    }
}

/// <summary>
/// HMAC-SHA-256 with the hash key of one Job. It begins with words that say what is hashed, so two tables with the same
/// rows do not show that they are equal. A part has its length before it (four bytes, -1 for NULL); the key of a row is
/// a part too, so two values that changed places are found.
/// </summary>
internal sealed class KeyedHash : IDisposable
{
    private readonly IncrementalHash _hash;

    public KeyedHash(byte[] key, params string[] words)
    {
        _hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        foreach (var word in words)
        {
            Part(Encoding.UTF8.GetBytes(word));
        }
    }

    public void Part(byte[]? value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value?.Length ?? -1);
        _hash.AppendData(length);
        _hash.AppendData(value ?? []);
    }

    /// <summary>The one stream of bytes that ends a hash.</summary>
    public void Raw(ReadOnlySpan<byte> bytes) => _hash.AppendData(bytes);

    public string Finish() => Convert.ToHexStringLower(_hash.GetHashAndReset());

    public void Dispose() => _hash.Dispose();
}

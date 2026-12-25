using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;

namespace TenantProvisioner.Moves;

/// <summary>Sessions of a move: writable although a database was frozen, and without the timeouts it may set.</summary>
internal static class MoveSession
{
    private const string Options =
        "-c default_transaction_read_only=off -c idle_session_timeout=0 -c idle_in_transaction_session_timeout=0 -c statement_timeout=0";

    public static Task<NpgsqlConnection> OpenAsync(DbEndpoint server, DbCredential credential, string db, CancellationToken ct) =>
        Provisioner.OpenAsync(DbTls.ForMove(server), credential.Username, credential.Password, db, ct, Options);

    public static NpgsqlCommand Command(NpgsqlConnection c, string sql) => new(sql, c) { CommandTimeout = 0 };

    public static async Task ExecuteAsync(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var command = Command(c, sql);
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T> ScalarAsync<T>(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var command = Command(c, sql);
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    public static async Task<IReadOnlyList<TableShape>> TablesAsync(NpgsqlConnection c, CancellationToken ct)
    {
        var tables = new List<(string Name, List<ColumnShape> Columns, List<(int Place, string Name)> Key)>();
        await using var command = Command(c, ListSql.Tables);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            if (tables.Count == 0 || tables[^1].Name != name)
            {
                tables.Add((name, [], []));
            }
            if (await reader.IsDBNullAsync(1, ct))
            {
                continue; // a table without columns
            }
            var column = new ColumnShape(reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));
            tables[^1].Columns.Add(column);
            if (reader.GetInt32(4) >= 0)
            {
                tables[^1].Key.Add((reader.GetInt32(4), column.Name));
            }
        }
        return [.. tables.Select(t => new TableShape(t.Name, t.Columns, [.. t.Key.OrderBy(k => k.Place).Select(k => k.Name)]))];
    }
}

/// <summary>The tenant's login on its server. PostgreSQL lets a role change its own password and end its own sessions.</summary>
public sealed class PostgresLogin(DbEndpoint server, string role, string db) : ITenantLogin
{
    private readonly DbEndpoint _server = DbTls.ForMove(server);

    /// <summary>The number of the lock, one for each database. Any number that no product uses.</summary>
    private const long Lock = 0x7465_6e61_6e74_6d76;

    public async Task<ILoginSession?> OpenAsync(string password, CancellationToken ct)
    {
        try
        {
            return new Session(await MoveSession.OpenAsync(_server, new DbCredential(role, password), db, ct));
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidPassword)
        {
            return null;
        }
    }

    private sealed class Session(NpgsqlConnection c) : ILoginSession
    {
        public async Task LockAsync(CancellationToken ct)
        {
            while (!await MoveSession.ScalarAsync<bool>(c, $"SELECT pg_try_advisory_lock({Lock})", ct))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }

        /// <summary>A verifier has no character that a string literal could end with, and ALTER ROLE takes no parameters.</summary>
        public Task SetPasswordAsync(string password, CancellationToken ct) =>
            MoveSession.ExecuteAsync(c, $"ALTER ROLE CURRENT_USER PASSWORD '{ScramVerifier.Of(password)}'", ct);

        public Task<long> EndOwnSessionsAsync(CancellationToken ct) => MoveSession.ScalarAsync<long>(c,
            "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE usename = current_user AND pid <> pg_backend_pid()", ct);

        /// <summary>Sessions of other roles show no backend_type to this one, so a process of the server is told by its missing role.</summary>
        public Task<long> OtherSessionsAsync(CancellationToken ct) => MoveSession.ScalarAsync<long>(c,
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usesysid IS NOT NULL AND pid <> pg_backend_pid()", ct);

        public ValueTask DisposeAsync() => c.DisposeAsync();
    }
}

/// <summary>A tenant's database for lists and for the dump of a rehearsal. <paramref name="schema"/> is pg_dump, or a stand-in in tests.</summary>
public sealed class PostgresData(DbEndpoint server, string role, string db, string dumpFile, Func<DbCredential, string, CancellationToken, Task<string>>? schema = null) : ITenantData
{
    private readonly DbEndpoint _server = DbTls.ForMove(server);

    public async Task<IListSource> OpenAsync(string password, CancellationToken ct) => await OpenSourceAsync(password, ct);

    public async Task<string> DumpAsync(string password, Func<IListSource, Task> beside, CancellationToken ct)
    {
        await using var source = await OpenSourceAsync(password, ct);
        // One after the other: the transaction of the source keeps the snapshot for both.
        await PgDump.RunAsync(PgDump.Data(_server, new DbCredential(role, password), db, source.Snapshot, dumpFile), ct);
        await beside(source);
        return dumpFile;
    }

    private Task<PostgresSource> OpenSourceAsync(string password, CancellationToken ct)
    {
        var credential = new DbCredential(role, password);
        return PostgresSource.OpenAsync(_server, credential, db,
            schema ?? ((c, snapshot, token) => PgDump.RunAsync(PgDump.Schema(_server, c, db, snapshot), token)), ct);
    }
}

/// <summary>Reads a database at one moment, in one read-only transaction whose snapshot pg_dump shares.</summary>
public sealed class PostgresSource : IListSource
{
    private const int LargeObjectChunk = 1024 * 1024;
    private readonly NpgsqlConnection _c;
    private readonly Func<CancellationToken, Task<string>> _schema;

    private PostgresSource(NpgsqlConnection c, string snapshot, Func<CancellationToken, Task<string>> schema) => (_c, Snapshot, _schema) = (c, snapshot, schema);

    public string Snapshot { get; }

    public static async Task<PostgresSource> OpenAsync(DbEndpoint server, DbCredential credential, string db,
        Func<DbCredential, string, CancellationToken, Task<string>> schema, CancellationToken ct)
    {
        var c = await MoveSession.OpenAsync(server, credential, db, ct);
        try
        {
            await MoveSession.ExecuteAsync(c, ListSql.Settings, ct);
            await MoveSession.ExecuteAsync(c, "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY", ct);
            var snapshot = await MoveSession.ScalarAsync<string>(c, "SELECT pg_export_snapshot()", ct);
            return new PostgresSource(c, snapshot, token => schema(credential, snapshot, token));
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
    }

    public Task<IReadOnlyList<TableShape>> TablesAsync(CancellationToken ct) => MoveSession.TablesAsync(_c, ct);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ExportAsync(TableShape table, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = await _c.BeginTextExportAsync(ListSql.Export(table, columns), ct);
        // The bytes as they come: decoded as text, a byte order mark at the start would vanish without a trace.
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await reader.BaseStream.ReadAsync(buffer, ct)) > 0)
        {
            yield return buffer.AsMemory(0, read);
        }
    }

    public async IAsyncEnumerable<StoredField> EncryptedAsync(TableShape table, string column, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var command = MoveSession.Command(_c, ListSql.Encrypted(table, column));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            yield return new StoredField(reader.GetFieldValue<string[]>(0), await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1));
        }
    }

    /// <summary>Asked from each sequence itself: the view pg_sequences hides the value of one that was set and not used yet.</summary>
    public async Task<IReadOnlyList<SequenceValue>> SequencesAsync(CancellationToken ct)
    {
        var sequences = new List<SequenceValue>();
        foreach (var name in await ListAsync(ListSql.Sequences, r => r.GetString(0), ct))
        {
            sequences.AddRange(await ListAsync($"SELECT last_value, is_called FROM {name}", r => new SequenceValue(name, r.GetInt64(0), r.GetBoolean(1)), ct));
        }
        return sequences;
    }

    public async Task<IReadOnlyList<uint>> LargeObjectsAsync(CancellationToken ct) => await ListAsync(ListSql.LargeObjects, r => r.GetFieldValue<uint>(0), ct);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> LargeObjectAsync(uint id, [EnumeratorCancellation] CancellationToken ct)
    {
        for (long offset = 0; ; offset += LargeObjectChunk)
        {
            var chunk = await MoveSession.ScalarAsync<byte[]>(_c, $"SELECT lo_get({id}::oid, {offset}, {LargeObjectChunk})", ct);
            yield return chunk;
            if (chunk.Length < LargeObjectChunk)
            {
                yield break;
            }
        }
    }

    public Task<string> SchemaAsync(CancellationToken ct) => _schema(ct);

    public ValueTask DisposeAsync() => _c.DisposeAsync();

    private async Task<List<T>> ListAsync<T>(string sql, Func<NpgsqlDataReader, T> row, CancellationToken ct)
    {
        var list = new List<T>();
        await using var command = MoveSession.Command(_c, sql);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(row(reader));
        }
        return list;
    }
}

/// <summary>Writes the fields into the loaded copy, in one transaction. Names come from the catalog of this database.</summary>
public sealed class PostgresFields(DbEndpoint server, DbCredential credential, string db) : IFieldWriter
{
    private readonly DbEndpoint _server = DbTls.ForMove(server);

    public async Task<IFieldWrite> BeginAsync(CancellationToken ct)
    {
        var c = await MoveSession.OpenAsync(_server, credential, db, ct);
        try
        {
            await MoveSession.ExecuteAsync(c, ListSql.Settings, ct); // the keys are read back in the formats they were written in
            await MoveSession.ExecuteAsync(c, "BEGIN", ct);
            return new Write(c, await MoveSession.TablesAsync(c, ct));
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
    }

    private sealed class Write(NpgsqlConnection c, IReadOnlyList<TableShape> tables) : IFieldWrite
    {
        public IReadOnlyList<TableShape> Tables => tables;

        public async Task<long> WriteAsync(TableShape table, ColumnShape column, IReadOnlyList<StoredField> fields, CancellationToken ct)
        {
            await using var command = MoveSession.Command(c, ListSql.Update(table, column.Name));
            for (var part = 0; part < table.Key.Count; part++)
            {
                command.Parameters.Add(Texts(fields.Select(f => (string?)f.Key[part])));
            }
            command.Parameters.Add(Texts(fields.Select(f => f.Value)));
            return await command.ExecuteNonQueryAsync(ct);
        }

        public Task CommitAsync(CancellationToken ct) => MoveSession.ExecuteAsync(c, "COMMIT", ct);

        /// <summary>The end of the session rolls back what was not committed.</summary>
        public ValueTask DisposeAsync() => c.DisposeAsync();

        private static NpgsqlParameter Texts(IEnumerable<string?> values) => new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };
    }
}

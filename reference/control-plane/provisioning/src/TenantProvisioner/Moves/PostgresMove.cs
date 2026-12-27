using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;

namespace TenantProvisioner.Moves;

/// <summary>Sessions of a move: writable although a database was frozen, and without the timeouts it may set. The names that
/// they use are the server's own: <see cref="Provisioner.OpenAsync"/> fixes the search path of every session.</summary>
internal static class MoveSession
{
    /// <summary>
    /// A Job that was killed with its node says no goodbye. With the server's own settings its session, and the lock of
    /// the move with it, can stay for two hours, and the next Pod waits while the tenant is stopped. So the server asks
    /// this side after 15 s of silence, and gives the session up 15 s later; also in the middle of a long statement.
    /// </summary>
    private const string Alive =
        "-c tcp_keepalives_idle=15 -c tcp_keepalives_interval=5 -c tcp_keepalives_count=3 -c tcp_user_timeout=30000 -c client_connection_check_interval=10000";

    public const string Options =
        $"-c default_transaction_read_only=off -c idle_session_timeout=0 -c idle_in_transaction_session_timeout=0 -c statement_timeout=0 {Alive}";

    /// <summary>
    /// PostgreSQL lets a role end its own sessions, and those of the roles that it is a member of: the owner is one of each
    /// login of its releases. It is asked only: the number is of those that were there. Whole names, given as values.
    /// </summary>
    public static async Task<long> EndOthersAsync(NpgsqlConnection c, string[] logins, CancellationToken ct)
    {
        await using var command = Command(c, "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE (usename = current_user OR usename = ANY (@logins::name[])) AND pid <> pg_backend_pid()");
        command.Parameters.Add(new NpgsqlParameter("logins", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = logins });
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public static Task<NpgsqlConnection> OpenAsync(DbEndpoint server, DbCredential credential, string db, CancellationToken ct) =>
        Provisioner.OpenAsync(server, credential.Username, credential.Password, db, ct, Options);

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
/// <param name="logins">The logins of the releases, whose sessions count as the tenant's own.</param>
public sealed class PostgresLogin(DbEndpoint server, string role, string db, TimeSpan wait = default, string[]? logins = null) : ITenantLogin
{
    /// <summary>The number of the lock, one for each database. Any number that no product uses.</summary>
    private const long Lock = 0x7465_6e61_6e74_6d76;

    public async Task<ILoginSession?> OpenAsync(string password, CancellationToken ct)
    {
        var end = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return new Session(await MoveSession.OpenAsync(server, new DbCredential(role, password), db, ct), role, logins ?? []);
            }
            catch (PostgresException e) when (DbTls.Says(server, e, PostgresErrorCodes.InvalidPassword))
            {
                return null;
            }
            catch (Exception e) when (DateTime.UtcNow < end && Provisioner.NotYet(e)) // a resumed role that may not log in yet
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    /// <summary>The one lock of a move in this database: a stop, its end, a load and the acceptance all take it.</summary>
    internal static async Task TakeLockAsync(NpgsqlConnection c, CancellationToken ct)
    {
        while (!await MoveSession.ScalarAsync<bool>(c, $"SELECT pg_try_advisory_lock({Lock})", ct))
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private sealed class Session(NpgsqlConnection c, string role, string[] logins) : ILoginSession
    {
        public Task LockAsync(CancellationToken ct) => TakeLockAsync(c, ct);

        /// <summary>A verifier has no character that a string literal could end with, and ALTER ROLE takes no parameters.</summary>
        public Task SetPasswordAsync(string password, CancellationToken ct) =>
            MoveSession.ExecuteAsync(c, $"ALTER ROLE CURRENT_USER PASSWORD '{ScramVerifier.Of(password)}'", ct);

        public Task<long> EndOwnSessionsAsync(CancellationToken ct) => MoveSession.EndOthersAsync(c, logins, ct);

        public async Task<IReadOnlyList<string>> OpenLoginsAsync(CancellationToken ct)
        {
            var open = new List<string>();
            await using var command = MoveSession.Command(c, "SELECT rolname::text FROM pg_roles WHERE rolcanlogin AND starts_with(rolname::text, current_user::text) ORDER BY 1");
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) is var name && LoginNames.Release(role, name) is not null)
                {
                    open.Add(name);
                }
            }
            return open;
        }

        /// <summary>Sessions of other roles show no backend_type to this one, so a process of the server is told by its missing role.</summary>
        public Task<long> OtherSessionsAsync(CancellationToken ct) => MoveSession.ScalarAsync<long>(c,
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usesysid IS NOT NULL AND pid <> pg_backend_pid()", ct);

        public ValueTask DisposeAsync() => c.DisposeAsync();
    }
}

/// <summary>A tenant's database for lists and dumps. <paramref name="schema"/> is pg_dump, or a stand-in in tests.</summary>
public sealed class PostgresData(DbEndpoint server, string role, string db, string tool, Func<DbCredential, string, CancellationToken, Task<string>>? schema = null) : ITenantData
{
    public async Task<IListSource> OpenAsync(string password, CancellationToken ct) => await PostgresSource.OpenAsync(server, new DbCredential(role, password), db, tool,
        schema ?? ((credential, snapshot, token) => PgTools.TextAsync(PgTools.Schema(server, credential, db, snapshot), token)), ct);

    public Task DumpAsync(string password, string snapshot, Func<Stream, CancellationToken, Task> to, CancellationToken ct) =>
        PgTools.RunAsync(PgTools.Dump(server, new DbCredential(role, password), db, snapshot), null, to, ct);
}

/// <summary>Reads a database at one moment, in one read-only transaction whose snapshot pg_dump shares.</summary>
public sealed class PostgresSource : IListSource
{
    private const int LargeObjectChunk = 1024 * 1024;
    private readonly NpgsqlConnection _c;
    private readonly Func<CancellationToken, Task<string>> _schema;

    private PostgresSource(NpgsqlConnection c, string snapshot, string tool, Func<CancellationToken, Task<string>> schema) => (_c, Snapshot, Tool, _schema) = (c, snapshot, tool, schema);

    public string Snapshot { get; }

    public string Tool { get; }

    public static async Task<PostgresSource> OpenAsync(DbEndpoint server, DbCredential credential, string db, string tool,
        Func<DbCredential, string, CancellationToken, Task<string>> schema, CancellationToken ct)
    {
        var c = await MoveSession.OpenAsync(server, credential, db, ct);
        try
        {
            await MoveSession.ExecuteAsync(c, ListSql.Settings, ct);
            await MoveSession.ExecuteAsync(c, "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY", ct);
            var snapshot = await MoveSession.ScalarAsync<string>(c, "SELECT pg_export_snapshot()", ct);
            return new PostgresSource(c, snapshot, tool, token => schema(credential, snapshot, token));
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

    public async Task<IReadOnlyList<string>> SettingsAsync(CancellationToken ct) => await ListAsync(ListSql.DatabaseSettings, r => r.GetString(0), ct);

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
    public async Task<IFieldWrite> BeginAsync(CancellationToken ct)
    {
        var c = await MoveSession.OpenAsync(server, credential, db, ct);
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
        private readonly List<string> _switchOn = [];
        private readonly HashSet<string> _quiet = [];

        public IReadOnlyList<TableShape> Tables => tables;

        public async Task<long> WriteAsync(TableShape table, ColumnShape column, IReadOnlyList<StoredField> fields, CancellationToken ct)
        {
            await SwitchOffTriggersAsync(table, ct);
            await using var command = MoveSession.Command(c, ListSql.Update(table, column.Name));
            for (var part = 0; part < table.Key.Count; part++)
            {
                command.Parameters.Add(Texts(fields.Select(f => (string?)f.Key[part])));
            }
            command.Parameters.Add(Texts(fields.Select(f => f.Value)));
            return await command.ExecuteNonQueryAsync(ct);
        }

        public async Task CommitAsync(CancellationToken ct)
        {
            foreach (var sql in _switchOn)
            {
                await MoveSession.ExecuteAsync(c, sql, ct);
            }
            await MoveSession.ExecuteAsync(c, "COMMIT", ct);
        }

        /// <summary>
        /// A trigger on UPDATE would change what was loaded, a time of change for one, and it is code of the tenant.
        /// Each that is on is switched off, and gets its state back in the same transaction.
        /// </summary>
        private async Task SwitchOffTriggersAsync(TableShape table, CancellationToken ct)
        {
            if (!_quiet.Add(table.Name))
            {
                return;
            }
            var off = new List<string>();
            await using (var command = MoveSession.Command(c, ListSql.Triggers))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = table.Name, NpgsqlDbType = NpgsqlDbType.Text });
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    off.Add($"ALTER TABLE ONLY {table.Name} DISABLE TRIGGER {reader.GetString(0)}");
                    _switchOn.Add($"ALTER TABLE ONLY {table.Name} {reader.GetString(1)} TRIGGER {reader.GetString(0)}");
                }
            }
            foreach (var sql in off)
            {
                await MoveSession.ExecuteAsync(c, sql, ct);
            }
        }

        /// <summary>The end of the session rolls back what was not committed.</summary>
        public ValueTask DisposeAsync() => c.DisposeAsync();

        private static NpgsqlParameter Texts(IEnumerable<string?> values) => new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };
    }
}

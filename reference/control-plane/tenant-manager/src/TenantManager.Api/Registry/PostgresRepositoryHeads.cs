using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Registry;

public sealed class PostgresRepositoryHeads(NpgsqlDataSource dataSource) : IRepositoryHeads
{
    /// <summary>
    /// The numbers that PostgreSQL gave to the two tables which the row speaks of. A dump that is restored over
    /// one of them makes a new table with a new number, and the row, whether it stayed or came along, counts no more.
    /// </summary>
    private const string Tables = "('tenants'::regclass::oid || ' ' || 'tenant_events'::regclass::oid)";

    /// <summary>How long the first of the two votes for a head waits for the second one.</summary>
    private const string VoteCounts = "1 hour";

    private const string EverCommitted = "EXISTS (SELECT 1 FROM tenant_events WHERE commit_sha IS NOT NULL)";

    public async Task<string?> WhyNotAsync(string? head, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT h.single IS NOT NULL, h.last_head, h.pending_heads, {EverCommitted} FROM (SELECT 1) one LEFT JOIN repository_head h ON h.tables = {Tables}");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var row = reader.GetBoolean(0) ? new RecordedHead(reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetFieldValue<string[]>(2)) : null;
        return RecordedHead.WhyNot(row, reader.GetBoolean(3), head);
    }

    public async Task<bool> AboutToPushAsync(string? head, string commit, CancellationToken ct)
    {
        // The rule again, in the statement that writes: another instance may have moved the row since it was read.
        // Without a row only the first commit of all may pass.
        await using var command = dataSource.CreateCommand($"""
            INSERT INTO repository_head AS h (tables, last_head, pending_heads)
            SELECT {Tables}, @head, ARRAY[@commit] WHERE EXISTS (SELECT 1 FROM repository_head) OR (@head IS NULL AND NOT {EverCommitted})
            ON CONFLICT (single) DO UPDATE SET tables = {Tables}, last_head = @head, pending_heads =
                CASE WHEN h.tables = {Tables} AND h.last_head IS NOT DISTINCT FROM @head
                     THEN (h.pending_heads || @commit)[greatest(cardinality(h.pending_heads) - 98, 1):] ELSE ARRAY[@commit] END, asked_head = NULL
             WHERE CASE WHEN h.tables = {Tables} THEN h.last_head IS NOT DISTINCT FROM @head OR @head = ANY (h.pending_heads)
                        ELSE @head IS NULL AND NOT {EverCommitted} END
            """);
        command.Parameters.Add(PostgresTenantRegistry.Text("head", head));
        command.Parameters.Add(PostgresTenantRegistry.Text("commit", commit));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> ConfirmAsync(string head, Audit audit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // The first call only leaves the question; a row that was not there, or not valid, stays so. The second
        // one counts for the same head, from another person, on the same tables, within the hour. Else it is a first one.
        const string second = $"(h.asked_head = @head AND h.asked_by <> @by AND h.asked_tables = {Tables} AND h.asked_at > now() - interval '{VoteCounts}')";
        await using var command = new NpgsqlCommand($"""
            INSERT INTO repository_head AS h (tables, asked_head, asked_by, asked_tables, asked_at) VALUES ('', @head, @by, {Tables}, now())
            ON CONFLICT (single) DO UPDATE SET
                tables = CASE WHEN {second} THEN {Tables} ELSE h.tables END,
                last_head = CASE WHEN {second} THEN @head ELSE h.last_head END,
                pending_heads = CASE WHEN {second} THEN ARRAY[]::text[] ELSE h.pending_heads END,
                asked_head = CASE WHEN {second} THEN NULL ELSE @head END,
                asked_by = @by, asked_tables = {Tables}, asked_at = now()
            RETURNING h.asked_head IS NULL
            """, connection, tx);
        command.Parameters.Add(PostgresTenantRegistry.Text("head", head));
        command.Parameters.Add(PostgresTenantRegistry.Text("by", audit.Subject));
        var confirmed = (bool)(await command.ExecuteScalarAsync(ct))!;
        await using var evt = new NpgsqlCommand("""
            INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, commit_sha, outcome) VALUES ('-', 0, @kind, @by, @request, @head, 'accepted')
            """, connection, tx);
        evt.Parameters.AddWithValue("kind", confirmed ? EventKinds.HeadConfirmed : EventKinds.HeadConfirmationAsked);
        evt.Parameters.AddWithValue("by", audit.Subject);
        evt.Parameters.AddWithValue("request", audit.RequestId);
        evt.Parameters.AddWithValue("head", head);
        await evt.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return confirmed;
    }

    /// <summary>The end of a recovery: registry and repository agree, and this head, or an empty repository, is the recorded one.</summary>
    public async Task AcceptAsync(string? head, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"""
            INSERT INTO repository_head (tables, last_head) VALUES ({Tables}, @head) ON CONFLICT (single) DO UPDATE
               SET tables = EXCLUDED.tables, last_head = EXCLUDED.last_head, pending_heads = ARRAY[]::text[], asked_head = NULL
            """);
        command.Parameters.Add(PostgresTenantRegistry.Text("head", head));
        await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>One advisory lock of the registry's database, on a connection of its own, for as long as this object lives.</summary>
internal sealed class WritersLock(NpgsqlConnection connection, bool shared) : IAsyncDisposable
{
    private const long Id = 712002;

    /// <summary>Null when it is not free in this mode. It never waits.</summary>
    public static async Task<WritersLock?> TryTakeAsync(NpgsqlDataSource dataSource, bool shared, CancellationToken ct)
    {
        var connection = await dataSource.OpenConnectionAsync(ct);
        try
        {
            // An instance that vanished with its machine must not keep the lock for the two hours of the default.
            await using (var alive = new NpgsqlCommand("SET tcp_keepalives_idle = 10; SET tcp_keepalives_interval = 5; SET tcp_keepalives_count = 3", connection))
            {
                await alive.ExecuteNonQueryAsync(ct);
            }
            await using var take = new NpgsqlCommand($"SELECT pg_try_advisory_lock{(shared ? "_shared" : "")}({Id})", connection);
            if ((bool)(await take.ExecuteScalarAsync(ct))!)
            {
                return new WritersLock(connection, shared);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return null;
    }

    /// <summary>The lock goes with its session: it is held while the session answers.</summary>
    public async Task<bool> AnswersAsync(CancellationToken ct)
    {
        try
        {
            await using var ping = new NpgsqlCommand("SELECT 1", connection);
            await ping.ExecuteScalarAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Given back by name: a pooled connection keeps its session, and the lock with it.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var give = new NpgsqlCommand($"SELECT pg_advisory_unlock{(shared ? "_shared" : "")}({Id})", connection);
            await give.ExecuteScalarAsync();
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            // The session has ended, and the lock with it.
        }
        await connection.DisposeAsync();
    }
}

public sealed class PostgresWriterLease(NpgsqlDataSource dataSource) : IWriterLease, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WritersLock? _lock;

    public async Task<bool> HeldAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_lock is not null && !await _lock.AnswersAsync(ct))
            {
                await _lock.DisposeAsync();
                _lock = null;
            }
            _lock ??= await WritersLock.TryTakeAsync(dataSource, shared: true, ct);
            return _lock is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_lock is not null)
        {
            await _lock.DisposeAsync();
        }
        _gate.Dispose();
    }
}

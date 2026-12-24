using System.Text.Json.Nodes;
using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Registry;

public sealed class PostgresCommitLog(NpgsqlDataSource dataSource) : ICommitLog
{
    /// <summary>The event of a head that a recovery accepted belongs to no tenant: no id looks like this.</summary>
    private const string NoTenant = "-";

    public async Task<IReadOnlyList<string>> DisagreeingAsync(CancellationToken ct)
    {
        // One statement, so one moment of both tables. A tenant without a row, which a recovery has seen and
        // left without one, is settled by the head that it accepted.
        await using var command = dataSource.CreateCommand("""
            SELECT coalesce(t.id, e.tenant_id)
              FROM tenants t
              FULL JOIN (SELECT DISTINCT ON (tenant_id) tenant_id, id, commit_sha FROM tenant_events
                          WHERE kind = @pushing ORDER BY tenant_id, id DESC) e ON e.tenant_id = t.id
             WHERE t.pushed_sha IS DISTINCT FROM e.commit_sha
               AND NOT (t.id IS NULL AND e.id < coalesce((SELECT max(id) FROM tenant_events WHERE kind = @accepted), 0))
             ORDER BY 1
            """);
        command.Parameters.AddWithValue("pushing", EventKinds.Pushing);
        command.Parameters.AddWithValue("accepted", EventKinds.HeadAccepted);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    public async Task<IReadOnlySet<string>> KnownAsync(IReadOnlyList<string> shas, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT DISTINCT commit_sha FROM tenant_events WHERE commit_sha = ANY (@shas)");
        command.Parameters.AddWithValue("shas", shas.ToArray());
        var known = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            known.Add(reader.GetString(0));
        }
        return known;
    }

    public async Task<bool> KnowsAnyAsync(CancellationToken ct)
    {
        // Not those that were about to be pushed: a first push that failed never made the repository anything but empty.
        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM tenant_events WHERE commit_sha IS NOT NULL AND kind <> @pushing AND commit_sha <> @empty
               AND id > coalesce((SELECT max(id) FROM tenant_events WHERE commit_sha = @empty), 0))
            """);
        command.Parameters.AddWithValue("pushing", EventKinds.Pushing);
        command.Parameters.AddWithValue("empty", RepositoryTimeline.EmptyAccepted);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task RecordAsync(string tenantId, string sha, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        int generation;
        await using (var row = new NpgsqlCommand("UPDATE tenants SET pushed_sha = @sha WHERE id = @id RETURNING generation", connection, tx))
        {
            row.Parameters.AddWithValue("sha", sha);
            row.Parameters.AddWithValue("id", tenantId);
            generation = await row.ExecuteScalarAsync(ct) is int g ? g : throw new InvalidOperationException($"no row of {tenantId}: a commit for it is not pushed");
        }
        await InsertAsync(connection, tx, tenantId, generation, EventKinds.Pushing, sha, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>A completed recovery has made the registry and this head agree: a normal instance may go on from it.</summary>
    public async Task AcceptHeadAsync(string sha, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var rows = new NpgsqlCommand("""
            WITH last AS (SELECT t.id, (SELECT e.commit_sha FROM tenant_events e WHERE e.tenant_id = t.id AND e.kind = @pushing ORDER BY e.id DESC LIMIT 1) AS sha FROM tenants t)
            UPDATE tenants t SET pushed_sha = last.sha FROM last WHERE last.id = t.id AND t.pushed_sha IS DISTINCT FROM last.sha
            """, connection, tx))
        {
            rows.Parameters.AddWithValue("pushing", EventKinds.Pushing);
            await rows.ExecuteNonQueryAsync(ct);
        }
        await InsertAsync(connection, tx, NoTenant, 0, EventKinds.HeadAccepted, sha, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string tenantId, int generation, string kind, string sha, CancellationToken ct) =>
        await PostgresTenantRegistry.InsertEvent(connection, tx, tenantId, generation, kind, sha, (JsonObject?)null, ct);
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
    private int _term;

    public async Task<int?> TermAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_lock is not null && !await _lock.AnswersAsync(ct))
            {
                await _lock.DisposeAsync();
                _lock = null;
            }
            if (_lock is null)
            {
                _lock = await WritersLock.TryTakeAsync(dataSource, shared: true, ct);
                _term++;
            }
            return _lock is null ? null : _term;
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

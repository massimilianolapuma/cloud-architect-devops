using Npgsql;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Registry;

public sealed class PostgresCommitLog(NpgsqlDataSource dataSource) : ICommitLog
{
    public async Task<bool> KnowsAsync(string sha, CancellationToken ct)
    {
        // The events too: they name the commits of the versions that did not record them.
        await using var command = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM repository_commits WHERE sha = @sha) OR EXISTS (SELECT 1 FROM tenant_events WHERE commit_sha = @sha)");
        command.Parameters.AddWithValue("sha", sha);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<bool> KnowsAnyAsync(CancellationToken ct)
    {
        // The events only: a commit recorded before a first push that failed was never there.
        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM tenant_events WHERE commit_sha IS NOT NULL
               AND at > coalesce((SELECT recorded_at FROM repository_commits WHERE sha = @empty), '-infinity'))
            """);
        command.Parameters.AddWithValue("empty", RepositoryTimeline.EmptyAccepted);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task RecordAsync(IReadOnlyList<string> shas, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("INSERT INTO repository_commits (sha) SELECT unnest(@shas) ON CONFLICT (sha) DO UPDATE SET recorded_at = now()");
        command.Parameters.AddWithValue("shas", shas.ToArray());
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

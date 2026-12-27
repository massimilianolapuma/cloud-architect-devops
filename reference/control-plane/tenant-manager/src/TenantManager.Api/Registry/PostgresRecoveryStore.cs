using System.Data;
using Npgsql;
using TenantManager.Api.Domain;

namespace TenantManager.Api.Registry;

/// <summary>
/// The registry for the comparison after a disaster. It writes only a row that is as it was read: under the
/// row's lock it reads the row again, with its waiting outbox entries and its newest event, and compares.
/// </summary>
public sealed class PostgresRecoveryStore(NpgsqlDataSource dataSource, TimeProvider clock) : IRecoveryStore
{
    public async Task<IReadOnlyList<RegistryRow>> SnapshotAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var rows = await ReadAsync(connection, tx, null, ct);
        await tx.RollbackAsync(ct); // it only read
        return rows;
    }

    public async Task<bool> WriteAsync(RegistryRow? asRead, RowChange change, CancellationToken ct)
    {
        var t = change.Wanted;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM tenants WHERE id = @id FOR UPDATE", connection, tx))
        {
            lockRow.Parameters.AddWithValue("id", t.Id);
            await lockRow.ExecuteScalarAsync(ct);
        }
        var now = (await ReadAsync(connection, tx, t.Id, ct)).SingleOrDefault();
        if (now?.Fingerprint != asRead?.Fingerprint)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        if (HubMove.WouldDrop(asRead?.Tenant.HubMove, t.HubMove) is { } lost)
        {
            throw new InvalidOperationException($"{t.Id}: {lost}");
        }
        // With no row to lock, another request may insert it meanwhile: then this insert writes nothing.
        await using (var write = new NpgsqlCommand(asRead is null
            ? $"""
              INSERT INTO tenants ({PostgresTenantRegistry.Columns})
              VALUES (@id, @display_name, @env, @tier, @cluster, @state, @generation, @now, @phase, @applied, @purge, @held, @held_reason, @ring, @class,
                      @mark, @mark_since, @mark_reason, @not_before, @withdrawal_by, 1, @data_gone, @hub_move, @product_waits, @logins, @logins_leave, @logins_request)
              ON CONFLICT (id) DO NOTHING
              """
            : """
              UPDATE tenants SET display_name = @display_name, env = @env, tier = @tier, cluster = @cluster, state = @state, generation = @generation,
                     updated_at = @now, move_phase = @phase, product_waits = @product_waits, suspension_applied_at = @applied, purge_after = @purge, held_since = @held, held_reason = @held_reason,
                     ring = @ring, class = @class, purge_held_generation = @mark, purge_held_since = @mark_since, purge_held_reason = @mark_reason,
                     purge_not_before = @not_before, purge_withdrawal_by = @withdrawal_by, data_gone = @data_gone, hub_move = @hub_move, logins = @logins, logins_leave = @logins_leave, logins_request = @logins_request
               WHERE id = @id
              """, connection, tx))
        {
            write.Parameters.AddWithValue("id", t.Id);
            write.Parameters.AddWithValue("display_name", t.DisplayName);
            write.Parameters.AddWithValue("env", t.Env);
            write.Parameters.AddWithValue("tier", t.Tier);
            write.Parameters.AddWithValue("cluster", t.Cluster);
            write.Parameters.AddWithValue("state", t.State);
            write.Parameters.AddWithValue("generation", t.Generation);
            write.Parameters.AddWithValue("now", clock.GetUtcNow());
            write.Parameters.Add(PostgresTenantRegistry.Text("phase", t.MovePhase));
            write.Parameters.Add(PostgresTenantRegistry.Time("applied", t.SuspensionAppliedAt));
            write.Parameters.Add(PostgresTenantRegistry.Time("purge", t.PurgeAfter));
            write.Parameters.Add(PostgresTenantRegistry.Time("held", t.HeldSince));
            write.Parameters.Add(PostgresTenantRegistry.Text("held_reason", t.HeldReason));
            write.Parameters.AddWithValue("ring", t.Ring);
            write.Parameters.AddWithValue("class", t.Class);
            write.Parameters.AddWithValue("product_waits", t.ProductWaits);
            PostgresTenantRegistry.AddMark(write, t);
            if (await write.ExecuteNonQueryAsync(ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
        }
        await using (var close = new NpgsqlCommand("UPDATE outbox SET processed_at = now() WHERE tenant_id = @id AND processed_at IS NULL", connection, tx))
        {
            close.Parameters.AddWithValue("id", t.Id);
            await close.ExecuteNonQueryAsync(ct);
        }
        await PostgresTenantRegistry.InsertEvent(connection, tx, t.Id, t.Generation, change.EventKind, null, change.Detail, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public Task AcceptHeadAsync(string? head, CancellationToken ct) => new PostgresRepositoryHeads(dataSource).AcceptAsync(head, ct);

    public async Task<IReadOnlySet<string>> ClosedIdsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT DISTINCT tenant_id FROM tenant_events WHERE kind = @kind");
        command.Parameters.AddWithValue("kind", EventKinds.IdClosed);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    public Task<IReadOnlyDictionary<string, string>> PapersAsync(CancellationToken ct) => new PostgresMovePapers(dataSource).AllAsync(ct);

    public Task<string?> RecordStoreHeadAsync(CancellationToken ct) => new PostgresRecordStoreHeads(dataSource).LastAsync(ct);

    public Task AcceptRecordStoreHeadAsync(string? head, CancellationToken ct) => new PostgresRecordStoreHeads(dataSource).AcceptAsync(head, ct);

    public async Task<IAsyncDisposable?> WithoutWritersAsync(CancellationToken ct)
    {
        // A command that was killed a moment ago holds it until the server sees its connection end.
        for (var attempt = 0; ; attempt++)
        {
            var alone = await WritersLock.TryTakeAsync(dataSource, shared: false, ct);
            if (alone is not null || attempt == 5)
            {
                return alone;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>The rows, or one of them, each with its entries that wait and its events.</summary>
    private static async Task<IReadOnlyList<RegistryRow>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string? id, CancellationToken ct)
    {
        var tenants = new List<Tenant>();
        await using (var rows = new NpgsqlCommand(
            $"SELECT {PostgresTenantRegistry.Columns} FROM tenants WHERE @id IS NULL OR id = @id ORDER BY id COLLATE \"C\"", connection, tx))
        {
            rows.Parameters.Add(PostgresTenantRegistry.Text("id", id));
            await using var reader = await rows.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                tenants.Add(PostgresTenantRegistry.Map(reader));
            }
        }
        var waiting = new List<(string Tenant, long Id)>();
        await using (var outbox = new NpgsqlCommand(
            "SELECT tenant_id, id FROM outbox WHERE processed_at IS NULL AND (@id IS NULL OR tenant_id = @id) ORDER BY id", connection, tx))
        {
            outbox.Parameters.Add(PostgresTenantRegistry.Text("id", id));
            await using var reader = await outbox.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                waiting.Add((reader.GetString(0), reader.GetInt64(1)));
            }
        }
        var events = new List<(string Tenant, long Id, int Generation, string Kind, string Subject, string? Incident, int? OldKeys, bool Marks, DateTimeOffset At)>();
        await using (var log = new NpgsqlCommand(
            """
            SELECT tenant_id, id, generation, kind, subject, detail->>'incident', (detail->>'oldKeysOfGeneration')::int, detail->>'data' IS NOT NULL, at
              FROM tenant_events WHERE @id IS NULL OR tenant_id = @id ORDER BY id DESC
            """, connection, tx))
        {
            log.Parameters.Add(PostgresTenantRegistry.Text("id", id));
            await using var reader = await log.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                events.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetBoolean(7), reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }
        var waitingOf = waiting.ToLookup(w => w.Tenant, w => w.Id, StringComparer.Ordinal);
        var eventsOf = events.ToLookup(e => e.Tenant, StringComparer.Ordinal);
        IReadOnlyList<(string Kind, string Subject)> HistoryOf(Tenant t) => eventsOf[t.Id].Where(e => e.Generation == t.Generation).Select(e => (e.Kind, e.Subject)).ToList();
        return tenants.Select(t => new RegistryRow(t,
            TenantRules.OriginOf(t, HistoryOf(t)),
            waitingOf[t.Id].ToList(),
            eventsOf[t.Id].Select(e => e.Id).FirstOrDefault(),
            eventsOf[t.Id].Where(e => e.Incident is not null && e.OldKeys is not null).Select(e => (e.Incident!, e.OldKeys!.Value)).Reverse().ToList())
        {
            Data = DataRecord.Of(eventsOf[t.Id].Where(e => e.Generation == t.Generation).Reverse().Select(e => (e.Kind, e.Incident, e.Marks, e.At)))
                with { RestoredBy = TenantRules.RestoredBy(HistoryOf(t)) },
        }).ToList();
    }
}

/// <summary>The registry of the command, opened once the call and the settings are known to be good, and closed with it.</summary>
public sealed class LazyDataSource : IAsyncDisposable
{
    private NpgsqlDataSource? _dataSource;

    public IRecoveryStore Open(string connectionString)
    {
        if (connectionString.Length == 0)
        {
            throw new InvalidOperationException("ConnectionStrings:Registry is not set");
        }
        _dataSource = NpgsqlDataSource.Create(connectionString);
        return new PostgresRecoveryStore(_dataSource, TimeProvider.System);
    }

    public ValueTask DisposeAsync() => _dataSource?.DisposeAsync() ?? ValueTask.CompletedTask;
}

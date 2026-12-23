using System.Text.Json.Nodes;
using Npgsql;
using TenantManager.Api.Domain;

namespace TenantManager.Api.Registry;

/// <summary>
/// The registry on PostgreSQL. Onboarding is one <c>INSERT ... ON CONFLICT</c>:
/// the 409 comes from the conflict that updates no row, never from a read before
/// the insert. Other changes lock the row, decide with <see cref="TenantRules"/>
/// and write row, event and outbox entry in the same transaction.
/// </summary>
public sealed class PostgresTenantRegistry(NpgsqlDataSource dataSource, TimeProvider clock) : ITenantRegistry, ILifecycleStore
{
    private const string ServiceSubject = "tenant-manager";
    private const string Columns = "id, display_name, env, tier, cluster, state, generation, updated_at, move_phase";

    public async Task<RegistryResult> OnboardAsync(NewTenant tenant, Audit audit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // A new id inserts generation 1. An id whose row is 'deleted' is onboarded
        // again with generation + 1. Any other existing row is a conflict: the
        // WHERE leaves it untouched and RETURNING gives no row. Two concurrent
        // requests for a deleted id serialize on the row lock; the second sees
        // state 'provisioning' and gets no row.
        await using var upsert = new NpgsqlCommand(
            $"""
            INSERT INTO tenants ({Columns})
            VALUES (@id, @display_name, @env, @tier, @cluster, 'provisioning', 1, @now, NULL)
            ON CONFLICT (id) DO UPDATE
               SET display_name = EXCLUDED.display_name,
                   env          = EXCLUDED.env,
                   tier         = EXCLUDED.tier,
                   cluster      = EXCLUDED.cluster,
                   state        = 'provisioning',
                   generation   = tenants.generation + 1,
                   updated_at   = EXCLUDED.updated_at,
                   move_phase   = NULL
             WHERE tenants.state = 'deleted'
            RETURNING {Columns}
            """, connection, tx);
        upsert.Parameters.AddWithValue("id", tenant.Id);
        upsert.Parameters.AddWithValue("display_name", tenant.DisplayName);
        upsert.Parameters.AddWithValue("env", tenant.Env);
        upsert.Parameters.AddWithValue("tier", tenant.Tier);
        upsert.Parameters.AddWithValue("cluster", tenant.Cluster);
        upsert.Parameters.AddWithValue("now", clock.GetUtcNow());

        var row = await ReadSingle(upsert, ct);
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return RegistryResult.Conflict("tenant id exists");
        }

        await Record(connection, tx, row, EventKinds.Onboard, audit, OutboxKinds.Onboard, ct);
        await tx.CommitAsync(ct);
        return RegistryResult.Accepted(row);
    }

    public async Task<Tenant?> GetAsync(string id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM tenants WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadSingle(command, ct);
    }

    public async Task<IReadOnlyList<Tenant>> ListAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM tenants ORDER BY id COLLATE \"C\"");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<Tenant>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(Map(reader));
        }
        return list;
    }

    public Task<RegistryResult> ChangeTierAsync(string id, string tier, string targetCluster, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, _) => TenantRules.ChangeTier(t, tier, targetCluster), tier, ct);

    public Task<RegistryResult> RequestOffboardingAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.RequestOffboarding(
            t, TenantRules.OpenRequestSubject(h), TenantRules.SuspendedByOperator(h)), null, ct);

    public Task<RegistryResult> ApproveOffboardingAsync(string id, Audit audit, int graceDays, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.ApproveOffboarding(
            t, TenantRules.OpenRequestSubject(h), audit.Subject, graceDays), null, ct);

    public Task<RegistryResult> SuspendAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, _) => TenantRules.Suspend(t), null, ct);

    public Task<RegistryResult> ResumeAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.Resume(t, TenantRules.SuspendedByOperator(h)), null, ct);

    private async Task<RegistryResult> Apply(
        string id, Audit audit, Func<Tenant?, IReadOnlyList<(string Kind, string Subject)>, Decision> decide,
        string? newTier, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using var select = new NpgsqlCommand($"SELECT {Columns} FROM tenants WHERE id = @id FOR UPDATE", connection, tx);
        select.Parameters.AddWithValue("id", id);
        var current = await ReadSingle(select, ct);
        var history = current is null ? [] : await History(connection, tx, current, ct);

        var decision = decide(current, history);
        if (decision.Kind != ResultKind.Accepted)
        {
            await tx.RollbackAsync(ct);
            return new RegistryResult(decision.Kind, current, decision.Reason);
        }

        var updated = current! with
        {
            Tier = newTier ?? current.Tier,
            State = decision.NewState ?? current.State,
            UpdatedAt = clock.GetUtcNow(),
            MovePhase = decision.NewMovePhase ?? current.MovePhase,
        };
        await using (var update = new NpgsqlCommand(
            "UPDATE tenants SET tier = @tier, state = @state, updated_at = @now, move_phase = @phase WHERE id = @id", connection, tx))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("tier", updated.Tier);
            update.Parameters.AddWithValue("state", updated.State);
            update.Parameters.AddWithValue("now", updated.UpdatedAt);
            update.Parameters.AddWithValue("phase", (object?)updated.MovePhase ?? DBNull.Value);
            await update.ExecuteNonQueryAsync(ct);
        }

        await Record(connection, tx, updated, decision.EventKind!, audit, decision.OutboxKind, ct);
        await tx.CommitAsync(ct);
        return RegistryResult.Accepted(updated);
    }

    /// <summary>The events of the tenant's current generation, newest first.</summary>
    private static async Task<IReadOnlyList<(string Kind, string Subject)>> History(
        NpgsqlConnection connection, NpgsqlTransaction tx, Tenant tenant, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT kind, subject FROM tenant_events
             WHERE tenant_id = @id AND generation = @generation
             ORDER BY id DESC
            """, connection, tx);
        command.Parameters.AddWithValue("id", tenant.Id);
        command.Parameters.AddWithValue("generation", tenant.Generation);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var history = new List<(string, string)>();
        while (await reader.ReadAsync(ct))
        {
            history.Add((reader.GetString(0), reader.GetString(1)));
        }
        return history;
    }

    private static async Task Record(
        NpgsqlConnection connection, NpgsqlTransaction tx, Tenant tenant, string eventKind, Audit audit,
        string? outboxKind, CancellationToken ct)
    {
        await using (var evt = new NpgsqlCommand(
            """
            INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, outcome)
            VALUES (@id, @generation, @kind, @subject, @request_id, 'accepted')
            """, connection, tx))
        {
            evt.Parameters.AddWithValue("id", tenant.Id);
            evt.Parameters.AddWithValue("generation", tenant.Generation);
            evt.Parameters.AddWithValue("kind", eventKind);
            evt.Parameters.AddWithValue("subject", audit.Subject);
            evt.Parameters.AddWithValue("request_id", audit.RequestId);
            await evt.ExecuteNonQueryAsync(ct);
        }

        if (outboxKind is null)
        {
            return;
        }
        await using var outbox = new NpgsqlCommand(
            "INSERT INTO outbox (tenant_id, generation, kind) VALUES (@id, @generation, @kind)", connection, tx);
        outbox.Parameters.AddWithValue("id", tenant.Id);
        outbox.Parameters.AddWithValue("generation", tenant.Generation);
        outbox.Parameters.AddWithValue("kind", outboxKind);
        await outbox.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Tenant?> ReadSingle(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<bool> TransitionAsync(Tenant from, string toState, string? toMovePhase, string eventKind,
        string? outboxKind, string? commitSha, JsonObject? detail, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE tenants SET state = @to, move_phase = @to_phase, updated_at = @now
             WHERE id = @id AND generation = @generation AND state = @state
               AND move_phase IS NOT DISTINCT FROM @phase
            """, connection, tx))
        {
            update.Parameters.AddWithValue("id", from.Id);
            update.Parameters.AddWithValue("generation", from.Generation);
            update.Parameters.AddWithValue("state", from.State);
            update.Parameters.Add(new NpgsqlParameter<string?>("phase", from.MovePhase) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            update.Parameters.AddWithValue("to", toState);
            update.Parameters.Add(new NpgsqlParameter<string?>("to_phase", toMovePhase) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            update.Parameters.AddWithValue("now", clock.GetUtcNow());
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
        }
        await InsertEvent(connection, tx, from.Id, from.Generation, eventKind, commitSha, detail, ct);
        if (outboxKind is not null)
        {
            await using var outbox = new NpgsqlCommand(
                "INSERT INTO outbox (tenant_id, generation, kind) VALUES (@id, @generation, @kind)", connection, tx);
            outbox.Parameters.AddWithValue("id", from.Id);
            outbox.Parameters.AddWithValue("generation", from.Generation);
            outbox.Parameters.AddWithValue("kind", outboxKind);
            await outbox.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<long> RecordEventAsync(string tenantId, int generation, string kind, string? commitSha, JsonObject? detail, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await InsertEvent(connection, null, tenantId, generation, kind, commitSha, detail, ct);
    }

    public async Task<IReadOnlySet<string>> TenantsWithPendingOutboxAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT DISTINCT tenant_id FROM outbox WHERE processed_at IS NULL");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct))
        {
            set.Add(reader.GetString(0));
        }
        return set;
    }

    private static async Task<long> InsertEvent(NpgsqlConnection connection, NpgsqlTransaction? tx, string tenantId, int generation,
        string kind, string? commitSha, JsonObject? detail, CancellationToken ct)
    {
        await using var evt = new NpgsqlCommand(
            """
            INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, commit_sha, outcome, detail)
            VALUES (@id, @generation, @kind, @subject, @request, @sha, 'accepted', @detail::jsonb)
            RETURNING id
            """, connection, tx);
        evt.Parameters.AddWithValue("id", tenantId);
        evt.Parameters.AddWithValue("generation", generation);
        evt.Parameters.AddWithValue("kind", kind);
        evt.Parameters.AddWithValue("subject", ServiceSubject);
        evt.Parameters.AddWithValue("request", $"{ServiceSubject}-{Guid.NewGuid():N}");
        evt.Parameters.Add(new NpgsqlParameter<string?>("sha", commitSha) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        evt.Parameters.Add(new NpgsqlParameter<string?>("detail", detail?.ToJsonString()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        return (long)(await evt.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<TenantEvent>> EventsAsync(string id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, tenant_id, generation, kind, subject, request_id, at, commit_sha, outcome, detail::text
              FROM tenant_events WHERE tenant_id = @id ORDER BY id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<TenantEvent>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new TenantEvent(
                reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8), reader.IsDBNull(9) ? null : JsonNode.Parse(reader.GetString(9))!.AsObject()));
        }
        return list;
    }

    private static Tenant Map(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt32(6),
        r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetString(8));
}

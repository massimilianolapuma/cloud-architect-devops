using System.Text.Json;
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
public sealed class PostgresTenantRegistry(NpgsqlDataSource dataSource, TimeProvider clock, ProductLayout? layout = null) : ITenantRegistry, ILifecycleStore
{
    private const string ServiceSubject = "tenant-manager";
    internal const string Columns = "id, display_name, env, tier, cluster, state, generation, updated_at, move_phase, "
        + "suspension_applied_at, purge_after, held_since, held_reason, ring, class, purge_held_generation, purge_held_since, purge_held_reason, purge_not_before, purge_withdrawal_by, version, data_gone, hub_move, product_waits, logins, logins_leave, logins_request";

    private bool ProductApart => layout is { Apart: true };

    public async Task<RegistryResult> OnboardAsync(NewTenant tenant, Audit audit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // Held until the end: whoever signs the list of ids waits for this onboarding, or it waits and sees the list.
        var closing = await ReadClosing(connection, tx, "FOR SHARE", ct);
        if (TenantRules.WhyNotInsert(null, tenant.IdListsSeen, closing.Number) is { } closed)
        {
            await tx.RollbackAsync(ct);
            return RegistryResult.Conflict(closed);
        }

        // What a life that came from another hub left behind goes on with the id. The row is locked until the end.
        HubMove? before;
        await using (var select = new NpgsqlCommand($"SELECT {Columns} FROM tenants WHERE id = @id FOR UPDATE", connection, tx))
        {
            select.Parameters.AddWithValue("id", tenant.Id);
            before = (await ReadSingle(select, ct))?.HubMove;
        }

        // A new id inserts generation 1. An id whose row is 'deleted' is onboarded
        // again with generation + 1. Any other existing row is a conflict: the
        // WHERE leaves it untouched and RETURNING gives no row. Two concurrent
        // requests for a deleted id serialize on the row lock; the second sees
        // state 'provisioning' and gets no row. An id that departed to another
        // hub is never new again, also once its copy here is deleted.
        await using var upsert = new NpgsqlCommand(
            $"""
            INSERT INTO tenants ({Columns})
            VALUES (@id, @display_name, @env, @tier, @cluster, 'provisioning', 1, @now, NULL, NULL, NULL, NULL, NULL, @ring, @class, NULL, NULL, NULL, NULL, NULL, 1, NULL, NULL, @product_waits, NULL, NULL, NULL)
            ON CONFLICT (id) DO UPDATE
               SET display_name = EXCLUDED.display_name,
                   env          = EXCLUDED.env,
                   tier         = EXCLUDED.tier,
                   cluster      = EXCLUDED.cluster,
                   ring         = EXCLUDED.ring,
                   class        = EXCLUDED.class,
                   state        = 'provisioning',
                   generation   = tenants.generation + 1,
                   updated_at   = EXCLUDED.updated_at,
                   move_phase   = NULL,
                   suspension_applied_at = NULL, purge_after = NULL, held_since = NULL, held_reason = NULL, purge_not_before = NULL, purge_withdrawal_by = NULL,
                   data_gone = NULL, hub_move = @hub_move, product_waits = EXCLUDED.product_waits, logins = NULL, logins_leave = NULL, logins_request = NULL
             WHERE tenants.state = 'deleted' AND NOT COALESCE((tenants.hub_move->>'HasDeparted')::boolean, false)
            RETURNING {Columns}
            """, connection, tx);
        upsert.Parameters.AddWithValue("id", tenant.Id);
        upsert.Parameters.AddWithValue("display_name", tenant.DisplayName);
        upsert.Parameters.AddWithValue("env", tenant.Env);
        upsert.Parameters.AddWithValue("tier", tenant.Tier);
        upsert.Parameters.AddWithValue("cluster", tenant.Cluster);
        upsert.Parameters.AddWithValue("ring", tenant.Ring);
        upsert.Parameters.AddWithValue("class", tenant.Class);
        upsert.Parameters.AddWithValue("now", clock.GetUtcNow());
        upsert.Parameters.Add(MoveOf(HubMove.AfterOnboarding(before)));
        upsert.Parameters.AddWithValue("product_waits", TenantRules.WithProductBehind(null,
            new Tenant(tenant.Id, tenant.DisplayName, tenant.Env, tenant.Tier, tenant.Cluster, TenantStates.Provisioning, 1, clock.GetUtcNow()), ProductApart).ProductWaits);

        var row = await ReadSingle(upsert, ct);
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return RegistryResult.Conflict(TenantRules.WhyNotInsert(await GetAsync(tenant.Id, ct), 0, 0) ?? "tenant id exists");
        }

        await Record(connection, tx, row, EventKinds.Onboard, audit, OutboxKinds.Onboard, ct, tenant.EventDetail);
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
        Apply(id, audit, (t, _) => TenantRules.ChangeTier(t, tier, targetCluster), ct);

    public Task<RegistryResult> ChangeRingAsync(string id, string ring, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, _) => TenantRules.ChangeRing(t, ring), ct);

    public Task<RegistryResult> RequestOffboardingAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.RequestOffboarding(
            t, TenantRules.OpenRequestSubject(t, h), TenantRules.SuspendedByOperator(h)), ct);

    public Task<RegistryResult> ApproveOffboardingAsync(string id, Audit audit, int graceDays, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.ApproveOffboarding(
            t, TenantRules.OpenRequestSubject(t, h), audit.Subject, graceDays, clock.GetUtcNow()), ct);

    public Task<RegistryResult> SuspendAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, _) => TenantRules.Suspend(t), ct);

    public async Task CloseIdAsync(string id, Audit audit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, outcome) VALUES (@id, 0, @kind, @subject, @request, 'accepted')");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("kind", EventKinds.IdClosed);
        command.Parameters.AddWithValue("subject", audit.Subject);
        command.Parameters.AddWithValue("request", audit.RequestId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public Task<RegistryResult> ResumeAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.Resume(t, h, audit.Subject), ct);

    public Task<RegistryResult> ConfirmPurgeAsync(string id, int generation, int graceDays, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.ConfirmPurge(t, generation, h, graceDays, clock.GetUtcNow()), ct);

    public Task<RegistryResult> RequestPurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.RequestPurgeWithdrawal(t, generation, h, audit.Subject), ct);

    public Task<RegistryResult> RefusePurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.RefusePurgeWithdrawal(t, generation, h, audit.Subject), ct);

    public Task<RegistryResult> ApprovePurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, h) => TenantRules.ApprovePurgeWithdrawal(t, generation, h, audit.Subject), ct);

    public Task<RegistryResult> RecordDataRestoreAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, (t, _) => TenantRules.RecordDataRestore(t, generation), ct);

    public async Task<IReadOnlyList<RegistryResult>> RecordDataRestoresAsync(IReadOnlyList<(string Id, int Generation)> tenants, Audit audit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var results = new RegistryResult[tenants.Count];
        // In one order for every caller, so that two such steps never wait for each other.
        foreach (var (tenant, at) in tenants.Select((t, at) => (t, at)).OrderBy(t => t.t.Id, StringComparer.Ordinal))
        {
            results[at] = await ApplyIn(connection, tx, tenant.Id, audit, (t, _) => TenantRules.RecordDataRestore(t, tenant.Generation), ct);
        }
        if (results.All(r => r.Kind == ResultKind.Accepted))
        {
            await tx.CommitAsync(ct);
        }
        else
        {
            await tx.RollbackAsync(ct);
        }
        return results;
    }

    public async Task<bool> WhileUnchangedAsync(Tenant asRead, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // FOR SHARE: whoever changes the row waits until this transaction ends, whoever reads it does not.
        await using (var hold = new NpgsqlCommand("SELECT version FROM tenants WHERE id = @id FOR SHARE", connection, tx))
        {
            hold.Parameters.AddWithValue("id", asRead.Id);
            if (await hold.ExecuteScalarAsync(ct) is not long version || version != asRead.Version)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
        }
        await action(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<RegistryResult> Apply(
        string id, Audit audit, Func<Tenant?, IReadOnlyList<(string Kind, string Subject)>, Decision> decide,
        CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var result = await ApplyIn(connection, tx, id, audit, decide, ct);
        if (result.Kind is ResultKind.Accepted or ResultKind.NotInForce)
        {
            await tx.CommitAsync(ct);
        }
        else
        {
            await tx.RollbackAsync(ct);
        }
        return result;
    }

    /// <summary>Decides on the locked row and writes, in the caller's transaction, which it ends.</summary>
    private async Task<RegistryResult> ApplyIn(NpgsqlConnection connection, NpgsqlTransaction tx,
        string id, Audit audit, Func<Tenant?, IReadOnlyList<(string Kind, string Subject)>, Decision> decide,
        CancellationToken ct)
    {
        await using var select = new NpgsqlCommand($"SELECT {Columns} FROM tenants WHERE id = @id FOR UPDATE", connection, tx);
        select.Parameters.AddWithValue("id", id);
        var current = await ReadSingle(select, ct);
        var history = current is null ? [] : await History(connection, tx, current, ct);

        var decision = decide(current, history);
        if (!decision.Writes)
        {
            return new RegistryResult(decision.Kind, current, decision.Reason);
        }
        var updated = decision.NewRow ?? TenantRules.Apply(current!, decision, clock.GetUtcNow(), ProductApart);
        if (HubMove.WouldDrop(current?.HubMove, updated.HubMove) is { } lost)
        {
            return RegistryResult.Conflict(lost);
        }
        if (decision.NewRow is { } row)
        {
            if (!await WriteWhole(connection, tx, row, current is not null, ct))
            {
                return RegistryResult.Conflict("tenant id exists"); // it came in between: with no row there was nothing to lock
            }
            await Record(connection, tx, row, decision.EventKind!, audit, decision.OutboxKind, ct, decision.Detail);
            return RegistryResult.Accepted(row);
        }

        await using (var update = new NpgsqlCommand(
            """
            UPDATE tenants SET tier = @tier, ring = @ring, state = @state, updated_at = @now, move_phase = @phase, product_waits = @product_waits,
                   suspension_applied_at = @applied, purge_after = @purge, held_since = NULL, held_reason = NULL,
                   purge_held_generation = @mark, purge_held_since = @mark_since, purge_held_reason = @mark_reason,
                   purge_not_before = @not_before, purge_withdrawal_by = @withdrawal_by, data_gone = @data_gone, hub_move = @hub_move, logins = @logins, logins_leave = @logins_leave, logins_request = @logins_request
             WHERE id = @id
            """, connection, tx))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("tier", updated.Tier);
            update.Parameters.AddWithValue("ring", updated.Ring);
            update.Parameters.AddWithValue("state", updated.State);
            update.Parameters.AddWithValue("now", updated.UpdatedAt);
            update.Parameters.AddWithValue("phase", (object?)updated.MovePhase ?? DBNull.Value);
            update.Parameters.Add(Time("applied", updated.SuspensionAppliedAt));
            update.Parameters.Add(Time("purge", updated.PurgeAfter));
            update.Parameters.AddWithValue("product_waits", updated.ProductWaits);
            AddMark(update, updated);
            await update.ExecuteNonQueryAsync(ct);
        }

        await Record(connection, tx, updated, decision.EventKind!, audit, decision.OutboxKind, ct, decision.Detail);
        return new RegistryResult(decision.Kind, updated, decision.Reason);
    }

    /// <summary>
    /// The row of an arrival. Over a locked row of an earlier life every column is written; with no row it inserts,
    /// and writes nothing when another request inserted one meanwhile.
    /// </summary>
    private static async Task<bool> WriteWhole(NpgsqlConnection connection, NpgsqlTransaction tx, Tenant t, bool exists, CancellationToken ct)
    {
        await using var write = new NpgsqlCommand(exists
            ? """
              UPDATE tenants SET display_name = @display_name, env = @env, tier = @tier, cluster = @cluster, state = @state, generation = @generation,
                     updated_at = @now, move_phase = NULL, product_waits = @product_waits, suspension_applied_at = NULL, purge_after = NULL, held_since = NULL, held_reason = NULL,
                     ring = @ring, class = @class, purge_held_generation = @mark, purge_held_since = @mark_since, purge_held_reason = @mark_reason,
                     purge_not_before = @not_before, purge_withdrawal_by = @withdrawal_by, data_gone = @data_gone, hub_move = @hub_move, logins = @logins, logins_leave = @logins_leave, logins_request = @logins_request
               WHERE id = @id
              """
            : $"""
              INSERT INTO tenants ({Columns})
              VALUES (@id, @display_name, @env, @tier, @cluster, @state, @generation, @now, NULL, NULL, NULL, NULL, NULL, @ring, @class,
                      @mark, @mark_since, @mark_reason, @not_before, @withdrawal_by, 1, @data_gone, @hub_move, @product_waits, @logins, @logins_leave, @logins_request)
              ON CONFLICT (id) DO NOTHING
              """, connection, tx);
        write.Parameters.AddWithValue("id", t.Id);
        write.Parameters.AddWithValue("display_name", t.DisplayName);
        write.Parameters.AddWithValue("env", t.Env);
        write.Parameters.AddWithValue("tier", t.Tier);
        write.Parameters.AddWithValue("cluster", t.Cluster);
        write.Parameters.AddWithValue("state", t.State);
        write.Parameters.AddWithValue("generation", t.Generation);
        write.Parameters.AddWithValue("now", t.UpdatedAt.ToUniversalTime());
        write.Parameters.AddWithValue("ring", t.Ring);
        write.Parameters.AddWithValue("class", t.Class);
        write.Parameters.AddWithValue("product_waits", t.ProductWaits);
        AddMark(write, t);
        return await write.ExecuteNonQueryAsync(ct) == 1;
    }

    public Task<RegistryResult> MoveAsync(string id, Audit audit, Func<Tenant?, IReadOnlyList<(string Kind, string Subject)>, Decision> decide, CancellationToken ct) =>
        Apply(id, audit, decide, ct);

    public async Task<OnboardingClosing> ClosingAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await ReadClosing(connection, null, "", ct);
    }

    public async Task<OnboardingClosing> CloseOnboardingAsync(int number, Func<IReadOnlyList<string>, string> paper, Audit audit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Waits for every onboarding that has begun. The next statement has a new snapshot, and sees what they wrote.
        var before = await ReadClosing(connection, tx, "FOR UPDATE", ct);
        if (before.Number >= number)
        {
            await tx.RollbackAsync(ct);
            return before;
        }
        var ids = new List<string>();
        await using (var select = new NpgsqlCommand("SELECT id FROM tenants ORDER BY id COLLATE \"C\"", connection, tx))
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetString(0));
            }
        }
        var closing = new OnboardingClosing(number, paper(ids));
        await using (var update = new NpgsqlCommand("UPDATE onboarding_closing SET number = @number, paper = @paper", connection, tx))
        {
            update.Parameters.AddWithValue("number", number);
            update.Parameters.AddWithValue("paper", closing.Paper!);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using (var evt = new NpgsqlCommand(
            "INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, outcome, detail) VALUES ('-', 0, @kind, @subject, @request_id, 'accepted', jsonb_build_object('number', @number))", connection, tx))
        {
            evt.Parameters.AddWithValue("kind", EventKinds.OnboardingClosed);
            evt.Parameters.AddWithValue("subject", audit.Subject);
            evt.Parameters.AddWithValue("request_id", audit.RequestId);
            evt.Parameters.AddWithValue("number", number);
            await evt.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return closing;
    }

    /// <summary>The one row, which the schema makes. Without it nobody can tell whether a list was signed, so nobody is onboarded.</summary>
    private static async Task<OnboardingClosing> ReadClosing(NpgsqlConnection connection, NpgsqlTransaction? tx, string hold, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand($"SELECT number, paper FROM onboarding_closing {hold}", connection, tx);
        await using var reader = await read.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new OnboardingClosing(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : throw new InvalidOperationException("the table onboarding_closing has lost its row: nobody can tell whether this hub has signed the list of its ids");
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
        string? outboxKind, CancellationToken ct, JsonObject? detail = null)
    {
        await using (var evt = new NpgsqlCommand(
            """
            INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, outcome, detail)
            VALUES (@id, @generation, @kind, @subject, @request_id, 'accepted', @detail::jsonb)
            """, connection, tx))
        {
            evt.Parameters.AddWithValue("id", tenant.Id);
            evt.Parameters.AddWithValue("generation", tenant.Generation);
            evt.Parameters.AddWithValue("kind", eventKind);
            evt.Parameters.AddWithValue("subject", audit.Subject);
            evt.Parameters.AddWithValue("request_id", audit.RequestId);
            evt.Parameters.Add(new NpgsqlParameter<string?>("detail", detail?.ToJsonString()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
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

    public Task<bool> TransitionAsync(Tenant from, string toState, string? toMovePhase, string eventKind,
        string? outboxKind, string? commitSha, JsonObject? detail, CancellationToken ct) =>
        ChangeAsync(from, from.MoveTo(toState, toMovePhase, clock.GetUtcNow()), eventKind, outboxKind, commitSha, detail, ct);

    public Task<bool> OpenProductAsync(Tenant asRead, JsonObject detail, CancellationToken ct) =>
        ChangeAsync(asRead, TenantRules.ProductOpened(asRead, clock.GetUtcNow()), EventKinds.ProductOpened, OutboxKinds.OpenProduct, null, detail, ct);

    public Task<bool> StartCopyAsync(Tenant asRead, string tier, string ring, JsonObject detail, CancellationToken ct) =>
        ChangeAsync(asRead, TenantRules.CopyStarted(asRead, tier, ring, clock.GetUtcNow()), EventKinds.ChangeTier, OutboxKinds.ChangeTier, null, detail, ct);

    public Task<bool> CallOffTierChangeAsync(Tenant asRead, string reason, CancellationToken ct) =>
        ChangeAsync(asRead, TenantRules.TierChangeCalledOff(asRead, clock.GetUtcNow()), EventKinds.TierChangeCalledOff, OutboxKinds.OpenProduct, null,
            new JsonObject { ["reason"] = reason }, ct);

    public Task<bool> SettleLoginsAsync(Tenant asRead, JsonObject detail, CancellationToken ct) => TenantRules.OfSettling(asRead) is var (eventKind, outboxKind)
        ? ChangeAsync(asRead, TenantRules.LoginsSettled(asRead) with { UpdatedAt = clock.GetUtcNow() }, eventKind, outboxKind, null, detail, ct) : Task.FromResult(false);

    /// <summary>Writes the next row, its event and its outbox entry, only over the row as it was read.</summary>
    private async Task<bool> ChangeAsync(Tenant from, Tenant next, string eventKind, string? outboxKind, string? commitSha, JsonObject? detail, CancellationToken ct)
    {
        if (HubMove.WouldDrop(from.HubMove, next.HubMove) is { } lost)
        {
            throw new InvalidOperationException($"{from.Id}: {lost}");
        }
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE tenants SET state = @to, tier = @tier, ring = @ring, move_phase = @to_phase, product_waits = @product_waits, updated_at = @now,
                   suspension_applied_at = @applied, purge_after = @purge, held_since = NULL, held_reason = NULL, hub_move = @hub_move,
                   logins = @logins, logins_leave = @logins_leave, logins_request = @logins_request
             WHERE id = @id AND version = @version
            """, connection, tx))
        {
            update.Parameters.AddWithValue("id", from.Id);
            update.Parameters.AddWithValue("version", from.Version);
            update.Parameters.AddWithValue("to", next.State);
            update.Parameters.AddWithValue("tier", next.Tier);
            update.Parameters.AddWithValue("ring", next.Ring);
            update.Parameters.Add(Text("to_phase", next.MovePhase));
            update.Parameters.AddWithValue("product_waits", next.ProductWaits);
            update.Parameters.AddWithValue("now", next.UpdatedAt);
            update.Parameters.Add(Time("applied", next.SuspensionAppliedAt));
            update.Parameters.Add(Time("purge", next.PurgeAfter));
            update.Parameters.Add(MoveOf(next));
            AddLogins(update, next);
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

    public Task<bool> SuspensionAppliedAsync(Tenant asRead, JsonObject detail, CancellationToken ct) =>
        ObserveAsync(asRead, "suspension_applied_at = @now, held_since = NULL, held_reason = NULL", null, EventKinds.SuspensionApplied, detail, ct);

    public Task<bool> HoldAsync(Tenant asRead, string? reason, CancellationToken ct) => reason is null
        ? ObserveAsync(asRead, "held_since = NULL, held_reason = NULL, updated_at = @now", null, EventKinds.HoldEnded, null, ct)
        : ObserveAsync(asRead, "held_since = @now, held_reason = @reason", reason, EventKinds.Held, new JsonObject { ["reason"] = reason }, ct);

    /// <summary>
    /// Writes what the observer saw, without a change of state, only on the row as it was read.
    /// <paramref name="set"/> is one of the constants above.
    /// </summary>
    private async Task<bool> ObserveAsync(Tenant asRead, string set, string? reason, string eventKind, JsonObject? detail, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var update = new NpgsqlCommand(
            $"UPDATE tenants SET {set} WHERE id = @id AND version = @version", connection, tx))
        {
            update.Parameters.AddWithValue("id", asRead.Id);
            update.Parameters.AddWithValue("version", asRead.Version);
            update.Parameters.AddWithValue("now", clock.GetUtcNow());
            if (reason is not null)
            {
                update.Parameters.AddWithValue("reason", reason);
            }
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
        }
        await InsertEvent(connection, tx, asRead.Id, asRead.Generation, eventKind, null, detail, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    internal static void AddMark(NpgsqlCommand command, Tenant tenant)
    {
        var held = tenant.HeldPurge;
        command.Parameters.Add(Time("not_before", tenant.PurgeNotBefore));
        command.Parameters.Add(Text("data_gone", tenant.DataGone));
        command.Parameters.Add(MoveOf(tenant));
        AddLogins(command, tenant);
        command.Parameters.Add(new NpgsqlParameter<string?>("withdrawal_by", tenant.PurgeWithdrawalBy) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<int?>("mark", held?.Generation) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer });
        command.Parameters.Add(Time("mark_since", held?.Since));
        command.Parameters.Add(new NpgsqlParameter<string?>("mark_reason", held?.Reason) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
    }

    private static void AddLogins(NpgsqlCommand command, Tenant tenant)
    {
        foreach (var (name, list) in new[] { ("logins", tenant.Logins), ("logins_leave", tenant.LoginsLeave) })
        {
            command.Parameters.Add(new NpgsqlParameter<string?>(name, list is null ? null : JsonSerializer.Serialize(list)) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb });
        }
        command.Parameters.Add(Text("logins_request", tenant.LoginsRequest));
    }

    private static NpgsqlParameter MoveOf(Tenant tenant) => MoveOf(tenant.HubMove);

    private static NpgsqlParameter MoveOf(HubMove? move) => new NpgsqlParameter<string?>("hub_move", move is null ? null : JsonSerializer.Serialize(move))
        { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb };

    internal static NpgsqlParameter Text(string name, string? value) => new NpgsqlParameter<string?>(name, value) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text };

    internal static NpgsqlParameter Time(string name, DateTimeOffset? value) =>
        new(name, NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)value?.ToUniversalTime() ?? DBNull.Value };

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

    internal static async Task<long> InsertEvent(NpgsqlConnection connection, NpgsqlTransaction? tx, string tenantId, int generation,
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

    internal static Tenant Map(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt32(6),
        r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetString(8))
    {
        SuspensionAppliedAt = r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9),
        PurgeAfter = r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10),
        HeldSince = r.IsDBNull(11) ? null : r.GetFieldValue<DateTimeOffset>(11),
        HeldReason = r.IsDBNull(12) ? null : r.GetString(12),
        Ring = r.GetString(13),
        Class = r.GetString(14),
        HeldPurge = r.IsDBNull(15) ? null : new HeldPurge(r.GetInt32(15), r.GetFieldValue<DateTimeOffset>(16), r.GetString(17)),
        PurgeNotBefore = r.IsDBNull(18) ? null : r.GetFieldValue<DateTimeOffset>(18),
        PurgeWithdrawalBy = r.IsDBNull(19) ? null : r.GetString(19),
        Version = r.GetInt64(20),
        DataGone = r.IsDBNull(21) ? null : r.GetString(21),
        HubMove = r.IsDBNull(22) ? null : JsonSerializer.Deserialize<HubMove>(r.GetString(22)),
        ProductWaits = r.GetBoolean(23),
        Logins = r.IsDBNull(24) ? null : JsonSerializer.Deserialize<LoginList>(r.GetString(24)),
        LoginsLeave = r.IsDBNull(25) ? null : JsonSerializer.Deserialize<LoginList>(r.GetString(25)),
        LoginsRequest = r.IsDBNull(26) ? null : r.GetString(26),
    };
}

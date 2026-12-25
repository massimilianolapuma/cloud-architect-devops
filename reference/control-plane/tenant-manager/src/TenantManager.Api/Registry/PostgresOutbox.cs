using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Registry;

/// <summary>The outbox and the purge verification lookup on the registry database.</summary>
public sealed class PostgresOutbox(NpgsqlDataSource dataSource) : IOutboxStore, IPurgeVerificationLookup
{
    /// <summary>Test seam: runs inside the transaction of a completion, after the entry and before the event.</summary>
    internal Func<Task>? BetweenForTests { get; set; }

    public async Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct, long after = 0)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, tenant_id, generation, kind FROM outbox WHERE processed_at IS NULL AND id > @after ORDER BY id LIMIT @max");
        command.Parameters.AddWithValue("max", max);
        command.Parameters.AddWithValue("after", after);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<OutboxItem>();
        while (await reader.ReadAsync(ct))
        {
            items.Add(new OutboxItem(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
        }
        return items;
    }

    public async Task CompleteAsync(OutboxItem item, string? commitSha, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var mark = new NpgsqlCommand(
            "UPDATE outbox SET processed_at = now() WHERE id = @id AND processed_at IS NULL", connection, tx))
        {
            mark.Parameters.AddWithValue("id", item.Id);
            if (await mark.ExecuteNonQueryAsync(ct) == 0)
            {
                // Already completed: nothing more to record.
                await tx.RollbackAsync(ct);
                return;
            }
        }
        if (BetweenForTests is not null)
        {
            await BetweenForTests();
        }
        await using (var evt = new NpgsqlCommand(
            """
            INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, commit_sha, outcome)
            VALUES (@tenant, @generation, @kind, 'tenant-manager', @request, @sha, 'accepted')
            """, connection, tx))
        {
            evt.Parameters.AddWithValue("tenant", item.TenantId);
            evt.Parameters.AddWithValue("generation", item.Generation);
            evt.Parameters.AddWithValue("kind", commitSha is null ? EventKinds.OutboxClosed : EventKinds.Committed);
            evt.Parameters.AddWithValue("request", $"outbox-{item.Id}");
            evt.Parameters.Add(PostgresTenantRegistry.Text("sha", commitSha));
            await evt.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<bool> IsPurgeVerifiedAsync(string tenantId, PurgeVerified proof, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM tenant_events WHERE id = @id AND tenant_id = @tenant AND kind = @kind)");
        command.Parameters.AddWithValue("id", proof.EventId);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("kind", EventKinds.PurgeVerified);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }
}

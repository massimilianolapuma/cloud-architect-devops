using Npgsql;
using TenantManager.Api.Moves;

namespace TenantManager.Api.Registry;

public sealed class PostgresRecordStoreHeads(NpgsqlDataSource dataSource) : IRecordStoreHeads
{
    public async Task<string?> LastAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT head FROM record_store_head");
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task SawAsync(string? before, string now, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO record_store_head AS h (head) VALUES (@now)
            ON CONFLICT (single) DO UPDATE SET head = @now WHERE h.head IS NOT DISTINCT FROM @before
            """);
        command.Parameters.Add(PostgresTenantRegistry.Text("now", now));
        command.Parameters.Add(PostgresTenantRegistry.Text("before", before));
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The end of a recovery: two people signed what was made from this store, so it is the one that counts from here.</summary>
    public async Task AcceptAsync(string? head, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(head is null ? "DELETE FROM record_store_head"
            : "INSERT INTO record_store_head (head) VALUES (@now) ON CONFLICT (single) DO UPDATE SET head = @now");
        if (head is not null)
        {
            command.Parameters.Add(PostgresTenantRegistry.Text("now", head));
        }
        await command.ExecuteNonQueryAsync(ct);
    }
}

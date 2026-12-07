using Npgsql;

namespace TenantManager.Api.Registry;

/// <summary>Applies the embedded <c>schema.sql</c>. A schema migration tool is the database-release topic's choice.</summary>
public static class RegistrySchema
{
    public static async Task ApplyAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var stream = typeof(RegistrySchema).Assembly
            .GetManifestResourceStream("TenantManager.Api.Registry.schema.sql")
            ?? throw new InvalidOperationException("embedded schema.sql not found");
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync(ct);

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // One instance at a time applies the schema.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(712001)", connection, tx))
        {
            await lockCommand.ExecuteNonQueryAsync(ct);
        }
        await using (var command = new NpgsqlCommand(sql, connection, tx))
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}

using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Registry;

/// <summary>
/// Values for the rows of a registry made before the environment and the cluster were stored
/// (ADR 0012), section <c>Registry:Migration</c>. They have no default: nothing in an old row says
/// them, and a wrong cluster would move a tenant. Used once, for rows that have none.
/// </summary>
public sealed class RegistryMigrationOptions
{
    public string? Env { get; set; }

    /// <summary>The cluster that the files of the standard tenants name today.</summary>
    public string? StandardCluster { get; set; }

    /// <summary>The same for the premium tenants; <c>{id}</c> is replaced by the tenant id.</summary>
    public string? PremiumCluster { get; set; }

    /// <summary>Refuses to go on when a row needs a value that no setting gives.</summary>
    public void Require(long rowsWithoutEnv, long rowsWithoutCluster)
    {
        if (rowsWithoutEnv > 0 && !TenantEnvironments.IsKnown(Env))
        {
            throw new InvalidOperationException(
                $"{rowsWithoutEnv} tenants have no environment: set Registry:Migration:Env to dev, test, preprod or prod");
        }
        if (rowsWithoutCluster == 0)
        {
            return;
        }
        foreach (var (setting, value) in new[] { (nameof(StandardCluster), StandardCluster), (nameof(PremiumCluster), PremiumCluster) })
        {
            if (value is null || !PlacementOptions.IsClusterName(value.Replace("{id}", "abc", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"{rowsWithoutCluster} tenants have no cluster: set Registry:Migration:{setting} to the name in their files");
            }
        }
    }
}

/// <summary>Applies the embedded <c>schema.sql</c>. A schema migration tool is the database-release topic's choice.</summary>
public static class RegistrySchema
{
    public static async Task ApplyAsync(NpgsqlDataSource dataSource, RegistryMigrationOptions migration, CancellationToken ct)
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
        await FillOldRowsAsync(connection, tx, migration, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task FillOldRowsAsync(NpgsqlConnection connection, NpgsqlTransaction tx, RegistryMigrationOptions migration, CancellationToken ct)
    {
        long withoutEnv, withoutCluster;
        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FILTER (WHERE env IS NULL), count(*) FILTER (WHERE cluster IS NULL) FROM tenants", connection, tx))
        await using (var row = await count.ExecuteReaderAsync(ct))
        {
            await row.ReadAsync(ct);
            (withoutEnv, withoutCluster) = (row.GetInt64(0), row.GetInt64(1));
        }
        migration.Require(withoutEnv, withoutCluster);
        if (withoutEnv + withoutCluster > 0)
        {
            await using var fill = new NpgsqlCommand(
                """
                UPDATE tenants
                   SET env     = COALESCE(env, @env),
                       cluster = COALESCE(cluster, replace(CASE tier WHEN 'premium' THEN @premium ELSE @standard END, '{id}', id))
                 WHERE env IS NULL OR cluster IS NULL
                """, connection, tx);
            fill.Parameters.Add(new NpgsqlParameter<string?>("env", migration.Env) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            fill.Parameters.Add(new NpgsqlParameter<string?>("standard", migration.StandardCluster) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            fill.Parameters.Add(new NpgsqlParameter<string?>("premium", migration.PremiumCluster) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            await fill.ExecuteNonQueryAsync(ct);
        }
        await using var strict = new NpgsqlCommand(
            "ALTER TABLE tenants ALTER COLUMN env SET NOT NULL, ALTER COLUMN cluster SET NOT NULL", connection, tx);
        await strict.ExecuteNonQueryAsync(ct);
    }
}

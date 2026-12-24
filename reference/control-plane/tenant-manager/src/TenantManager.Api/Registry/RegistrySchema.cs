using System.Security.Cryptography;
using System.Text;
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

/// <summary>
/// Applies the embedded <c>schema.sql</c>. A schema migration tool is the database-release topic's choice.
/// <para>
/// Two instances may overlap, at a rolling update or while an old one ends. A start with a schema that is
/// applied already takes no lock on the tables: an exclusive lock that waits, for a row that a push holds,
/// makes every later read and request wait behind it. An upgrade needs those locks, and takes them all at
/// first, in the order in which the transactions of the service begin: <c>tenants</c>, then <c>outbox</c>,
/// then <c>tenant_events</c>. While it waits for one it holds none that a running transaction still needs.
/// </para>
/// </summary>
public static class RegistrySchema
{
    /// <summary>
    /// A transaction that touches <c>tenants</c> touches it first; the completion of an outbox entry, which does
    /// not, takes <c>outbox</c> before <c>tenant_events</c>. A new transaction has to follow the same order.
    /// </summary>
    private static readonly string[] LockOrder = ["tenants", "outbox", "tenant_events"];

    public static async Task ApplyAsync(NpgsqlDataSource dataSource, RegistryMigrationOptions migration, CancellationToken ct)
    {
        await using var stream = typeof(RegistrySchema).Assembly
            .GetManifestResourceStream("TenantManager.Api.Registry.schema.sql")
            ?? throw new InvalidOperationException("embedded schema.sql not found");
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync(ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        if (await IsAppliedAsync(connection, null, digest, ct))
        {
            return;
        }
        await using var tx = await connection.BeginTransactionAsync(ct);
        // One instance at a time applies the schema.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(712001)", connection, tx))
        {
            await lockCommand.ExecuteNonQueryAsync(ct);
        }
        if (await IsAppliedAsync(connection, tx, digest, ct))
        {
            return; // another instance did it meanwhile
        }
        foreach (var table in LockOrder)
        {
            if (await ExistsAsync(connection, tx, table, ct))
            {
                await using var lockTable = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", connection, tx);
                await lockTable.ExecuteNonQueryAsync(ct);
            }
        }
        await using (var command = new NpgsqlCommand(sql, connection, tx))
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        await FillOldRowsAsync(connection, tx, migration, ct);
        await using (var applied = new NpgsqlCommand(
            $"INSERT INTO registry_schema (digest, shape) VALUES (@digest, ({Shape})) ON CONFLICT (single) DO UPDATE SET digest = EXCLUDED.digest, shape = EXCLUDED.shape, applied_at = now()", connection, tx))
        {
            applied.Parameters.AddWithValue("digest", digest);
            await applied.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// The columns, constraints, indexes and triggers of the registry's tables, from the catalogue: it takes no lock on them.
    /// </summary>
    private const string Shape = """
        SELECT md5(string_agg(line, E'\n' ORDER BY line)) FROM (
            SELECT a.attrelid::regclass || ' column ' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull AS line
              FROM pg_attribute a WHERE a.attrelid = ANY (ARRAY[to_regclass('tenants'), to_regclass('tenant_events'), to_regclass('outbox'), to_regclass('repository_commits')]::oid[])
               AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL
            SELECT c.conrelid::regclass || ' constraint ' || c.conname FROM pg_constraint c
             WHERE c.conrelid = ANY (ARRAY[to_regclass('tenants'), to_regclass('tenant_events'), to_regclass('outbox'), to_regclass('repository_commits')]::oid[])
            UNION ALL
            SELECT i.indrelid::regclass || ' index ' || i.indexrelid::regclass FROM pg_index i
             WHERE i.indrelid = ANY (ARRAY[to_regclass('tenants'), to_regclass('tenant_events'), to_regclass('outbox'), to_regclass('repository_commits')]::oid[])
            UNION ALL
            SELECT t.tgrelid::regclass || ' trigger ' || t.tgname || ' ' || t.tgenabled FROM pg_trigger t
             WHERE NOT t.tgisinternal AND t.tgrelid = ANY (ARRAY[to_regclass('tenants'), to_regclass('tenant_events'), to_regclass('outbox')]::oid[])
        ) shape
        """;

    /// <summary>
    /// Whether this very schema was the last one applied, and the tables are still as it left them: an older dump
    /// over them brings its own, and leaves the small table that this reads. Neither question locks them.
    /// </summary>
    private static async Task<bool> IsAppliedAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, string digest, CancellationToken ct)
    {
        if (!await ExistsAsync(connection, tx, "registry_schema", ct))
        {
            return false;
        }
        // A table made before the shape was kept has no such column: to_jsonb gives null for it, and no error.
        await using var read = new NpgsqlCommand($"SELECT to_jsonb(r)->>'digest' = @digest AND to_jsonb(r)->>'shape' = ({Shape}) FROM registry_schema r", connection, tx);
        read.Parameters.AddWithValue("digest", digest);
        return await read.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, string table, CancellationToken ct)
    {
        await using var exists = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection, tx);
        exists.Parameters.AddWithValue("table", table);
        return (bool)(await exists.ExecuteScalarAsync(ct))!;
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

using Npgsql;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// Rows of a registry made before ADR 0012 have no environment and no cluster. They get them from
/// explicit settings; without one the service does not start, and names the setting.
/// </summary>
public sealed class RegistryMigrationTests
{
    private static RegistryMigrationOptions Full() => new() { Env = "prod", StandardCluster = "pool-a", PremiumCluster = "premium-{id}" };

    [Fact]
    public void NoOldRow_NeedsNoSetting() => new RegistryMigrationOptions().Require(rowsWithoutEnv: 0, rowsWithoutCluster: 0);

    [Fact]
    public void OldRows_WithEverySetting_AreAccepted() => Full().Require(rowsWithoutEnv: 3, rowsWithoutCluster: 3);

    [Theory]
    [InlineData("Env", null)]
    [InlineData("Env", "production")]
    [InlineData("StandardCluster", null)]
    [InlineData("StandardCluster", "Not A Name")]
    [InlineData("PremiumCluster", null)]
    public void OldRows_WithoutAValidSetting_AreRefused_NamingIt(string setting, string? value)
    {
        var options = Full();
        typeof(RegistryMigrationOptions).GetProperty(setting)!.SetValue(options, value);

        var refused = Assert.Throws<InvalidOperationException>(() => options.Require(rowsWithoutEnv: 2, rowsWithoutCluster: 2));

        Assert.Contains($"Registry:Migration:{setting}", refused.Message);
        Assert.Contains("2 ", refused.Message);
    }
}

/// <summary>The same on a real PostgreSQL, in a database of its own (task services:test:db).</summary>
[Trait("Category", "Database")]
public sealed class RegistryMigrationDatabaseTests : IAsyncLifetime
{
    private readonly string _server = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
        ?? throw new InvalidOperationException(
            "TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
    private readonly string _name = $"migration_{Guid.NewGuid():N}";
    private NpgsqlDataSource _db = null!;

    public async Task InitializeAsync()
    {
        await Server($"CREATE DATABASE {_name}");
        _db = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_server) { Database = _name, Pooling = false }.ConnectionString);
        // The table as phase 1 left it.
        await Run("""
            CREATE TABLE tenants (
                id text PRIMARY KEY, display_name text NOT NULL, tier text NOT NULL, state text NOT NULL,
                generation integer NOT NULL, updated_at timestamptz NOT NULL, move_phase text);
            INSERT INTO tenants VALUES ('acme', 'Acme', 'standard', 'ready', 1, now(), NULL),
                                       ('globex', 'Globex', 'premium', 'ready', 1, now(), NULL)
            """);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await Server($"DROP DATABASE {_name}");
    }

    private async Task Server(string sql)
    {
        await using var c = new NpgsqlConnection(_server);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    private async Task Run(string sql)
    {
        await using var command = _db.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task WithoutTheSettings_NothingIsApplied()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None));

        await using var command = _db.CreateCommand(
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'tenants' AND column_name IN ('env', 'cluster')");
        Assert.Equal(0L, await command.ExecuteScalarAsync()); // one transaction: rolled back with the refusal
    }

    [Fact]
    public async Task WithTheSettings_EveryOldRowGetsThem_AndLaterStartsNeedNone()
    {
        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions { Env = "test", StandardCluster = "pool-a", PremiumCluster = "premium-{id}" }, CancellationToken.None);
        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);

        var rows = await new PostgresTenantRegistry(_db, TimeProvider.System).ListAsync(CancellationToken.None);
        // The ring needs no setting: it follows from the tier, which the rows have.
        Assert.Equal([("acme", "test", "pool-a", "standard", "customer"), ("globex", "test", "premium-globex", "premium", "customer")], rows.Select(r => (r.Id, r.Env, r.Cluster, r.Ring, r.Class)).ToArray());
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Run("UPDATE tenants SET env = NULL"));
        Assert.Equal(PostgresErrorCodes.NotNullViolation, refused.SqlState);
    }
}

using Npgsql;
using TenantManager.Api.Domain;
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

    /// <summary>The registry as it was before a recovery was built, with tenants in it: suspended, approved for a purge, deleted.</summary>
    [Fact]
    public async Task ARegistryFromBeforeTheHeldPurge_IsUpgraded_AndItsTenantsAreAsBefore()
    {
        var settings = new RegistryMigrationOptions { Env = "test", StandardCluster = "pool-a", PremiumCluster = "premium-{id}" };
        await RegistrySchema.ApplyAsync(_db, settings, CancellationToken.None);
        await Run("""
            DROP TABLE IF EXISTS registry_schema;
            DROP TRIGGER tenants_version ON tenants;
            ALTER TABLE tenants DROP COLUMN version, DROP COLUMN data_gone, DROP COLUMN purge_withdrawal_by, DROP COLUMN purge_not_before,
                DROP COLUMN purge_held_generation, DROP COLUMN purge_held_since, DROP COLUMN purge_held_reason;
            UPDATE tenants SET state = 'suspended', purge_after = '2027-01-20T00:00:00Z', suspension_applied_at = now() WHERE id = 'acme';
            UPDATE tenants SET state = 'deleted' WHERE id = 'globex'
            """);

        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);
        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);

        var registry = new PostgresTenantRegistry(_db, TimeProvider.System);
        var rows = await registry.ListAsync(CancellationToken.None);
        Assert.Equal([("acme", "suspended", 1L), ("globex", "deleted", 1L)], rows.Select(r => (r.Id, r.State, r.Version)).ToArray());
        Assert.Equal(new DateTimeOffset(2027, 1, 20, 0, 0, 0, TimeSpan.Zero), rows[0].PurgeAfter);
        Assert.Null(rows[0].HeldPurge);
        // The version works on an upgraded row.
        Assert.True(await registry.HoldAsync(rows[0], "a window", CancellationToken.None));
        Assert.False(await registry.HoldAsync(rows[0], "a window", CancellationToken.None));
        Assert.Equal(2L, (await registry.GetAsync("acme", CancellationToken.None))!.Version);
    }

    private static readonly RegistryMigrationOptions Settings = new() { Env = "test", StandardCluster = "pool-a", PremiumCluster = "premium-{id}" };

    /// <summary>Waits until another transaction of this database waits for a table, and says who holds and who waits for what.</summary>
    private async Task<string> SomebodyWaits()
    {
        for (var i = 0; i < 100; i++)
        {
            await using var command = _db.CreateCommand("""
                SELECT string_agg(relation::regclass || ' ' || mode || CASE WHEN granted THEN ' held' ELSE ' WAITS' END || ' by ' || pid, '; ' ORDER BY pid, granted DESC)
                  FROM pg_locks WHERE locktype = 'relation' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                   AND relation::regclass::text IN ('tenants', 'tenant_events', 'outbox')
                HAVING bool_or(NOT granted)
                """);
            if (await command.ExecuteScalarAsync() is string locks)
            {
                return locks;
            }
            await Task.Delay(100);
        }
        return "nobody waits";
    }

    /// <summary>
    /// Two instances at a rolling update: the old one completes an outbox entry (outbox, then tenant_events)
    /// while the new one upgrades the schema. Both have to end, in whatever order they came.
    /// </summary>
    [Fact]
    public async Task AnUpgrade_AndACompletionOfAnotherInstance_DoNotWaitForEachOther()
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        await Run("INSERT INTO outbox (tenant_id, generation, kind) VALUES ('acme', 1, 'onboard')");
        await Run("DROP TABLE IF EXISTS registry_schema"); // as a registry that an earlier version made
        Task? upgrade = null;
        var locks = "";
        var outbox = new PostgresOutbox(_db)
        {
            BetweenForTests = async () =>
            {
                upgrade = RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);
                locks = await SomebodyWaits();
            },
        };
        var item = Assert.Single(await outbox.PendingAsync(1, CancellationToken.None));

        var completed = await Record.ExceptionAsync(() => outbox.CompleteAsync(item, "abc", CancellationToken.None));
        var upgraded = await Record.ExceptionAsync(() => upgrade!);

        Assert.True(completed is null && upgraded is null, $"completion: {completed?.Message}; upgrade: {upgraded?.Message}; locks: {locks}");
        Assert.Empty(await outbox.PendingAsync(1, CancellationToken.None));
    }

    /// <summary>
    /// A push holds its row while the Git host is slow. Another instance that starts with the same schema has
    /// nothing to change: it must not wait for the push, nor make every read and request wait behind it.
    /// </summary>
    [Fact]
    public async Task AStartWithNothingToChange_DoesNotWaitForAPush_NorStopTheReads()
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        var registry = new PostgresTenantRegistry(_db, TimeProvider.System);
        var row = (await registry.GetAsync("acme", CancellationToken.None))!;
        Task start = Task.CompletedTask, read = Task.CompletedTask;
        var (started, readDone, locks) = (false, false, "");

        await registry.WhileUnchangedAsync(row, async ct =>
        {
            start = RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);
            await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(3), ct));
            started = start.IsCompletedSuccessfully;
            read = registry.GetAsync("globex", CancellationToken.None);
            await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3), ct));
            readDone = read.IsCompletedSuccessfully;
            locks = started && readDone ? "" : await SomebodyWaits();
        }, CancellationToken.None);
        await Task.WhenAll(start, read); // once the push has ended nobody waits any more

        Assert.True(started && readDone, $"started: {started}; read: {readDone}; locks: {locks}");
    }

    /// <summary>A registry from before the product could wait, with a tenant in the middle of its tier change: its row is as before, and the first phase is known.</summary>
    [Fact]
    public async Task ARegistryFromBeforeTheProductThatWaits_IsUpgraded()
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        await Run("""
            ALTER TABLE tenants DROP COLUMN product_waits, DROP CONSTRAINT tenants_move_phase_check;
            ALTER TABLE tenants ADD CONSTRAINT tenants_move_phase_check CHECK (move_phase IN ('copy', 'retire'));
            ALTER TABLE outbox DROP CONSTRAINT outbox_kind_check;
            ALTER TABLE outbox ADD CONSTRAINT outbox_kind_check CHECK (kind IN ('onboard', 'change-tier', 'change-ring', 'suspend', 'resume', 'purge', 'move'));
            UPDATE tenants SET state = 'migrating', move_phase = 'copy' WHERE id = 'globex'
            """);

        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);

        var registry = new PostgresTenantRegistry(_db, TimeProvider.System);
        Assert.Equal([("acme", false, null), ("globex", false, "copy")], (await registry.ListAsync(CancellationToken.None)).Select(r => (r.Id, r.ProductWaits, r.MovePhase)).ToArray());
        await Run("UPDATE tenants SET state = 'migrating', move_phase = 'close' WHERE id = 'acme'; INSERT INTO outbox (tenant_id, generation, kind) VALUES ('acme', 1, 'open-product')");
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Run("UPDATE tenants SET move_phase = 'open'"))).SqlState);
    }

    /// <summary>
    /// An older dump, taken with <c>pg_dump --clean</c>, puts its tables over these and does not know the small
    /// table that says which schema was applied: what the tables are counts, not what that one says.
    /// </summary>
    [Theory]
    [InlineData("ALTER TABLE tenants DROP COLUMN data_gone")]
    [InlineData("DROP TRIGGER tenants_version ON tenants")]
    [InlineData("ALTER TABLE tenants DROP CONSTRAINT tenants_data_gone")]
    [InlineData("ALTER TABLE tenants DROP COLUMN product_waits")]
    public async Task AnOlderDumpOverTheTables_IsUpgradedAgain(string older)
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        await Run(older);

        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);

        var registry = new PostgresTenantRegistry(_db, TimeProvider.System);
        var row = (await registry.GetAsync("acme", CancellationToken.None))!;
        Assert.True(await registry.HoldAsync(row, "a window", CancellationToken.None));
        Assert.Equal(row.Version + 1, (await registry.GetAsync("acme", CancellationToken.None))!.Version);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Run("UPDATE tenants SET data_gone = 'gone' WHERE id = 'acme'"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
    }

    private Task<string?> WhyNot(string? head) => new PostgresRepositoryHeads(_db).WhyNotAsync(head, CancellationToken.None);

    private Task<bool> Push(string? head, string commit) => new PostgresRepositoryHeads(_db).AboutToPushAsync(head, commit, CancellationToken.None);

    /// <summary>The rule on the real table: the head it wrote on, what it was about to push on it, and nothing else.</summary>
    [Fact]
    public async Task TheRecordedHead_GoesOnWithEachCommit_AndNoOtherHeadPasses()
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        Assert.Null(await WhyNot(null)); // both empty
        Assert.NotNull(await WhyNot("x"));
        Assert.False(await Push("x", "y"));

        Assert.True(await Push(null, "a1")); // its push fails
        Assert.True(await Push(null, "a2")); // another instance, on the same head
        Assert.Null(await WhyNot(null));
        Assert.Null(await WhyNot("a1"));
        Assert.True(await Push("a2", "b"));
        Assert.NotNull(await WhyNot("a1"));
        Assert.NotNull(await WhyNot(null));
        Assert.False(await Push("a1", "c")); // the slower of the two instances
        Assert.Null(await WhyNot("a2"));
        Assert.Null(await WhyNot("b"));
        for (var i = 0; i < 150; i++)
        {
            Assert.True(await Push("b", $"never arrives {i}"));
        }
        Assert.Null(await WhyNot("never arrives 149"));
        Assert.NotNull(await WhyNot("never arrives 1")); // it keeps a hundred
    }

    [Fact]
    public async Task ARegistryWithoutTheRow_NeedsTwoPeople_WhoNameTheSameHead()
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        var heads = new PostgresRepositoryHeads(_db);
        await Run("INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, commit_sha, outcome) VALUES ('acme', 1, 'committed', 's', 'r', 'a', 'accepted')");
        Assert.NotNull(await WhyNot("a")); // an upgrade
        Assert.NotNull(await WhyNot(null)); // and a repository that was lost

        Assert.False(await heads.ConfirmAsync("a", new Audit("ann", "r1"), CancellationToken.None));
        Assert.False(await heads.ConfirmAsync("a", new Audit("ann", "r2"), CancellationToken.None));
        Assert.False(await heads.ConfirmAsync("b", new Audit("ben", "r3"), CancellationToken.None));
        Assert.NotNull(await WhyNot("a"));
        Assert.False(await Push("a", "c"));
        Assert.True(await heads.ConfirmAsync("b", new Audit("ann", "r4"), CancellationToken.None));

        Assert.Null(await WhyNot("b"));
        Assert.NotNull(await WhyNot("a"));
        await using var last = _db.CreateCommand("SELECT kind || ' ' || subject || ' ' || request_id || ' ' || commit_sha FROM tenant_events ORDER BY id DESC LIMIT 1");
        Assert.Equal("head-confirmed ann r4 b", await last.ExecuteScalarAsync());
        await heads.AcceptAsync(null, CancellationToken.None); // a recovery that accepted an empty repository
        Assert.Null(await WhyNot(null));
        Assert.NotNull(await WhyNot("b"));
    }

    /// <summary>
    /// The first of the two votes counts for an hour, for the tables it was given on, and until the service pushes.
    /// After that the second call is a first one: no single person completes an old vote.
    /// </summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("UPDATE repository_head SET asked_at = asked_at - interval '59 minutes'", true)]
    [InlineData("UPDATE repository_head SET asked_at = asked_at - interval '61 minutes'", false)]
    [InlineData("CREATE TABLE of_the_dump AS TABLE tenants; DROP TABLE tenants CASCADE; ALTER TABLE of_the_dump RENAME TO tenants", false)]
    [InlineData("a push", false)]
    public async Task AnOldVote_IsNotCompletedByOnePerson(string between, bool confirmed)
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        var heads = new PostgresRepositoryHeads(_db);
        await heads.AcceptAsync("a", CancellationToken.None);
        Assert.False(await heads.ConfirmAsync("b", new Audit("ann", "r1"), CancellationToken.None));
        if (between == "a push")
        {
            Assert.True(await Push("a", "a2"));
        }
        else if (between != "nothing")
        {
            await Run(between);
        }

        Assert.Equal(confirmed, await heads.ConfirmAsync("b", new Audit("ben", "r2"), CancellationToken.None));
        Assert.Equal(confirmed, await WhyNot("b") is null);

        if (!confirmed) // it was a first vote, and another person completes it
        {
            Assert.True(await heads.ConfirmAsync("b", new Audit("ann", "r3"), CancellationToken.None));
            Assert.Null(await WhyNot("b"));
        }
    }

    /// <summary>A dump over the tables, all of them or one, makes new tables: the row counts no more, whether it stayed or came along.</summary>
    [Theory]
    [InlineData("tenants")]
    [InlineData("tenant_events")]
    [InlineData("tenants tenant_events repository_head")]
    public async Task AfterADumpOverTheTables_TheRecordedHeadCountsNoMore(string tables)
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        await new PostgresRepositoryHeads(_db).AcceptAsync("a", CancellationToken.None);
        Assert.Null(await WhyNot("a"));

        foreach (var table in tables.Split(' '))
        {
            await Run($"CREATE TABLE of_the_dump AS TABLE {table}; DROP TABLE {table} CASCADE; ALTER TABLE of_the_dump RENAME TO {table}");
        }

        Assert.NotNull(await WhyNot("a"));
    }

    /// <summary>A registry from before the logins of the releases (ADR 0014): no tenant has a list, and the columns take nothing that is not one.</summary>
    [Fact]
    public async Task ARegistryFromBeforeTheLogins_IsUpgraded()
    {
        await RegistrySchema.ApplyAsync(_db, Settings, CancellationToken.None);
        await Run("""
            ALTER TABLE tenants DROP CONSTRAINT tenants_logins, DROP COLUMN logins, DROP COLUMN logins_leave, DROP COLUMN logins_request;
            ALTER TABLE outbox DROP CONSTRAINT outbox_kind_check;
            ALTER TABLE outbox ADD CONSTRAINT outbox_kind_check CHECK (kind IN ('onboard', 'change-tier', 'change-ring', 'suspend', 'resume', 'purge', 'open-product', 'move'))
            """);

        await RegistrySchema.ApplyAsync(_db, new RegistryMigrationOptions(), CancellationToken.None);

        var registry = new PostgresTenantRegistry(_db, TimeProvider.System);
        Assert.All(await registry.ListAsync(CancellationToken.None), t => Assert.Equal((null, null, null), (t.Logins, t.LoginsLeave, t.LoginsRequest)));
        await Run("INSERT INTO outbox (tenant_id, generation, kind) VALUES ('acme', 1, 'change-logins')");
        foreach (var good in new[] { "logins = '[\"1.8\"]', logins_leave = '[]'", "logins = '[\"1.8\"]', logins_leave = NULL", "logins_request = '0a0a0a0a'", "logins_request = NULL", "logins = NULL, logins_leave = NULL" })
        {
            await Run($"UPDATE tenants SET {good} WHERE id = 'acme'");
        }
        foreach (var bad in new[] { "logins = '[]'", "logins = '\"1.8\"'", "logins = 'null'", "logins = NULL, logins_leave = '[]'", "logins = NULL, logins_leave = NULL, logins_request = '0a0a0a0a'", "logins = '[\"1.8\"]', logins_request = '0A0a0a0a'", "logins = '[\"1.8\"]', logins_leave = '{}'", "logins = '[1, 2, 3, 4, 5]'" })
        {
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Run($"UPDATE tenants SET {bad} WHERE id = 'acme'"))).SqlState);
        }
    }
}

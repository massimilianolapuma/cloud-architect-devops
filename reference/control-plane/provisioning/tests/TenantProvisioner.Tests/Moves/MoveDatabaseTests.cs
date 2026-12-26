using Npgsql;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>
/// The lists, the fields and the password on a real PostgreSQL 17 (task services:test:db), as the tenant's own role.
/// The schema's dump is a stand-in here: pg_dump is not on the machine that runs these tests. Without
/// TENANT_MANAGER_TEST_DB these tests fail; they never skip.
/// </summary>
[Trait("Category", "Database")]
public sealed class MoveDatabaseTests : IAsyncLifetime
{
    private static readonly ListHeader Stop = new("acme", 4, 7);
    private static readonly EncryptedColumn[] Declared = [new("public.orders", "secret")];
    private readonly string _server = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
        ?? throw new InvalidOperationException("TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
    private readonly string _role = $"tenant_mv_{Guid.NewGuid():N}"[..24];
    private readonly string _password = Guid.NewGuid().ToString("N");
    private readonly FakeTransit _transit = new();
    private DbEndpoint _endpoint = null!;

    private string A => _role + "_a";
    private string B => _role + "_b";

    /// <summary>Two databases with other defaults, the same data, and another physical order in the second.</summary>
    public async Task InitializeAsync()
    {
        var server = new NpgsqlConnectionStringBuilder(_server);
        _endpoint = new DbEndpoint(server.Host!, server.Port, Encrypt: false);
        await AdminAsync($"CREATE ROLE {_role} LOGIN PASSWORD '{_password}'");
        await AdminAsync($"CREATE DATABASE {A} OWNER {_role}");
        await AdminAsync($"CREATE DATABASE {B} OWNER {_role} TEMPLATE template0 LC_COLLATE 'C' LC_CTYPE 'C'");
        await AdminAsync($"ALTER DATABASE {A} SET timezone = 'Europe/Rome'");
        await AdminAsync($"ALTER DATABASE {A} SET datestyle = 'SQL, DMY'");
        await AdminAsync($"ALTER DATABASE {B} SET timezone = 'America/New_York'");
        await AdminAsync($"ALTER DATABASE {B} SET intervalstyle = 'postgres_verbose'");
        foreach (var (db, order) in new[] { (A, "g"), (B, "md5(g::text)") })
        {
            await TenantAsync(db, $"""
                CREATE TABLE orders (code text, id bigint, body text, rate float8, at timestamptz, wait interval, raw bytea, secret text, PRIMARY KEY (code, id));
                INSERT INTO orders SELECT (array['a','B','-c','É','_d','z z','Zz','ä'])[1 + g % 8], g, 'è' || chr(9) || g, g / 3.0::float8,
                    '2026-01-01 00:00Z'::timestamptz + g * interval '61 s', g * interval '1 h 1 s', decode(md5(g::text), 'hex'), NULL
                    FROM generate_series(1, 500) g ORDER BY {order};
                CREATE TABLE log (at timestamptz, what text);
                INSERT INTO log SELECT '2026-01-01Z'::timestamptz + (g % 50) * interval '1 day', 'x' || g % 50 FROM generate_series(1, 200) g ORDER BY {order};
                CREATE SEQUENCE invoice_no; SELECT setval('invoice_no', 4711, false);
                SELECT lo_from_bytea(4242, decode(repeat('ab', 1500000), 'hex'));
                """);
            await SealAsync(db);
        }
    }

    public async Task DisposeAsync()
    {
        await AdminAsync($"DROP DATABASE IF EXISTS {A} WITH (FORCE)");
        await AdminAsync($"DROP DATABASE IF EXISTS {B} WITH (FORCE)");
        await AdminAsync($"DROP ROLE IF EXISTS {_role}");
    }

    private Task AdminAsync(string sql) => RunAsync(new NpgsqlConnectionStringBuilder(_server) { Pooling = false }, sql);

    private Task TenantAsync(string db, string sql) =>
        RunAsync(new NpgsqlConnectionStringBuilder(_server) { Pooling = false, Database = db, Username = _role, Password = _password }, sql);

    private static async Task RunAsync(NpgsqlConnectionStringBuilder to, string sql)
    {
        await using var c = new NpgsqlConnection(to.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every row gets an encrypted value, each database its own ciphertexts, through the writer under test.</summary>
    private async Task SealAsync(string db)
    {
        await using var write = await new PostgresFields(_endpoint, new DbCredential(_role, _password), db).BeginAsync(CancellationToken.None);
        var table = write.Tables.Single(t => t.Name == "public.orders");
        Assert.Equal(["code", "id"], table.Key);
        string[] codes = ["a", "B", "-c", "É", "_d", "z z", "Zz", "ä"];
        var fields = Enumerable.Range(1, 500).Select(g => new StoredField([codes[g % 8], $"{g}"], _transit.Seal("tenant-acme", $"secret {g}"))).ToList();
        Assert.Equal(500, await write.WriteAsync(table, table.Columns.Single(c => c.Name == "secret"), fields, CancellationToken.None));
        await write.CommitAsync(CancellationToken.None);
    }

    private async Task<TenantLists> ListAsync(string db, EncryptedColumn[]? declared = null)
    {
        var data = new PostgresData(_endpoint, _role, db, "17.12", (_, _, _) => Task.FromResult("\\restrict tenantlists\n\nSET x\n"));
        await using var source = await data.OpenAsync(_password, CancellationToken.None);
        return await ListBuilder.BuildAsync(source, Stop, declared ?? Declared, new FieldReading(_transit.Fields(), "tenant-acme", new byte[32]), CancellationToken.None);
    }

    [Fact]
    public async Task TheSameData_WithOtherDefaultsAndAnotherOrder_MakeEqualLists()
    {
        var (a, b) = (await ListAsync(A), await ListAsync(B));

        // The two databases have other settings on purpose, and that is all that is found.
        Assert.StartsWith("settings", Assert.Single(ListComparison.Of(a, b).Differences), StringComparison.Ordinal);
        Assert.Equal(1, a.LargeObjects.Count);
        Assert.Equal(new SequenceValue("public.invoice_no", 4711, false), Assert.Single(a.Sequences));
    }

    [Theory]
    [InlineData("UPDATE orders SET body = body || ' ' WHERE id = 7")]
    [InlineData("UPDATE orders SET at = at + interval '1 us' WHERE id = 9")]
    [InlineData("UPDATE orders SET body = chr(65279) || body WHERE id = 8")]
    [InlineData("DELETE FROM log WHERE ctid = (SELECT min(ctid) FROM log)")]
    [InlineData("SELECT setval('invoice_no', 4711, true)")]
    [InlineData("SELECT lo_put(4242, 1200000, '\\x00')")]
    public async Task AChange_IsFound(string sql)
    {
        await TenantAsync(B, sql);

        Assert.Single(ListComparison.Of(await ListAsync(A), await ListAsync(B)).Differences, d => !d.StartsWith("settings", StringComparison.Ordinal));
    }

    /// <summary>A policy that hides rows from their own owner: without row_security = off both lists would lack them.</summary>
    [Fact]
    public async Task RowsHiddenByAPolicy_AreAnError_NotAShorterList()
    {
        await TenantAsync(A, "ALTER TABLE log ENABLE ROW LEVEL SECURITY; ALTER TABLE log FORCE ROW LEVEL SECURITY");

        await Assert.ThrowsAsync<PostgresException>(() => ListAsync(A));
    }

    [Fact]
    public async Task AnUndeclaredEncryptedColumn_IsRefused() =>
        await Assert.ThrowsAsync<MoveRefusedException>(() => ListAsync(A, declared: []));

    [Fact]
    public async Task AWriteThatIsNotCommitted_LeavesNothing_AndSaysHowManyRowsItFound()
    {
        var before = await ListAsync(A);
        await using (var write = await new PostgresFields(_endpoint, new DbCredential(_role, _password), A).BeginAsync(CancellationToken.None))
        {
            var table = write.Tables.Single(t => t.Name == "public.orders");
            var found = await write.WriteAsync(table, table.Columns.Single(c => c.Name == "secret"),
                [new(["B", "1"], _transit.Seal("tenant-acme", "other")), new(["B", "999999"], "x")], CancellationToken.None);
            Assert.Equal(1, found);
        }

        Assert.Empty(ListComparison.Of(before, await ListAsync(A)).Differences);
    }

    [Fact]
    public async Task ThePasswordOfAStop_ClosesTheOldOne_AndTheEndSetsItBack()
    {
        var entries = new FakeStop();
        var login = new PostgresLogin(_endpoint, _role, A);
        var job = new StopPassword(entries, login, _password) { Pause = TimeSpan.Zero };
        await job.BeginAsync(7, CancellationToken.None);

        await using (var closed = await job.CloseAsync(7, CancellationToken.None))
        {
            Assert.Null(await login.OpenAsync(_password, CancellationToken.None));
            await closed.Session.EndOwnSessionsAsync(CancellationToken.None);
            var end = job.ReopenAsync(7, CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(end.IsCompleted); // it waits for the lock
            await closed.DisposeAsync();
            await end;
        }

        await using var again = await login.OpenAsync(_password, CancellationToken.None);
        Assert.NotNull(again);
        Assert.Null(entries.Entry);
    }

    [Fact]
    public async Task ASessionOfAnotherRole_IsCounted()
    {
        await using var other = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Pooling = false, Database = A }.ConnectionString);
        await other.OpenAsync();
        await using var session = await new PostgresLogin(_endpoint, _role, A).OpenAsync(_password, CancellationToken.None);

        Assert.Equal(1, await session!.OtherSessionsAsync(CancellationToken.None));
    }

    // ---- the arriving database

    private PostgresArrival Arriving(string db) => new(_endpoint, _role, db, TimeSpan.FromSeconds(10));

    [Fact]
    public async Task TheStateAndTheMark_AreSeen_AndTheDatabaseIsEmptied()
    {
        var mark = new LoadMark(false, 7, new string('a', 64));
        await using var held = await Arriving(B).LockAsync(_password, CancellationToken.None);
        Assert.Equal(new Dictionary<string, long> { ["public.orders"] = 500, ["public.log"] = 200 }, await held.RowsAsync(CancellationToken.None));
        Assert.Equal(new ArrivalState(HasObjects: true, null), await held.StateAsync(CancellationToken.None));

        await held.MarkAsync(mark, CancellationToken.None);
        await held.EmptyAsync(CancellationToken.None);

        Assert.Equal(new ArrivalState(HasObjects: false, mark.ToString()), await held.StateAsync(CancellationToken.None));
        await held.CheckHeldAsync(CancellationToken.None);
        await held.MarkAsync(null, CancellationToken.None);
        Assert.Equal(new ArrivalState(HasObjects: false, null), await held.StateAsync(CancellationToken.None));
    }

    /// <summary>One thing of each kind that is no table. A trusted extension, which the operator makes, does not count.</summary>
    [Theory]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql AS 'SELECT 1'", true)]
    [InlineData("CREATE SCHEMA s", true)]
    [InlineData("CREATE TYPE t AS ENUM ('a')", true)]
    [InlineData("CREATE SEQUENCE s", true)]
    [InlineData("SELECT lo_create(1)", true)]
    [InlineData("CREATE EXTENSION hstore", false)]
    [InlineData("CREATE TYPE pair AS (a int, b int)", true)]
    [InlineData("SELECT 1", false)]
    public async Task WhatCountsAsAnObject(string sql, bool counts)
    {
        await using var held = await Arriving(B).LockAsync(_password, CancellationToken.None);
        await held.EmptyAsync(CancellationToken.None);

        await TenantAsync(B, sql);

        Assert.Equal(counts, (await held.StateAsync(CancellationToken.None)).HasObjects);
    }

    /// <summary>The tenant's code can end the session with the lock: it has the same role.</summary>
    /// <summary>dblink has a composite type, whose row in pg_class does not belong to the extension. Only the operator can make it.</summary>
    [Fact]
    public async Task AnUntrustedExtension_DoesNotCount_ButATableOfTheAdministratorDoes()
    {
        await using var held = await Arriving(B).LockAsync(_password, CancellationToken.None);
        await held.EmptyAsync(CancellationToken.None);
        var admin = new NpgsqlConnectionStringBuilder(_server) { Pooling = false, Database = B };

        await RunAsync(admin, "CREATE EXTENSION dblink");
        Assert.False((await held.StateAsync(CancellationToken.None)).HasObjects);
        await RunAsync(admin, "CREATE TABLE of_the_administrator (a int PRIMARY KEY)");
        Assert.True((await held.StateAsync(CancellationToken.None)).HasObjects);
    }

    [Fact]
    public async Task ALostLock_IsNoticed()
    {
        await using var held = await Arriving(A).LockAsync(_password, CancellationToken.None);
        await TenantAsync(A, "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = current_user AND pid <> pg_backend_pid()");

        await Assert.ThrowsAnyAsync<Exception>(() => held.CheckHeldAsync(CancellationToken.None));
    }

    /// <summary>A Job killed with its node: the server has to notice it by itself, or the lock stays while the tenant is stopped.</summary>
    [Fact]
    public async Task TheServer_AsksWhetherTheJobIsStillThere()
    {
        await using var c = await MoveSession.OpenAsync(_endpoint, new DbCredential(_role, _password), A, CancellationToken.None);

        Assert.Equal("15 5 3 30000 10s", await MoveSession.ScalarAsync<string>(c,
            "SELECT string_agg(current_setting(n), ' ') FROM unnest(array['tcp_keepalives_idle', 'tcp_keepalives_interval', 'tcp_keepalives_count', 'tcp_user_timeout', 'client_connection_check_interval']) n", CancellationToken.None));
    }

    /// <summary>A tenant that puts functions of its own before the server's gets no word in the Job's sessions.</summary>
    [Fact]
    public async Task FunctionsWithTheNamesOfTheServers_AreNotCalled()
    {
        await TenantAsync(A, "CREATE FUNCTION pg_try_advisory_lock(bigint) RETURNS boolean LANGUAGE sql AS 'SELECT false'");
        await TenantAsync(A, "CREATE FUNCTION shobj_description(oid, name) RETURNS text LANGUAGE sql AS $$SELECT 'loading'$$");
        await TenantAsync(A, $"ALTER DATABASE {A} SET search_path = public, pg_catalog");

        await using var held = await Arriving(A).LockAsync(_password, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null((await held.StateAsync(CancellationToken.None)).Comment);
    }

    /// <summary>A trigger on UPDATE does not run when the fields are written, and is as it was afterwards.</summary>
    [Fact]
    public async Task TriggersAreQuiet_WhileTheFieldsAreWritten()
    {
        await TenantAsync(A, """
            CREATE FUNCTION touch() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN NEW.body := 'touched'; RETURN NEW; END$$;
            CREATE TRIGGER always BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION touch();
            ALTER TABLE orders ENABLE ALWAYS TRIGGER always;
            CREATE TRIGGER off BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION touch();
            ALTER TABLE orders DISABLE TRIGGER off;
            """);
        var before = await ListAsync(A);

        await SealAsync(A);

        Assert.Empty(ListComparison.Of(before, await ListAsync(A)).Differences);
        await using var c = await Provisioner.OpenAsync(_endpoint, _role, _password, A, CancellationToken.None);
        await using var command = new NpgsqlCommand("SELECT string_agg(tgname || tgenabled::text, ',' ORDER BY tgname) FROM pg_trigger WHERE NOT tgisinternal", c);
        Assert.Equal("alwaysA,offD", await command.ExecuteScalarAsync());
    }
}

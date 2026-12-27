using System.Text.Json;
using Npgsql;
using TenantProvisioner.Moves;
using TenantProvisioner.Tests.Moves;

namespace TenantProvisioner.Tests;

/// <summary>
/// The logins of the releases on a plain PostgreSQL 17 (task services:test:db): what a tenant's role sees of rights and
/// sessions, and what DROP ROLE refuses, are the server's own rules. The rights are given and taken with the statements
/// of the migrators, compiled from their source, on the tables of their contract. OpenBao is a stand-in. Without
/// TENANT_MANAGER_TEST_DB these tests fail; they never skip.
/// </summary>
[Trait("Category", "Database")]
public sealed class LoginsDatabaseTests : IAsyncLifetime
{
    private const string Password = "of-this-test";
    private const string Entry = "/v1/secret/data/tenants/tenant-{0}/logins";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static readonly string[] Releases = ["1.8", "1.7", "1.6"];
    private readonly string _server = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
        ?? throw new InvalidOperationException("TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
    private readonly string _id = $"lg-x{Guid.NewGuid():N}"[..12];
    private readonly FakeKv _kv = new();
    private readonly List<NpgsqlConnection> _open = [];
    private DbEndpoint _endpoint = null!;

    private string Db => TenantIds.DatabaseName(_id);

    /// <summary>A database of the same tenant beside it, as a restore keeps the damaged one.</summary>
    private string Old => Db + "_old";

    /// <summary>Another tenant, whose name begins with this one's.</summary>
    private string Near => Db + "_corp";

    private string L(string release) => LoginNames.Login(Db, release);

    public async Task InitializeAsync()
    {
        var server = new NpgsqlConnectionStringBuilder(_server);
        _endpoint = new DbEndpoint(server.Host!, server.Port, Encrypt: false);
        await AdminAsync("REVOKE CONNECT ON DATABASE postgres FROM PUBLIC"); // as on the platform's server
        foreach (var owner in new[] { Db, Near })
        {
            // As the operator makes them from the chart: the owner is a member of each login.
            await AdminAsync($"CREATE ROLE {owner} LOGIN PASSWORD '{Password}' CONNECTION LIMIT 20");
            foreach (var release in Releases)
            {
                var login = LoginNames.Login(owner, release);
                await AdminAsync($"CREATE ROLE {login} LOGIN PASSWORD '{Password}' CONNECTION LIMIT 20");
                await AdminAsync($"GRANT {login} TO {owner}");
            }
        }
        foreach (var (db, owner) in new[] { (Db, Db), (Old, Db), (Near, Near) })
        {
            await AdminAsync($"CREATE DATABASE {db} OWNER {owner}");
            await AdminAsync($"REVOKE CONNECT ON DATABASE {db} FROM PUBLIC");
        }
        await AdminAsync($"GRANT CONNECT ON DATABASE {Near} TO {LoginNames.Login(Near, "1.6")}");
        await PrepareAsync(Near, Near);
        await RightsAsync(Dbrel.Rights.Give(true, LoginNames.Login(Near, "1.6"), ["item"]), Near, Near);
    }

    public async Task DisposeAsync()
    {
        foreach (var db in new[] { Db, Old, Near })
        {
            await AdminAsync($"DROP DATABASE IF EXISTS {db} WITH (FORCE)");
        }
        foreach (var owner in new[] { Db, Near })
        {
            foreach (var role in Releases.Select(r => LoginNames.Login(owner, r)).Prepend(owner))
            {
                await AdminAsync($"DROP ROLE IF EXISTS {role}");
            }
        }
        foreach (var c in _open)
        {
            await c.DisposeAsync();
        }
        _kv.Dispose();
    }

    // ---- the server, the owner, the logins

    private Task AdminAsync(string sql, string db = "postgres") => RunAsync(new NpgsqlConnectionStringBuilder(_server) { Pooling = false, Database = db }, sql);

    private Task OwnerAsync(string sql, string? db = null, string? owner = null) =>
        RunAsync(new NpgsqlConnectionStringBuilder(_server) { Pooling = false, Database = db ?? Db, Username = owner ?? Db, Password = Password }, sql);

    private static async Task RunAsync(NpgsqlConnectionStringBuilder to, string sql)
    {
        await using var c = new NpgsqlConnection(to.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> AskAsync<T>(string sql, string? db = null)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Pooling = false, Database = db ?? Db }.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>The tables of the migrators' contract, and one of the application.</summary>
    private async Task PrepareAsync(string? db = null, string? owner = null)
    {
        await OwnerAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "testdata", "contract.sql")), db, owner);
        await OwnerAsync("CREATE SCHEMA app; CREATE TABLE app.item (id bigint); INSERT INTO release.state (one) VALUES (1)", db, owner);
    }

    private async Task RightsAsync(IEnumerable<string> statements, string? db = null, string? owner = null)
    {
        foreach (var sql in statements)
        {
            await OwnerAsync(sql, db, owner);
        }
    }

    private Task GiveAsync(string release, string? db = null) => RightsAsync(Dbrel.Rights.Give(true, L(release), ["item"]), db);

    private Task TakeAsync(string release) =>
        RightsAsync(Dbrel.Rights.Take(true, L(release), ["item"], ["state", "log", "applied", "started", "backfill", "shut", "kept_code", "copies"]));

    private Task PairAsync(string newest, string previous) => OwnerAsync($"UPDATE release.state SET newest = '{newest}', previous = '{previous}'");

    private async Task<NpgsqlConnection> SessionAsync(string role, string? db = null)
    {
        var c = await Provisioner.OpenAsync(_endpoint, role, Password, db ?? Db, CancellationToken.None);
        _open.Add(c);
        return c;
    }

    /// <summary>An old process of the product, in the middle of a transaction.</summary>
    private async Task OldProcessAsync()
    {
        var c = await SessionAsync(Db);
        await using var command = new NpgsqlCommand("BEGIN; INSERT INTO app.item VALUES (4711)", c);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Asked in another database: after the end of sessions every statement in the tenant's is cut after a millisecond.</summary>
    private Task<long> SessionsAsync(string role) => AskAsync<long>($"SELECT count(*) FROM pg_stat_activity WHERE usename = '{role}'", "postgres");

    /// <summary>The server ends a session a moment after its client has closed it.</summary>
    private async Task LeftAsync(long sessions)
    {
        for (var i = 0; i < 50 && await SessionsAsync(Db) > sessions; i++)
        {
            await Task.Delay(100);
        }
        Assert.Equal(sessions, await SessionsAsync(Db));
    }

    private Task<bool> MarkAsync() => AskAsync<bool>("SELECT owner_mark FROM release.state");

    private async Task<string?> ConnectsAsync(string role, string? db = null)
    {
        try
        {
            await using var c = await Provisioner.OpenAsync(_endpoint, role, Password, db ?? Db, CancellationToken.None);
            return null;
        }
        catch (PostgresException e)
        {
            return e.SqlState;
        }
    }

    // ---- the Job

    private async Task<Report> JobAsync(string? list, Action<string>? done = null)
    {
        var target = TenantTarget.Create(_id, "standard", Db, $"tenant-{_id}", "h.", 5432);
        var logins = await TenantLogins.ReadAsync(list is null ? null : LoginList.Parse(list), target, secret =>
            Task.FromResult(new DbCredential(Releases.Select(L).Single(l => secret == LoginNames.Secret(_id, LoginNames.Release(Db, l)!)), Password)));
        return await new Provisioner(_kv.Client(), new BaoSettings(), Wait) { Done = done ?? (_ => { }) }
            .ProvisionAsync(target, new DbCredential(Db, Password), _endpoint, CancellationToken.None, logins);
    }

    private string[] Entries() => [.. JsonDocument.Parse(_kv.Paths[string.Format(System.Globalization.CultureInfo.InvariantCulture, Entry, _id)]).RootElement.GetProperty("data").EnumerateObject().Select(p => p.Name)];

    /// <summary>All that a Job could have changed, as a text.</summary>
    private async Task<string> EverythingAsync() => string.Join('\n',
        await AskAsync<string>($"SELECT string_agg(datname || ' ' || coalesce(datacl::text, ''), ' ' ORDER BY datname) FROM pg_database WHERE datname LIKE '{Db}%'"),
        await AskAsync<string>("SELECT coalesce((SELECT string_agg(refobjid || ' ' || dbid || ' ' || classid || ' ' || objid || ' ' || objsubid, ',' ORDER BY refobjid, dbid, classid, objid, objsubid) FROM pg_shdepend JOIN pg_roles r ON r.oid = refobjid WHERE starts_with(r.rolname::text, '" + Db + "')), '')"),
        await AskAsync<string>("SELECT CASE WHEN to_regclass('release.state') IS NULL THEN 'no table' ELSE (SELECT query_to_xml('SELECT * FROM release.state', true, true, '')::text) END"),
        await SessionsAsync(Db), string.Join(',', _kv.Written));

    /// <param name="unmarked">The one thing that a refused list may change: the mark, if the owner is in the list (S14).</param>
    private async Task RefusedAsync(string list, string says, bool unmarked = false)
    {
        await LeftAsync(0);
        await OldProcessAsync();
        var before = await EverythingAsync();

        var e = await Assert.ThrowsAsync<PostconditionException>(() => JobAsync(list));

        Assert.Contains(says, e.Message, StringComparison.Ordinal);
        await LeftAsync(1);
        Assert.Equal(unmarked, await UnmarkedAsync(before));

        async Task<bool> UnmarkedAsync(string was)
        {
            const string Mark = "<owner_mark>true</owner_mark>";
            var now = await EverythingAsync();
            Assert.Equal(unmarked ? was.Replace(Mark, "<owner_mark>false</owner_mark>", StringComparison.Ordinal) : was, now);
            return was != now;
        }
    }

    // ---- who may connect, and what is handed over

    [Fact]
    public async Task TheListedLogins_MayConnect_AndTheirEntryIsWhole()
    {
        await PrepareAsync();
        await AdminAsync($"GRANT CONNECT ON DATABASE {Db} TO {L("1.6")}");

        await JobAsync("1.8,1.7");

        Assert.Equal((null, null, "42501"), (await ConnectsAsync(L("1.8")), await ConnectsAsync(L("1.7")), await ConnectsAsync(L("1.6"))));
        Assert.Equal(["r-1-8", "r-1-7"], Entries());
        Assert.Null(await ConnectsAsync(LoginNames.Login(Near, "1.6"), Near)); // begins the same, and is another tenant's
        await AdminAsync($"DROP ROLE {L("1.6")}"); // nothing holds it back
        Assert.Empty((await JobAsync("1.8,1.7")).Changes); // a second run
    }

    [Fact]
    public async Task ALoginThatTheOperatorHasNotMade_IsAnError_AndNothingIsChanged()
    {
        await PrepareAsync();
        await AdminAsync($"DROP ROLE {L("1.8")}");

        await RefusedAsync("1.8,1.7", $"the operator has not made {L("1.8")}");
    }

    // ---- who may not leave

    [Theory]
    [InlineData("GRANT USAGE ON SCHEMA app TO {0}", false)]
    [InlineData("GRANT SELECT ON app.item TO {0}", false)]
    [InlineData("GRANT INSERT (build) ON release.started TO {0}", false)]
    [InlineData("GRANT TEMPORARY ON DATABASE {1} TO {0}", false)] // on this database, and not CONNECT
    [InlineData("GRANT CONNECT ON DATABASE {1} TO {0} WITH GRANT OPTION", false)]
    [InlineData("GRANT CONNECT ON DATABASE {2} TO {0}", false)] // CONNECT, and not on this database
    [InlineData("GRANT USAGE ON SCHEMA app TO {0}", true)] // in another database
    [InlineData("GRANT SELECT ON app.item TO {0}", true)]
    public async Task ALeavingLoginWithARight_IsRefused_AndNothingIsChanged(string grant, bool inTheOther)
    {
        await PrepareAsync();
        await PrepareAsync(Old);
        await PairAsync("1.8", "1.7");
        await OwnerAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, grant, L("1.6"), Db, Old), inTheOther ? Old : Db);

        await RefusedAsync("1.8,1.7", $"{L("1.6")} has 1 right(s) in {(inTheOther ? $"database {Old}" : grant.Contains("DATABASE", StringComparison.Ordinal) ? "the server" : $"database {Db}")}");
    }

    /// <summary>
    /// After the final pass of a backfill the release before has no right any more. It is still the way back, so its login
    /// stays (S6). The same for the release that runs.
    /// </summary>
    [Theory]
    [InlineData("1.8,1.7", "1.6")]
    [InlineData("1.8,1.6", "1.7")]
    [InlineData("1.8,owner", "1.6")]
    public async Task ALoginOfThePair_IsRefused_AlsoWithoutAnyRight(string list, string leaving)
    {
        await PrepareAsync();
        await PairAsync("1.7", "1.6");
        await GiveAsync("1.6");
        await TakeAsync("1.6");
        Assert.Equal(0, await AskAsync<long>($"SELECT count(*) FROM pg_shdepend d JOIN pg_roles r ON r.oid = d.refobjid WHERE r.rolname = '{L("1.6")}'"));

        await RefusedAsync(list, $"{L(leaving)} is of a release that this database still works with");
    }

    /// <summary>The migrators' own statements: after them the login can leave, and be dropped.</summary>
    [Fact]
    public async Task WhatTheMigratorsGive_HoldsALogin_AndWhatTheyTakeSetsItFree()
    {
        await PrepareAsync();
        await PairAsync("1.8", "1.7");
        await JobAsync("1.8,1.7,1.6");
        await GiveAsync("1.6");
        await RefusedAsync("1.8,1.7", $"{L("1.6")} has ");

        await TakeAsync("1.6");
        await JobAsync("1.8,1.7");

        Assert.Equal("42501", await ConnectsAsync(L("1.6")));
        await AdminAsync($"DROP ROLE {L("1.6")}");
    }

    // ---- the owner leaves

    /// <summary>
    /// The Job is killed after each of its steps in turn, with a process of before that holds a session of the owner. At no
    /// moment is the mark there beside the session, and the next run makes everything good (R2).
    /// </summary>
    /// <param name="cameBack">The owner had left, came back into the list, and leaves once more (S14).</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledAfterAnyStep_TheMarkIsNeverBesideAnOldSession_AndTheNextRunFinishes(bool cameBack)
    {
        await PrepareAsync();
        var steps = new List<string>();
        await JobAsync("1.8", steps.Add);
        Assert.Equal(["public", "unmarked", "looked", "key", "credential", "connect", "entry", "sessions", "mark"], steps);

        foreach (var last in steps)
        {
            _kv.Paths.Clear();
            await LeftAsync(0);
            await OwnerAsync($"UPDATE release.state SET owner_mark = {cameBack}; DELETE FROM app.item");
            if (cameBack)
            {
                await JobAsync("1.8,owner");
                await LeftAsync(0);
            }
            await AdminAsync($"REVOKE CONNECT ON DATABASE {Db} FROM {L("1.8")}; GRANT CONNECT ON DATABASE {Db} TO PUBLIC, {L("1.6")}");
            await OldProcessAsync();

            await Assert.ThrowsAsync<KilledException>(() => JobAsync("1.8", step =>
            {
                if (step == last)
                {
                    throw new KilledException();
                }
            }));

            var old = await AskAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE state = 'idle in transaction' AND query LIKE '%4711%' AND pid <> pg_backend_pid()");
            Assert.False(await MarkAsync() && old > 0, $"killed after {last}: the mark is there beside the session");
            Assert.Equal(last is "sessions" or "mark" ? 0 : 1, old);
            Assert.Equal(last == "mark", await MarkAsync());

            await JobAsync("1.8");
            await LeftAsync(0);
            Assert.True(await MarkAsync());
            Assert.Equal(0, await AskAsync<long>("SELECT count(*) FROM app.item")); // its transaction was undone
            Assert.Equal((null, "42501"), (await ConnectsAsync(L("1.8")), await ConnectsAsync(L("1.6"))));
            Assert.Equal(["r-1-8"], Entries());
        }
    }

    /// <summary>A new tenant: the migrator has not made its table yet, and writes the mark itself.</summary>
    [Fact]
    public async Task WithoutTheTableOfTheReleases_TheSessionsEnd_AndThereIsNoMark()
    {
        await OwnerAsync("CREATE SCHEMA app; CREATE TABLE app.item (id bigint)");
        await OldProcessAsync();

        await JobAsync("1.8");

        await LeftAsync(0);
        Assert.False(await AskAsync<bool>("SELECT to_regnamespace('release') IS NOT NULL"));
    }

    /// <summary>Somebody may work as the owner, so the mark is false, whatever it was. A migration may be running (S14).</summary>
    [Theory]
    [InlineData("1.8,owner", true)]
    [InlineData("1.8,owner", false)]
    [InlineData(null, true)] // without a list
    [InlineData(null, false)]
    public async Task WhileTheOwnerMayBeUsed_ItsSessionsAreLeftAlone_AndTheMarkIsFalse(string? list, bool mark)
    {
        await PrepareAsync();
        await OwnerAsync($"UPDATE release.state SET owner_mark = {mark}");
        await OldProcessAsync();

        await JobAsync(list);

        Assert.False(await MarkAsync());
        Assert.Equal(1, await AskAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE state = 'idle in transaction' AND query LIKE '%4711%' AND pid <> pg_backend_pid()"));
    }

    [Fact]
    public async Task ARefusedListWithTheOwner_SetsTheMarkToFalse_AndNothingElse()
    {
        await PrepareAsync();
        await PairAsync("1.8", "1.7");
        await OwnerAsync("UPDATE release.state SET owner_mark = true");
        await GiveAsync("1.7");

        await RefusedAsync("1.8,owner", $"{L("1.7")} is of a release", unmarked: true);
        Assert.False(await MarkAsync());
    }

    /// <summary>A tenant without a list may have a table of that name for something else. The Job leaves it alone.</summary>
    [Fact]
    public async Task ATableOfTheProductWithThatName_IsNoneOfTheJobs()
    {
        await OwnerAsync("CREATE SCHEMA release; CREATE TABLE release.state (owner_mark text); INSERT INTO release.state VALUES ('ours')");

        await JobAsync(null);

        Assert.Equal("ours", await AskAsync<string>("SELECT owner_mark FROM release.state"));
    }

    /// <summary>With the mark, a session of the owner is one of the migrator with the new password: a list may not end it.</summary>
    [Fact]
    public async Task OnceTheMarkIsThere_NoSessionIsEnded()
    {
        await PrepareAsync();
        await JobAsync("1.8");
        Assert.True(await MarkAsync());
        await OldProcessAsync();

        await JobAsync("1.8,1.7");

        Assert.Equal(1, await AskAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE state = 'idle in transaction' AND query LIKE '%4711%' AND pid <> pg_backend_pid()"));
    }

    /// <summary>A product that works as the owner holds all of its 20 connections. The Job waits until one is free (R12).</summary>
    [Fact]
    public async Task AFullPool_IsWaitedFor()
    {
        await PrepareAsync();
        await LeftAsync(0);
        var pool = new List<NpgsqlConnection>();
        for (var i = 0; i < 20; i++)
        {
            pool.Add(await SessionAsync(Db));
        }
        Assert.Equal("53300", await ConnectsAsync(Db));

        var job = JobAsync("1.8,owner");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(job.IsCompleted);
        foreach (var c in pool)
        {
            await c.CloseAsync();
        }

        await job;
        Assert.Null(await ConnectsAsync(L("1.8")));
    }

    // ---- the end of sessions, at a purge and in a stop

    [Fact]
    public async Task AtAPurge_TheSessionsOfOwnerAndLoginsEnd_AndANeighboursDoNot()
    {
        await PrepareAsync();
        await JobAsync("1.8,1.7,owner");
        await SessionAsync(Db);
        await SessionAsync(L("1.8"));
        await SessionAsync(L("1.7"));
        var neighbour = await SessionAsync(LoginNames.Login(Near, "1.6"), Near);

        await Provisioner.EndSessionsAsync(_endpoint, new DbCredential(Db, Password), Db, Wait, CancellationToken.None, logins: LoginList.Parse("1.8,1.7,owner"));

        await LeftAsync(0);
        Assert.Equal((0, 0), (await SessionsAsync(L("1.8")), await SessionsAsync(L("1.7"))));
        Assert.Equal(1, await new NpgsqlCommand("SELECT 1", neighbour).ExecuteScalarAsync());
        await AdminAsync($"DROP DATABASE {Db}");
    }

    /// <summary>Every open login of this tenant, listed or not, and no role whose name only looks like one (S13).</summary>
    [Fact]
    public async Task InAStop_TheOpenLoginsAreFound_ByTheirWholeNames()
    {
        await AdminAsync($"CREATE ROLE {Db}_1_6 LOGIN PASSWORD '{Password}'"); // of the tenant <id>-1-6
        try
        {
            await using var session = await new PostgresLogin(_endpoint, Db, Db, Wait, LoginList.Parse("1.8").Roles(Db)).OpenAsync(Password, CancellationToken.None);
            Assert.Equal([L("1.6"), L("1.7"), L("1.8")], await session!.OpenLoginsAsync(CancellationToken.None));

            await AdminAsync($"ALTER ROLE {L("1.8")} NOLOGIN; ALTER ROLE {L("1.7")} NOLOGIN");
            Assert.Equal([L("1.6")], await session.OpenLoginsAsync(CancellationToken.None)); // in no list
            await AdminAsync($"DROP ROLE {L("1.6")}");
            Assert.Empty(await session.OpenLoginsAsync(CancellationToken.None));
            await AdminAsync($"DROP ROLE {L("1.8")}; DROP ROLE {L("1.7")}");
            Assert.Empty(await session.OpenLoginsAsync(CancellationToken.None)); // a tenant without any
        }
        finally
        {
            await AdminAsync($"DROP ROLE IF EXISTS {Db}_1_6");
        }
    }

    [Fact]
    public async Task InAStop_TheSessionsOfTheLoginsEndWithTheOwners()
    {
        await PrepareAsync();
        await JobAsync("1.8,owner");
        await SessionAsync(L("1.8"));
        var neighbour = await SessionAsync(LoginNames.Login(Near, "1.6"), Near);
        await using var session = await new PostgresLogin(_endpoint, Db, Db, Wait, LoginList.Parse("1.8,owner").Roles(Db)).OpenAsync(Password, CancellationToken.None);

        for (var i = 0; i < 50 && await session!.OtherSessionsAsync(CancellationToken.None) > 0; i++)
        {
            await session.EndOwnSessionsAsync(CancellationToken.None);
            await Task.Delay(100);
        }

        Assert.Equal(0, await session!.OtherSessionsAsync(CancellationToken.None));
        Assert.Equal(1, await new NpgsqlCommand("SELECT 1", neighbour).ExecuteScalarAsync());
    }
}

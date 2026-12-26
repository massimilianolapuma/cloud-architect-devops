using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Dbrel;

public static class Env
{
    public static string Get(string name, string fallback = "") => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
    public static bool Break(string what) => Get("DR_BREAK").Split(',').Contains(what);
    public static double Seconds(string name, string fallback) => double.Parse(Get(name, fallback), System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class Stop(int code, string why) : Exception(why)
{
    public int Code => code;
    public static Stop Refused(string why) => new(11, $"refused: {why}");
}

/// <summary>What differs between PostgreSQL and SQL Server for the rules of the migrator.</summary>
public static class Db
{
    public static readonly bool Pg = Env.Get("DR_ENGINE", "postgres") == "postgres";
    public static readonly string Name = Env.Get("DR_DB");
    public static string Owner => Name; // the owner of a tenant's database has the database's name
    public static string Login(string release) => Names.Login(Owner, release);
    /// <summary>Of these roles or users, the logins of this tenant's releases.</summary>
    public static List<string> Own(IEnumerable<string> names) => [.. names.Where(n => Names.Release(Owner, n) is not null)];
    /// <summary>A server that several tenants share: the migrator may not end sessions there and raises a barrier.</summary>
    public static readonly bool Shared = Env.Get("DR_SHARED") == "1";

    public static DbConnection Open(string? user = null, string? db = null)
    {
        var (host, database, name, password) = (Env.Get("DR_HOST", "127.0.0.1"), db ?? Name, user ?? Env.Get("DR_USER"), Env.Get("DR_PASSWORD"));
        var (verify, ca) = Tls.Rule(host, Env.Get("DR_DB_CA"));
        // SqlClient has no option for a CA file; ServerCertificate asks for one exact certificate, not for a CA.
        if (!Pg && ca is not null) { throw new Stop(2, "SqlClient takes no CA file: leave DR_DB_CA empty and add the CA to the trust of the system (on Linux, SSL_CERT_FILE names the file)"); }
        DbConnection c = Pg
            ? new NpgsqlConnection(new NpgsqlConnectionStringBuilder { Host = host, Port = int.Parse(Env.Get("DR_PORT", "5432")), Database = database, Username = name, Password = password, SslMode = verify ? SslMode.VerifyFull : SslMode.Prefer, RootCertificate = ca, Pooling = false, Timeout = 10, CommandTimeout = 0 }.ConnectionString)
            : new SqlConnection(new SqlConnectionStringBuilder { DataSource = $"{host},{Env.Get("DR_PORT", "1433")}", InitialCatalog = database, UserID = name, Password = password, Encrypt = SqlConnectionEncryptOption.Mandatory, TrustServerCertificate = !verify, Pooling = false, ConnectTimeout = 10, CommandTimeout = 0, ConnectRetryCount = 0 }.ConnectionString);
        try { c.Open(); } catch { c.Dispose(); throw; }
        if (!Pg) { Run(c, "SET XACT_ABORT ON"); }
        return c;
    }

    /// <summary>In the migrator's session, not on the server. Lock below statement below Job.</summary>
    public static void Limits(DbConnection c)
    {
        var (lockS, statementS) = (Env.Get("DR_LOCK_SECONDS", "5"), Env.Get("DR_STATEMENT_SECONDS", "120"));
        Run(c, Pg
            ? $"SET lock_timeout = '{lockS}s'; SET statement_timeout = '{statementS}s'; SET client_connection_check_interval = '1s'; SET client_min_messages = warning"
            : $"SET LOCK_TIMEOUT {int.Parse(lockS) * 1000}; SET XACT_ABORT ON");
    }

    private static DbCommand Command(DbConnection c, string sql, object?[] args, DbTransaction? t)
    {
        var k = c.CreateCommand();
        k.CommandText = sql;
        k.Transaction = t;
        for (var i = 0; i < args.Length; i++)
        {
            var p = k.CreateParameter();
            p.ParameterName = $"p{i}";
            p.Value = args[i] ?? DBNull.Value;
            if (args[i] is string && p is SqlParameter s) { s.SqlDbType = SqlDbType.VarChar; }
            if (args[i] is null) { p.DbType = DbType.String; }
            k.Parameters.Add(p);
        }
        return k;
    }

    public static int Run(DbConnection c, string sql, params object?[] args) => RunIn(c, null, sql, args);
    public static int RunIn(DbConnection c, DbTransaction? t, string sql, params object?[] args)
    {
        using var k = Command(c, sql, args, t);
        return k.ExecuteNonQuery();
    }

    public static List<object?[]> Rows(DbConnection c, string sql, params object?[] args) => RowsIn(c, null, sql, args);
    public static List<object?[]> RowsIn(DbConnection c, DbTransaction? t, string sql, params object?[] args)
    {
        using var k = Command(c, sql, args, t);
        using var r = k.ExecuteReader();
        var all = new List<object?[]>();
        while (r.Read())
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) { row[i] = r.IsDBNull(i) ? null : r.GetValue(i); }
            all.Add(row);
        }
        return all;
    }
    public static List<string> Column(DbConnection c, string sql, params object?[] args) => [.. Rows(c, sql, args).Select(r => (string)r[0]!)];
    public static long Count(DbConnection c, string sql, params object?[] args) => Convert.ToInt64(Rows(c, sql, args)[0][0]);

    public static bool Table(DbConnection c, string name, DbTransaction? t = null) =>
        RowsIn(c, t, Pg ? "SELECT to_regclass(@p0)::text" : "SELECT OBJECT_NAME(OBJECT_ID(@p0))", name)[0][0] is not null;

    public static string? Sqlstate(Exception e) => e switch
    {
        PostgresException p => p.SqlState,
        SqlException s => s.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => e.InnerException is { } i ? Sqlstate(i) : null,
    };
    /// <summary>Lock limit, deadlock, statement time-out, a lost connection: a second run may work.</summary>
    public static bool Busy(Exception e) => e is TimeoutException || Sqlstate(e) is null or "55P03" or "40P01" or "57P01" or "08006" or "1222" or "1205" or "-2" or "596" or "10054" or "0";
    public static bool Locked(Exception e) => Sqlstate(e) is "55P03" or "1222" || (e is TimeoutException || e.InnerException is TimeoutException);
    public static string One(Exception e) => $"{Sqlstate(e) ?? e.GetType().Name}: {(e.InnerException is DbException i ? i : e).Message.Split('\n')[0].Trim()}";

    // --- logins and rights --------------------------------------------------------------------------

    public static string Q(string name) => Pg ? $"\"{name}\"" : $"[{name}]";

    public static List<string> Logins(DbConnection c) => Own(Pg
        ? Column(c, "SELECT rolname::text FROM pg_roles WHERE pg_has_role(@p0, oid, 'USAGE')", Owner)
        : Column(c, "SELECT name FROM sys.database_principals WHERE type = 'S'"));

    private static List<string> Tables(DbConnection c, DbTransaction? t, string schema) =>
        [.. RowsIn(c, t, Pg ? "SELECT tablename::text FROM pg_tables WHERE schemaname = @p0" : "SELECT t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @p0", schema).Select(r => (string)r[0]!)];

    public static void TakeRights(DbConnection c, DbTransaction t, IEnumerable<string> logins)
    {
        foreach (var n in logins)
        {
            foreach (var schema in new[] { "app", "release" })
            {
                foreach (var table in Tables(c, t, schema)) { RunIn(c, t, $"REVOKE ALL {(Pg ? "" : "PRIVILEGES ")}ON {schema}.{Q(table)} FROM {Q(n)}"); }
            }
            if (Pg) { RunIn(c, t, $"REVOKE ALL (build) ON release.started FROM {Q(n)}"); }
        }
    }

    /// <summary>
    /// The barrier: an exclusive lock on every table of the tenant, in the transaction that takes the rights.
    /// It waits for every open transaction; at the lock limit the whole transaction is undone.
    /// </summary>
    public static void Barrier(DbConnection c, DbTransaction t)
    {
        foreach (var table in Tables(c, t, "app"))
        {
            RunIn(c, t, Pg ? $"LOCK TABLE app.{Q(table)} IN ACCESS EXCLUSIVE MODE" : $"DECLARE @x int; SELECT @x = COUNT(*) FROM app.{Q(table)} WITH (TABLOCKX, HOLDLOCK) WHERE 1 = 0");
        }
    }

    public static void GiveRights(DbConnection c, DbTransaction t, IEnumerable<string?> releases, Action<string> say)
    {
        var there = RowsIn(c, t, Pg ? "SELECT rolname::text FROM pg_roles" : "SELECT name FROM sys.database_principals").Select(r => (string)r[0]!).ToHashSet();
        foreach (var r in releases.OfType<string>())
        {
            var n = Login(r);
            if (!there.Contains(n)) { say($"login of {r} does not exist: no rights given"); continue; }
            if (Pg) { RunIn(c, t, $"GRANT USAGE ON SCHEMA app, release TO {Q(n)}"); }
            foreach (var table in Tables(c, t, "app")) { RunIn(c, t, $"GRANT SELECT, INSERT, UPDATE, DELETE ON app.{Q(table)} TO {Q(n)}"); }
            foreach (var table in new[] { "state", "applied", "backfill", "copies" }) { RunIn(c, t, $"GRANT SELECT ON release.{table} TO {Q(n)}"); }
            RunIn(c, t, Pg ? $"GRANT INSERT (build) ON release.started TO {Q(n)}" : $"GRANT INSERT ON release.started TO {Q(n)}");
        }
    }

    public static bool HasRights(DbConnection c, string login, DbTransaction? t = null) => Convert.ToInt64(RowsIn(c, t, Pg
        ? "SELECT count(*) FROM pg_class t, aclexplode(t.relacl) a JOIN pg_roles r ON r.oid = a.grantee WHERE t.oid = to_regclass('app.item') AND r.rolname = @p0"
        : "SELECT COUNT(*) FROM sys.database_permissions p JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id WHERE p.class = 1 AND p.major_id = OBJECT_ID('app.item') AND u.name = @p0", login)[0][0]) > 0;

    public static void EndSessions(DbConnection c, IReadOnlyCollection<string> logins)
    {
        if (logins.Count == 0 || Env.Break("keep-sessions")) { return; }
        var end = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            long left = 0;
            foreach (var n in logins)
            {
                if (Pg) { left += Count(c, "SELECT count(*) FILTER (WHERE pg_terminate_backend(pid) IS NOT NULL) FROM pg_stat_activity WHERE usename = @p0 AND datname = current_database()", n); continue; }
                foreach (var s in Rows(c, "SELECT CAST(session_id AS int) FROM sys.dm_exec_sessions WHERE login_name = @p0", n))
                {
                    left++;
                    try { Run(c, $"KILL {(int)s[0]!}"); } catch (SqlException e) when (e.Number is 6106 or 6104 or 6107) { /* already gone */ }
                }
            }
            if (left == 0) { return; }
            if (DateTime.UtcNow > end) { throw new Stop(12, "busy: sessions of an older release do not end"); }
            Thread.Sleep(50);
        }
    }

    /// <summary>One migrator for the tenant, on a second connection. Free when the process ends.</summary>
    public static DbConnection TakeLock(double seconds)
    {
        var c = Open();
        if (Pg) { Run(c, "SET client_connection_check_interval = '1s'"); }
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var got = Pg
                ? (bool)Rows(c, "SELECT pg_try_advisory_lock(hashtext('release-migrator'))")[0][0]!
                : Convert.ToInt32(Rows(c, "DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'release-migrator', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 200; SELECT @r")[0][0]) >= 0;
            if (got) { return c; }
            if (DateTime.UtcNow > end) { c.Dispose(); throw new Stop(12, "busy: another migrator has the tenant's lock"); }
            Thread.Sleep(200);
        }
    }
}

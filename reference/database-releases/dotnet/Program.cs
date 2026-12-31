using System.Data.Common;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dbrel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

// The same verbs as python/dbrel.py: migrate [--until-shut], backfill, app, serve, admin, tool-alone; and
// sql <folder>, which writes the SQL that EF Core generates, for the class check.
try
{
    switch (args.FirstOrDefault())
    {
        case "migrate": Migrator.Run(args.Contains("--until-shut")); break;
        case "backfill": Migrator.Backfill(); break;
        case "tool-alone": Migrator.Tool(); Migrator.Say("the tool ended without an error"); break;
        case "app": Lines(new App().Do); break;
        case "serve": Serve(); break;
        case "admin": Lines(new Admin().Do); break;
        case "sql": Generate(args[1]); break;
        default: throw new Stop(2, "unknown command");
    }
    return 0;
}
catch (Stop e) { Migrator.Say(e.Message); return e.Code; }
catch (DbException e) { Migrator.Say($"busy: {Db.One(e)}"); return Db.Busy(e) ? 12 : 1; }

static void Lines(Func<JsonObject, JsonNode?> run)
{
    while (Console.ReadLine() is { } line)
    {
        var o = new JsonObject();
        try { o["ok"] = run(JsonNode.Parse(line)!.AsObject()); }
        catch (Exception e) { o["error"] = Db.One(e); }
        Migrator.Say(o.ToJsonString());
    }
}

// The application in a Pod: writes one item every second, until SIGTERM.
static void Serve()
{
    var app = new App();
    using var stop = new ManualResetEventSlim();
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; stop.Set(); });
    var release = int.Parse(Migrator.Me.Release.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture);
    var started = false;
    for (var n = 1; !stop.IsSet; n++)
    {
        try
        {
            if (!started)
            {
                app.Do(new JsonObject { ["op"] = "start" });
                started = true;
                Migrator.Say($"{Migrator.Name} started as {Env.Get("DR_USER")}");
                File.WriteAllText("/tmp/ready", "");
            }
            app.Do(new JsonObject { ["op"] = "put", ["id"] = 1000L + release, ["label"] = Migrator.Name, ["number"] = 1000L + (10 * release) + (n % 10) });
        }
        catch (Exception e) { Migrator.Say(Db.One(e)); }
        stop.Wait(1000);
    }
}

static void Generate(string folder)
{
    foreach (var pg in new[] { true, false })
    {
        using var db = new MigratorContext(null, pg, Migrator.All.Values.Select(m => m.File).ToHashSet());
        var assembly = db.GetService<IMigrationsAssembly>();
        var generator = db.GetService<IMigrationsSqlGenerator>();
        Directory.CreateDirectory(Path.Combine(folder, pg ? "postgres" : "sqlserver"));
        foreach (var (id, type) in assembly.Migrations)
        {
            var m = assembly.CreateMigration(type, db.Database.ProviderName!);
            File.WriteAllText(Path.Combine(folder, pg ? "postgres" : "sqlserver", $"{id}.sql"), string.Concat(generator.Generate(m.UpOperations, null).Select(k => k.CommandText.TrimEnd().TrimEnd(';') + ";\n")));
        }
    }
}

/// <summary>What one release writes and reads. It works on the columns that it knows, and on no others.</summary>
internal sealed class App
{
    private readonly string shape = Migrator.Me.Shape;
    private DbConnection? c;
    private DbTransaction? t;

    public App()
    {
        if (Env.Get("DR_USER") != Db.Login(Migrator.Me.Release)) { throw new Stop(3, $"this build is {Migrator.Me.Release} and got the credential of {Env.Get("DR_USER")}"); }
    }

    private DbConnection Conn()
    {
        if (c?.State == System.Data.ConnectionState.Open) { return c; }
        c?.Dispose();
        t = null;
        return c = Db.Open();
    }

    private string Put(JsonObject q)
    {
        var code = (string?)q["code"];
        var number = (long?)q["number"];
        code ??= Migrator.ToCode(number);
        number ??= Migrator.ToNumber(code);
        if (shape == "R0") { if (code is null || code.Length > 8) { throw new InvalidOperationException("refused: not a code"); } }
        else if (shape != "R4" && !(Migrator.Exact(code) && code!.Length <= 8 && Migrator.ToNumber(code) == number)) { throw new InvalidOperationException("refused: from R1 until R4 only values that both shapes hold exactly"); }
        else if (number is null) { throw new InvalidOperationException("refused: not a number"); }
        var status = (string?)q["status"] ?? "active";
        if (status is not ("active" or "held") && !(status == "paused" && (shape is "R3" or "R4" || (shape == "R2" && Env.Break("new-value-early"))))) { throw new InvalidOperationException($"refused: {Migrator.Me.Release} does not write status {status}"); }

        var cols = new List<(string Name, object? Value)> { ("label", (string?)q["label"]), ("status", status) };
        if (shape is "R0" or "R1" or "R2") { cols.Add(("code", code)); }
        if (shape != "R0") { cols.Add(("number", number)); }
        var id = (long)q["id"]!;
        var values = cols.Select(x => x.Value).Prepend(id).ToArray();
        var conn = Conn();
        if (Env.Break("replace-record")) { Db.RunIn(conn, t, "DELETE FROM app.item WHERE id = @p0", id); }
        var slow = q["slow"] is null ? "" : Db.Pg ? " AND pg_sleep(4) IS NOT NULL"
            : " AND (SELECT SUM(CAST(a.column_id AS bigint) * b.column_id % 7) FROM sys.all_columns a CROSS JOIN (SELECT TOP 3000 column_id FROM sys.all_columns) b) > 0"; // some seconds of work that the server cannot shorten
        var changed = Db.RunIn(conn, t, $"UPDATE app.item SET {string.Join(", ", cols.Select((x, i) => $"{x.Name} = @p{i + 1}"))} WHERE id = @p0{slow}", values);
        if (changed == 0) { Db.RunIn(conn, t, $"INSERT INTO app.item (id, {string.Join(", ", cols.Select(x => x.Name))}) VALUES (@p0, {string.Join(", ", cols.Select((_, i) => $"@p{i + 1}"))})", values); }
        return "stored";
    }

    private JsonObject Rows()
    {
        var old = shape is "R0" or "R1" && !Env.Break("move-both");
        var all = new JsonObject();
        foreach (var r in Db.RowsIn(Conn(), t, $"SELECT id, label, {(old ? "code" : "number")}, status FROM app.item ORDER BY id"))
        {
            var status = (string)r[3]!;
            if (status is not ("active" or "held") && !(status == "paused" && shape is "R2" or "R3" or "R4")) { throw new InvalidOperationException($"cannot read status {status} of item {r[0]}"); }
            var (code, number) = old ? ((string?)r[2], Migrator.ToNumber((string?)r[2])) : (Migrator.ToCode((long?)r[2]), (long?)r[2]);
            all[$"{r[0]}"] = new JsonObject { ["label"] = (string?)r[1], ["number"] = number, ["code"] = code, ["status"] = status };
        }
        return all;
    }

    public JsonNode? Do(JsonObject q)
    {
        var op = (string)q["op"]!;
        if (op == "freeze-put")
        {
            using (var stop = Process.Start("/bin/kill", ["-STOP", $"{Environment.ProcessId}"])) { stop.WaitForExit(); }
            Thread.Sleep(50);
            op = "put";
        }
        switch (op)
        {
            case "put": return Put(q);
            case "rows": return Rows();
            case "start": Db.RunIn(Conn(), t, "INSERT INTO release.started (build) VALUES (@p0)", Migrator.Name); return "started";
            case "del": return Db.RunIn(Conn(), t, "DELETE FROM app.item WHERE id = @p0", (long)q["id"]!);
            case "sql": return Db.RunIn(Conn(), t, (string)q["sql"]!);
            case "begin": t = Conn().BeginTransaction(); return "begun";
            case "commit":
                try { (t ?? throw new InvalidOperationException("no transaction")).Commit(); } finally { t = null; }
                return "committed";
            default: throw new InvalidOperationException($"no operation {op}");
        }
    }
}

/// <summary>For the proof only: the platform's part (database, logins, mark) and a view of the facts, as administrator.</summary>
internal sealed class Admin
{
    private DbConnection? held;

    private static T With<T>(Func<DbConnection, T> run, string? db = null)
    {
        using var c = Db.Open(Env.Get("DR_ADMIN"), db);
        return run(c);
    }
    private static string Lit(string s) => $"'{s.Replace("'", "''")}'";
    private static readonly string Password = Env.Get("DR_PASSWORD");
    private static readonly string Moment = $"moment_{Db.Name}";
    private static string System0 => Db.Pg ? "postgres" : "master";
    private static void Drop(DbConnection c, string db) => Db.Run(c, Db.Pg ? $"DROP DATABASE IF EXISTS {Db.Q(db)} WITH (FORCE)"
        : $"IF DB_ID('{db}') IS NOT NULL BEGIN IF DATABASEPROPERTYEX('{db}', 'Status') = 'ONLINE' ALTER DATABASE {Db.Q(db)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {Db.Q(db)} END");

    private static void DropLogin(DbConnection c, string login) // SQL Server refuses while a session that was ended is still there
    {
        for (var i = 0; ; i++) { try { Db.Run(c, $"DROP LOGIN {Db.Q(login)}"); break; } catch (DbException) when (i < 50) { Thread.Sleep(100); } }
    }

    private static string Reset() => With(c =>
    {
        Drop(c, Db.Name);
        var (o, b) = (Db.Q(Db.Owner), Db.Q($"backup_{Db.Name}"));
        if (Db.Pg)
        {
            foreach (var r in Db.Own(Db.Column(c, "SELECT rolname::text FROM pg_roles")).Append(Db.Owner)) { Db.Run(c, $"DROP ROLE IF EXISTS {Db.Q(r)}"); }
            Db.Run(c, $"DROP ROLE IF EXISTS {b}; CREATE ROLE {b} LOGIN CREATEDB PASSWORD {Lit(Password)}; GRANT pg_read_all_data TO {b}; CREATE ROLE {o} LOGIN PASSWORD {Lit(Password)}");
            Db.Run(c, $"CREATE DATABASE {o} OWNER {o}");
            Db.Run(c, $"REVOKE CONNECT ON DATABASE {o} FROM PUBLIC; GRANT CONNECT ON DATABASE {o} TO {b}");
            return "ready";
        }
        var all = Db.Column(c, "SELECT name FROM sys.server_principals WHERE type = 'S'");
        foreach (var r in Db.Own(all).Concat(all.Where(n => n == Db.Owner)))
        {
            foreach (var s in Db.Rows(c, "SELECT CAST(session_id AS int) FROM sys.dm_exec_sessions WHERE login_name = @p0", r)) { try { Db.Run(c, $"KILL {(int)s[0]!}"); } catch (DbException) { /* gone */ } }
            DropLogin(c, r);
        }
        Db.Run(c, $"CREATE LOGIN {o} WITH PASSWORD = {Lit(Password)}; CREATE DATABASE {o}");
        Db.Run(c, $"USE {o}; CREATE USER {o} FOR LOGIN {o}; ALTER ROLE db_owner ADD MEMBER {o}");
        // On the server of one tenant only: both rights are for the whole server.
        if (!Db.Shared) { Db.Run(c, $"USE master; GRANT ALTER ANY CONNECTION TO {o}; GRANT VIEW SERVER PERFORMANCE STATE TO {o}"); }
        return "ready";
    }, System0);

    private static string Logins(JsonObject q) => With(c =>
    {
        foreach (var r in q["releases"]!.AsArray())
        {
            var (name, n, o) = (Db.Login((string)r!), Db.Q(Db.Login((string)r!)), Db.Q(Db.Owner));
            if (Db.Pg)
            {
                if (Db.Count(c, "SELECT count(*) FROM pg_roles WHERE rolname = @p0", name) == 0) { Db.Run(c, $"CREATE ROLE {n} LOGIN"); }
                Db.Run(c, $"ALTER ROLE {n} PASSWORD {Lit(Password)}; GRANT {n} TO {o} WITH INHERIT TRUE, SET FALSE; GRANT CONNECT ON DATABASE {o} TO {n}");
                continue;
            }
            if (Db.Count(c, "SELECT COUNT(*) FROM sys.server_principals WHERE name = @p0", name) == 0) { Db.Run(c, $"CREATE LOGIN {n} WITH PASSWORD = {Lit(Password)}"); }
            else { Db.Run(c, $"ALTER LOGIN {n} WITH PASSWORD = {Lit(Password)}"); }
            if (Db.Count(c, "SELECT COUNT(*) FROM sys.database_principals WHERE name = @p0", name) == 0) { Db.Run(c, $"CREATE USER {n} FOR LOGIN {n}"); }
            else { Db.Run(c, $"ALTER USER {n} WITH LOGIN = {n}"); }
            Db.Run(c, $"GRANT CONNECT TO {n}");
        }
        return "made";
    });

    /// <summary>What a login has in this database, without the right to connect, which is the platform's.</summary>
    private static List<string> Holds(string login) => With(c => Db.Rows(c, Db.Pg
        ? "SELECT pg_describe_object(d.classid, d.objid, d.objsubid) FROM pg_shdepend d JOIN pg_roles r ON r.oid = d.refobjid JOIN pg_database b ON b.oid = d.dbid WHERE d.refclassid = 'pg_authid'::regclass AND r.rolname = @p0 AND b.datname = current_database()"
        : "SELECT p.permission_name, p.class_desc, OBJECT_NAME(p.major_id) FROM sys.database_permissions p JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id WHERE u.name = @p0 AND p.type <> 'CO'", login)
        .Select(r => string.Join(' ', r)).Order().ToList());

    /// <summary>The platform takes back what it gave, the right to connect, and the login. Nothing that the migrator gave.</summary>
    private static string Leave(string login) => With(c =>
    {
        if (Db.Pg)
        {
            using var t = c.BeginTransaction();
            Db.RunIn(c, t, $"REVOKE CONNECT ON DATABASE {Db.Q(Db.Name)} FROM {Db.Q(login)}");
            Db.RunIn(c, t, $"DROP ROLE {Db.Q(login)}");
            t.Commit();
        }
        else { Db.Run(c, $"DROP USER {Db.Q(login)}"); DropLogin(c, login); }
        return "dropped";
    });

    private static string Snapshot() => With(c =>
    {
        Drop(c, Moment);
        if (Db.Pg)
        {
            Db.Rows(c, "SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE datname = @p0", Db.Name);
            Db.Run(c, $"CREATE DATABASE {Db.Q(Moment)} TEMPLATE {Db.Q(Db.Name)}");
        }
        else { Db.Run(c, $"BACKUP DATABASE {Db.Q(Db.Name)} TO DISK = '/var/opt/mssql/data/{Moment}.bak' WITH COPY_ONLY, INIT, FORMAT"); }
        return "kept";
    }, System0);

    private static string Restore()
    {
        With(c =>
        {
            Drop(c, Db.Name);
            if (Db.Pg) { Db.Run(c, $"ALTER DATABASE {Db.Q(Moment)} RENAME TO {Db.Q(Db.Name)}"); Db.Run(c, $"ALTER DATABASE {Db.Q(Db.Name)} OWNER TO {Db.Q(Db.Owner)}"); }
            else { Db.Run(c, $"RESTORE DATABASE {Db.Q(Db.Name)} FROM DISK = '/var/opt/mssql/data/{Moment}.bak' WITH RECOVERY"); }
            return 0;
        }, System0);
        return With(c => // no right comes back with it: the migrator has to give them
        {
            using var t = c.BeginTransaction();
            Db.TakeRights(c, t, Db.Own(Db.RowsIn(c, t, Db.Pg ? "SELECT rolname::text FROM pg_roles" : "SELECT name FROM sys.database_principals WHERE type = 'S'").Select(r => (string)r[0]!)));
            t.Commit();
            return "restored";
        });
    }

    private static JsonObject? View() => With(c =>
    {
        if (!Db.Table(c, "release.state")) { return null; }
        var f = Migrator.Read(c);
        var there = Db.Table(c, "app.item");
        JsonArray Arr(IEnumerable<string?> s) => new([.. s.Select(x => (JsonNode?)x)]);
        var b = Db.Rows(c, "SELECT status, position FROM release.backfill");
        var names = Db.Pg ? Db.Own(Db.Column(c, "SELECT rolname::text FROM pg_roles")) : Db.Logins(c);
        return new JsonObject
        {
            ["pair"] = Arr([f.Newest, f.Previous]), ["newestBuild"] = f.NewestBuild, ["isNew"] = f.New, ["last"] = f.Last, ["list"] = Arr(f.List.Order()), ["shut"] = Arr(f.Shut.Order()),
            ["rights"] = Arr(there ? names.Where(n => Db.HasRights(c, n)).Select(n => Names.Release(Db.Owner, n)).Order() : []),
            ["backfill"] = b.Count == 0 ? null : (string?)b[0][0], ["position"] = b.Count == 0 ? null : (long?)b[0][1],
            ["columns"] = Arr(Columns(c)),
            ["indexes"] = Arr(!there ? [] : Db.Column(c, Db.Pg ? "SELECT c.relname || CASE WHEN i.indisvalid THEN '' ELSE ' INVALID' END FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE i.indrelid = 'app.item'::regclass ORDER BY 1" : "SELECT name FROM sys.indexes WHERE object_id = OBJECT_ID('app.item') ORDER BY 1")),
            ["copies"] = Db.Count(c, "SELECT count(*) FROM release.copies"),
            ["kept"] = new JsonArray([.. Db.Rows(c, "SELECT item, value, settled FROM release.kept_code ORDER BY 1, 2").Select(r => (JsonNode)new JsonArray((long)r[0]!, (string)r[1]!, (bool)r[2]!))]),
        };
    });
    private static List<string> Columns(DbConnection c) => Db.Column(c, Db.Pg ? "SELECT column_name::text FROM information_schema.columns WHERE table_schema = 'app' AND table_name = 'item' ORDER BY 1" : "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID('app.item') ORDER BY 1");

    private static JsonObject Rows() => With(c =>
    {
        var cols = Columns(c).Where(x => x is "code" or "number").ToList();
        var all = new JsonObject();
        foreach (var r in Db.Rows(c, $"SELECT id, label, status, {string.Join(", ", cols)} FROM app.item ORDER BY id"))
        {
            var row = new JsonObject { ["label"] = (string?)r[1], ["status"] = (string?)r[2] };
            for (var i = 0; i < cols.Count; i++) { row[cols[i]] = r[i + 3] is long n ? n : (string?)r[i + 3]; }
            all[$"{r[0]}"] = row;
        }
        return all;
    });

    public JsonNode? Do(JsonObject q)
    {
        switch ((string)q["op"]!)
        {
            case "reset": return Reset();
            case "names": return new JsonArray([.. With(c => Db.Own(Db.Column(c, Db.Pg ? "SELECT rolname::text FROM pg_roles" : "SELECT name FROM sys.server_principals WHERE type = 'S'")), System0).Order().Select(n => (JsonNode)n)]);
            case "remove": Reset(); return With(c => { Drop(c, Db.Name); if (Db.Pg) { Db.Run(c, $"DROP ROLE {Db.Q($"backup_{Db.Name}")}"); } Db.Run(c, $"DROP {(Db.Pg ? "ROLE" : "LOGIN")} {Db.Q(Db.Owner)}"); return "gone"; }, System0);
            case "logins": return Logins(q);
            case "holds": return new JsonArray([.. Holds(Db.Login((string)q["release"]!)).Select(x => (JsonNode)x)]);
            case "drop-login": return Leave(Db.Login((string)q["release"]!));
            case "mark": return With(c => Db.Run(c, $"UPDATE release.state SET owner_mark = {(Db.Pg ? "true" : "1")}"));
            case "unmark": return With(c => Db.Run(c, $"UPDATE release.state SET owner_mark = {(Db.Pg ? "false" : "0")}")); // as in a database that a person has adopted
            case "facts": return View();
            case "rows": return Rows();
            case "sql": return With(c => Db.Run(c, (string)q["sql"]!));
            case "seed": return With(c => { foreach (var r in q["rows"]!.AsArray()) { Db.Run(c, "INSERT INTO app.item (id, label, code) VALUES (@p0, 'seed', @p1)", (long)r![0]!, (string)r[1]!); } return 0; });
            case "settle": return With(c => { Db.Run(c, "UPDATE app.item SET code = @p0 WHERE id = @p1", (string)q["code"]!, (long)q["id"]!); return Db.Run(c, $"UPDATE release.kept_code SET settled = {(Db.Pg ? "true" : "1")} WHERE item = @p0", (long)q["id"]!); });
            case "hold": held = Db.Open(Env.Get("DR_ADMIN")); var t = held.BeginTransaction(); return Db.RunIn(held, t, "UPDATE app.item SET label = label WHERE id = @p0", (long)q["id"]!);
            case "number": return With(c => Db.Run(c, "UPDATE app.item SET number = @p0 WHERE id = @p1", (long)q["number"]!, (long)q["id"]!)); // behind the application's back
            case "unhold": held!.Dispose(); return "free";
            case "snapshot": return Snapshot();
            case "restore": return Restore();
            case "keep-unique-code": return With(c => Db.Run(c, "CREATE UNIQUE INDEX ux_code_if_present ON app.item (code) WHERE code IS NOT NULL"));
            case "drop-unique-code": return With(c => Db.Run(c, Db.Pg ? "DROP INDEX app.ux_code_if_present" : "DROP INDEX ux_code_if_present ON app.item"));
            default: throw new InvalidOperationException("no such operation");
        }
    }
}

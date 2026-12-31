using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Dbrel;

public sealed record Build(string Release, string? Previous, string Shape, string[] Migrations, bool Asks_owner_mark = false, string? Backfill = null, string[]? Needs_backfill = null, string[]? Removes = null);
public sealed record Migrated(string File);
public sealed record Facts(string? Newest, string? Previous, string? NewestBuild, bool New, bool Mark, string? Last, HashSet<string> List, HashSet<string> Shut, HashSet<string> Started, Dictionary<string, string> Backfill);

/// <summary>The contract of design.md, "The migration Job", around EF Core.</summary>
public static class Migrator
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly string Root = Env.Get("DR_ROOT", AppContext.BaseDirectory);
    public static readonly Dictionary<string, Build> Builds = JsonSerializer.Deserialize<Dictionary<string, Build>>(File.ReadAllText(Path.Combine(Root, "builds.json")), Json)!;
    public static readonly Dictionary<string, Migrated> All = JsonSerializer.Deserialize<Dictionary<string, Migrated>>(File.ReadAllText(Path.Combine(Root, "migrations.json")), Json)!;
    public static readonly string Name = Env.Get("DR_BUILD");
    public static readonly int Attempt = int.Parse(Env.Get("DR_ATTEMPT", "1"));
    public static Build Me => Builds.TryGetValue(Name, out var b) ? b : throw new Stop(2, $"no build {Name}");

    public static void Say(string s) { Console.WriteLine(s); Console.Out.Flush(); }
    public static void Pause(string point)
    {
        if (Env.Get("DR_PAUSE") != point) { return; }
        Say($"PAUSED {point}");
        Thread.Sleep(600_000);
    }
    private static string Set(IEnumerable<string> s) => $"[{string.Join(", ", s.Order())}]";

    public static Facts Read(DbConnection c, DbTransaction? t = null)
    {
        var s = Db.RowsIn(c, t, "SELECT newest, previous, newest_build, is_new, owner_mark FROM release.state")[0];
        var last = Db.RowsIn(c, t, "SELECT release FROM release.log WHERE id = (SELECT max(id) FROM release.log WHERE result = 0)");
        HashSet<string> Strings(string q) => [.. Db.RowsIn(c, t, q).Select(r => (string)r[0]!)];
        var files = Db.Table(c, "release.applied", t) ? Strings(Db.Pg ? "SELECT \"MigrationId\" FROM release.applied" : "SELECT MigrationId FROM release.applied") : [];
        return new Facts((string?)s[0], (string?)s[1], (string?)s[2], (bool)s[3]!, (bool)s[4]!, last.Count == 0 ? null : (string)last[0][0]!,
            [.. files.Select(f => All.FirstOrDefault(m => m.Value.File == f).Key ?? f)], Strings("SELECT release FROM release.shut"), Strings("SELECT DISTINCT login FROM release.started"),
            Db.RowsIn(c, t, "SELECT name, status FROM release.backfill").ToDictionary(r => (string)r[0]!, r => (string)r[1]!));
    }

    private static void Prepare(DbConnection c)
    {
        if (Db.Table(c, "release.state")) { return; }
        if (Db.Count(c, Db.Pg ? "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')" : "SELECT COUNT(*) FROM sys.tables") > 0)
        {
            throw Stop.Refused("tables and no record of releases: a person adopts this database, once");
        }
        using var t = c.BeginTransaction();
        // EF Core keeps the list itself, in a table of its own shape.
        var facts = File.ReadAllLines(Path.Combine(Root, "contract", Db.Pg ? "postgres.sql" : "sqlserver.sql")).Where(l => !l.Contains("release.applied", StringComparison.Ordinal));
        foreach (var line in facts.Where(l => !l.StartsWith("--", StringComparison.Ordinal))) { Db.RunIn(c, t, line); }
        // Nobody has worked in an empty database as the owner. One that a person adopts keeps the default, false.
        Db.RunIn(c, t, $"INSERT INTO release.state (one, is_new, owner_mark) VALUES (1, {(Db.Pg ? "true, true" : "1, 1")})");
        t.Commit();
    }

    private static void Log(DbConnection c, DbTransaction? t, string direction, int result) =>
        Db.RunIn(c, t, "INSERT INTO release.log (release, build, attempt, direction, result) VALUES (@p0, @p1, @p2, @p3, @p4)", Me.Release, Name, Attempt, direction, result);

    private static void Back(DbConnection c, Facts f)
    {
        if (Me.Release != f.Newest && Me.Release != f.Previous) { throw Stop.Refused($"{Me.Release} is not one of the two releases of this database ({f.Newest}, {f.Previous})"); }
        var lacks = Me.Migrations.Except(f.List).ToList();
        if (lacks.Count > 0) { throw Stop.Refused($"the database lacks {Set(lacks)}"); }
        // One transaction. A backfill that this release would make stale starts again before it gets its rights.
        using var t = c.BeginTransaction();
        foreach (var r in Db.RowsIn(c, t, "SELECT name, release FROM release.backfill"))
        {
            if (new Version((string)r[1]!) > new Version(Me.Release)) { Db.RunIn(c, t, "UPDATE release.backfill SET status = 'open', position = 0, differences = 0 WHERE name = @p0", r[0]); }
        }
        Db.RunIn(c, t, "DELETE FROM release.shut WHERE release = @p0", Me.Release);
        var shut = Read(c, t).Shut;
        Db.GiveRights(c, t, Me.Release, new[] { f.Newest, f.Previous }.Where(x => x is not null && !shut.Contains(x)), Say);
        Log(c, t, "back", 0);
        t.Commit();
        Say($"back to {Name}: rights given, the tool is not called");
    }

    private static void CheckForward(Facts f)
    {
        var lacks = f.List.Except(Me.Migrations).ToList();
        if (lacks.Count > 0) { throw Stop.Refused($"this build lacks {Set(lacks)}, which the database has"); }
        if (f.New) { return; }
        if (f.Last != Me.Release)
        {
            if (f.Last != Me.Previous) { throw Stop.Refused($"the last run was of {f.Last}, not of {Me.Previous}: no release is skipped"); }
            if (!f.Started.Contains(Db.Login(Me.Previous!))) { throw Stop.Refused($"{Me.Previous} has never started on this tenant"); }
        }
        if (Me.Asks_owner_mark && !f.Mark) { throw Stop.Refused("the owner's password was not changed after the adoption"); }
        foreach (var b in Me.Needs_backfill ?? [])
        {
            var status = f.Backfill.GetValueOrDefault(b, "missing");
            if (status != "complete") { throw Stop.Refused($"the backfill {b} is {status}, not complete"); }
        }
    }

    private static void ShutOut(DbConnection c, Facts f)
    {
        var previous = f.New ? null : Me.Previous;
        // A release that a final pass has shut out stays out, although it is in the pair.
        var keep = new[] { Me.Release, previous }.OfType<string>().Where(r => !f.Shut.Contains(r)).Select(Db.Login).ToHashSet();
        var shut = Db.Logins(c).Where(n => !keep.Contains(n)).ToList();
        using (var t = c.BeginTransaction())
        {
            Db.RunIn(c, t, "UPDATE release.state SET newest = @p0, previous = @p1, newest_build = @p2", Me.Release, previous, Name);
            Db.TakeRights(c, t, shut);
            var backup = $"backup_{Db.Name}";
            if (Db.Pg && Convert.ToInt64(Db.RowsIn(c, t, "SELECT count(*) FROM pg_roles WHERE rolname = @p0", backup)[0][0]) > 0)
            {
                Db.RunIn(c, t, $"GRANT USAGE ON SCHEMA release TO {Db.Q(backup)}; GRANT INSERT ON release.copies TO {Db.Q(backup)}");
            }
            if (Db.Shared)
            {
                try { Db.Barrier(c, t); } catch (DbException e) when (Db.Locked(e)) { throw Stop.Refused($"the barrier waited for an open transaction until its limit: everything is undone ({Db.Sqlstate(e)})"); }
            }
            t.Commit();
        }
        Pause("after-rights");
        if (!Db.Shared) { Db.EndSessions(c, shut); }
        Say($"pair ({Me.Release}, {previous}); shut out: {Set(shut)}");
    }

    private static void CheckCopy(DbConnection c, Facts f)
    {
        if (f.List.Contains("remove")) { return; }
        foreach (var o in Me.Removes ?? [])
        {
            var row = Db.Rows(c, "SELECT place, sha256 FROM release.copies WHERE id = (SELECT max(id) FROM release.copies WHERE object = @p0 AND build = @p1 AND attempt = @p2)", o, Name, Attempt);
            if (row.Count == 0) { throw Stop.Refused($"no compared copy of {o} from this run"); }
            var path = Path.Combine(Env.Get("DR_COPIES", "/copies"), (string)row[0][0]!);
            if (!File.Exists(path) || Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) != (string)row[0][1]!) { throw Stop.Refused($"the copy of {o} is gone or has changed: {row[0][0]}"); }
        }
    }

    public static void Tool()
    {
        var tries = int.Parse(Env.Get("DR_LOCK_TRIES", "5"));
        for (var i = 1; ; i++)
        {
            // Opened first and kept open: limits set on a closed connection are lost.
            using var c = Db.Open();
            Db.Limits(c);
            using var db = new MigratorContext(c, Db.Pg, Me.Migrations.Select(m => All[m].File).ToHashSet());
            try { db.Database.Migrate(); return; }
            catch (Exception e) when (Db.Locked(e))
            {
                Say($"lock limit reached, try {i} of {tries} ({Db.One(e)})");
                if (i == tries) { throw new Stop(12, "busy: a table stayed locked"); }
                Thread.Sleep(TimeSpan.FromSeconds(Env.Seconds("DR_LOCK_PAUSE", "10")));
            }
        }
    }

    public static void Run(bool untilShut)
    {
        using var held = Db.TakeLock(Env.Seconds("DR_LOCK_WAIT", "5"));
        using var c = Db.Open();
        Db.Limits(c);
        Prepare(c);
        var f = Read(c);
        if (f.NewestBuild is not null && new Version(Name) < new Version(f.NewestBuild)) { Back(c, f); return; }
        CheckForward(f);
        ShutOut(c, f);
        if (untilShut) { Say("shut out; the copy comes next"); return; }
        if (!f.New) { CheckCopy(c, f); }
        Pause("before-tool");
        if (Me.Migrations.Except(f.List).Any())
        {
            try { Tool(); }
            catch (Exception e) when (e is not Stop)
            {
                if (Db.Busy(e)) { throw new Stop(12, $"busy: {Db.One(e)}"); }
                Log(c, null, "forward", 10);
                throw new Stop(10, $"the migration is wrong: {Db.One(e)}");
            }
        }
        var missing = Me.Migrations.Except(Read(c).List).ToList();
        if (missing.Count > 0) { throw new Stop(10, $"the tool ended well and {Set(missing)} is not in the list"); }
        Pause("before-rights");
        using (var t = c.BeginTransaction())
        {
            foreach (var (b, release, status) in new[] { Me.Backfill }.OfType<string>().Select(b => (b, Me.Release, f.New ? "complete" : "open")).Concat(f.New ? (Me.Needs_backfill ?? []).Select(b => (b, "1.6", "complete")) : []))
            {
                Db.RunIn(c, t, "INSERT INTO release.backfill (name, release, status) SELECT @p0, @p1, @p2 WHERE NOT EXISTS (SELECT 1 FROM release.backfill WHERE name = @p0)", b, release, status);
            }
            var now = Read(c, t);
            Db.GiveRights(c, t, Me.Release, new[] { now.Newest, now.Previous }.Where(x => x is not null && !now.Shut.Contains(x)), Say);
            Db.RunIn(c, t, $"UPDATE release.state SET is_new = {(Db.Pg ? "false" : "0")}");
            Log(c, t, "forward", 0);
            t.Commit();
        }
        Say($"{Name} done");
    }

    // --- the backfill -------------------------------------------------------------------------------

    public static long? ToNumber(string? code) => code is { Length: > 0 } && code.All(char.IsAsciiDigit) && long.TryParse(code, out var n) ? n : null;
    public static string? ToCode(long? n) => n?.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
    public static bool Exact(string? code) => ToNumber(code) is { } n && ToCode(n) == code;

    public static void Backfill()
    {
        var (name, batch, end) = (Me.Backfill ?? throw new Stop(2, "no backfill in this build"), int.Parse(Env.Get("DR_BATCH", "1000")), DateTime.UtcNow.AddSeconds(Env.Seconds("DR_RUN_SECONDS", "240")));
        using var c = Db.Open();
        Db.Limits(c);
        var state = Db.Pg ? "SELECT status, position, differences FROM release.backfill WHERE name = @p0 FOR UPDATE" : "SELECT status, position, differences FROM release.backfill WITH (UPDLOCK, HOLDLOCK) WHERE name = @p0";
        while (DateTime.UtcNow < end)
        {
            string status; long position, diff; List<object?[]> rows;
            using (var t = c.BeginTransaction())
            {
                var b = Db.RowsIn(c, t, state, name);
                var f = Read(c, t);
                if (!f.Mark) { throw Stop.Refused("the owner's password was not changed after the adoption"); }
                if (b.Count == 0 || f.Last != Me.Release || (string)b[0][0]! == "complete") { Say($"nothing to do: last run of {f.Last}, backfill {(b.Count == 0 ? "missing" : b[0][0])}"); return; }
                (status, position, diff) = ((string)b[0][0]!, (long)b[0][1]!, (long)b[0][2]!);
                rows = Db.RowsIn(c, t, Db.Pg ? $"SELECT id, code, number FROM app.item WHERE id > @p0 ORDER BY id LIMIT {batch} FOR UPDATE" : $"SELECT TOP ({batch}) id, code, number FROM app.item WITH (UPDLOCK, ROWLOCK) WHERE id > @p0 ORDER BY id", position);
                foreach (var r in rows)
                {
                    var (id, code, number) = ((long)r[0]!, (string?)r[1], (long?)r[2]);
                    if (Env.Break("fill-gaps") && number is not null) { continue; }
                    if (!Exact(code))
                    {
                        if (Db.RunIn(c, t, $"UPDATE release.kept_code SET settled = {(Db.Pg ? "false" : "0")} WHERE item = @p0 AND value = @p1", id, code) == 0) { Db.RunIn(c, t, "INSERT INTO release.kept_code (item, value) VALUES (@p0, @p1)", id, code); }
                    }
                    if (number == ToNumber(code)) { continue; }
                    Db.RunIn(c, t, ToNumber(code) is { } n ? $"UPDATE app.item SET number = {n} WHERE id = @p0" : "UPDATE app.item SET number = NULL WHERE id = @p0", id);
                    diff++;
                }
                if (rows.Count > 0) { Db.RunIn(c, t, "UPDATE release.backfill SET position = @p0, differences = @p1 WHERE name = @p2", rows[^1][0], diff, name); }
                t.Commit();
            }
            if (rows.Count > 0) { Pause("after-batch"); Thread.Sleep(TimeSpan.FromSeconds(Env.Seconds("DR_BATCH_PAUSE", "0"))); continue; }
            if (status == "open") { BeginFinal(c, name, state); continue; }
            using (var t = c.BeginTransaction())
            {
                Db.RowsIn(c, t, state, name);
                var f = Read(c, t);
                var open = Convert.ToInt64(Db.RowsIn(c, t, $"SELECT count(*) FROM release.kept_code WHERE settled = {(Db.Pg ? "false" : "0")}")[0][0]);
                var good = diff == 0 && open == 0 && f.Shut.Contains(Me.Previous!) && !Db.HasRights(c, Db.Login(Me.Previous!), t) && f.Backfill[name] == "final";
                Db.RunIn(c, t, "UPDATE release.backfill SET status = @p0, position = 0, differences = 0 WHERE name = @p1", good ? "complete" : "open", name);
                t.Commit();
                if (good) { Say("complete"); return; }
                Say($"not complete: {diff} differences, {open} values that a person has to settle");
                if (open > 0) { return; }
            }
        }
        Say("time is over: the next run goes on");
    }

    /// <summary>Shuts the release before out and begins the final pass, under the migrator's lock.</summary>
    private static void BeginFinal(DbConnection c, string name, string state)
    {
        using var held = Db.TakeLock(5);
        var shut = Db.Logins(c).Where(n => n == Db.Login(Me.Previous!)).ToList();
        using (var t = c.BeginTransaction())
        {
            Db.RowsIn(c, t, state, name);
            if (Read(c, t).Last != Me.Release) { return; }
            Db.RunIn(c, t, "INSERT INTO release.shut (release) SELECT @p0 WHERE NOT EXISTS (SELECT 1 FROM release.shut WHERE release = @p0)", Me.Previous);
            Db.TakeRights(c, t, shut);
            if (Db.Shared) { Db.Barrier(c, t); }
            t.Commit();
        }
        if (!Db.Shared) { Db.EndSessions(c, shut); }
        Pause("before-final");
        Db.Run(c, "UPDATE release.backfill SET status = 'final', position = 0, differences = 0 WHERE name = @p0 AND status = 'open'", name);
        Say($"final pass: {Me.Previous} is shut out");
    }
}

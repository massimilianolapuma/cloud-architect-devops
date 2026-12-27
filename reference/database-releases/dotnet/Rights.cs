namespace Dbrel;

/// <summary>
/// What the login of a release gets and loses in the tenant's database, as SQL. Without a driver, so that
/// suite/rules.test.mjs can ask it alone (L8): whatever is given here has to be taken here.
/// </summary>
public static class Rights
{
    public static string Q(bool pg, string name) => pg ? $"\"{name}\"" : $"[{name}]";

    public static List<string> Give(bool pg, string login, IEnumerable<string> app)
    {
        var n = Q(pg, login);
        return
        [
            .. pg ? [$"GRANT USAGE ON SCHEMA app, release TO {n}"] : Array.Empty<string>(),
            .. app.Select(table => $"GRANT SELECT, INSERT, UPDATE, DELETE ON app.{Q(pg, table)} TO {n}"),
            .. new[] { "state", "applied", "backfill", "copies" }.Select(table => $"GRANT SELECT ON release.{table} TO {n}"),
            pg ? $"GRANT INSERT (build) ON release.started TO {n}" : $"GRANT INSERT ON release.started TO {n}",
        ];
    }

    public static List<string> Take(bool pg, string login, IReadOnlyCollection<string> app, IEnumerable<string> release)
    {
        var n = Q(pg, login);
        return
        [
            .. app.Select(table => $"app.{Q(pg, table)}").Concat(release.Select(table => $"release.{Q(pg, table)}")).Select(table => $"REVOKE ALL {(pg ? "" : "PRIVILEGES ")}ON {table} FROM {n}"),
            // The schemas too: PostgreSQL does not drop a role that still has a right on one. SQL Server gives none on a schema.
            // On a new database `app` comes with the first table.
            .. pg ? [$"REVOKE ALL (build) ON release.started FROM {n}", $"REVOKE ALL ON SCHEMA {(app.Count > 0 ? "app, " : "")}release FROM {n}"] : Array.Empty<string>(),
        ];
    }
}

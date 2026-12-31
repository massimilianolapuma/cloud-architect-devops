using Npgsql;
using NpgsqlTypes;

namespace TenantProvisioner;

/// <summary>
/// What the provisioning Job does in the database for the logins of the releases (ADR 0014), in a session of the
/// database's owner. Names go to the server as values, and it builds the statements with <c>format('%I')</c>.
/// </summary>
internal static class LoginsInDatabase
{
    /// <summary>
    /// The rights of these roles, in any database of the server, but CONNECT on this one. It is the server's own list of
    /// what DROP ROLE would refuse for. CONNECT that a login may hand on is more than CONNECT.
    /// </summary>
    private const string RightsSql = """
        SELECT r.rolname::text, CASE WHEN s.dbid = 0 THEN 'the server' ELSE coalesce('database ' || o.datname, 'a database') END, count(*)
          FROM pg_roles r
          JOIN pg_shdepend s ON s.refclassid = 'pg_authid'::regclass AND s.refobjid = r.oid
          LEFT JOIN pg_database o ON o.oid = s.dbid
         WHERE r.rolname = ANY (@names::name[])
           AND NOT (s.dbid = 0 AND s.classid = 'pg_database'::regclass AND s.deptype = 'a'
                    AND s.objid = (SELECT oid FROM pg_database WHERE datname = current_database())
                    AND NOT EXISTS (SELECT 1 FROM pg_database d CROSS JOIN LATERAL aclexplode(d.datacl) a
                                     WHERE d.oid = s.objid AND a.grantee = r.oid AND (a.privilege_type <> 'CONNECT' OR a.is_grantable)))
         GROUP BY 1, 2 ORDER BY 1, 2
        """;

    /// <summary>The roles that hold CONNECT on this database by name.</summary>
    private const string HoldersSql = """
        SELECT r.rolname::text FROM pg_database d CROSS JOIN LATERAL aclexplode(d.datacl) a JOIN pg_roles r ON r.oid = a.grantee
         WHERE d.datname = current_database() AND a.privilege_type = 'CONNECT'
        """;

    /// <summary>
    /// Looks, and changes nothing. Gives the logins of this tenant that the list does not name. It refuses if one of them
    /// has a right left, or is of one of the two releases in <c>release.state</c>: after the final pass of a backfill the
    /// release before has no right any more, and is still the way back.
    /// </summary>
    public static async Task<string[]> LeavingAsync(NpgsqlConnection c, string db, LoginList list, CancellationToken ct)
    {
        var roles = (await RowsAsync(c, "SELECT rolname::text FROM pg_roles WHERE starts_with(rolname::text, current_database()::text)", [], ct)).Select(r => (string)r[0]).ToList();
        var absent = list.Roles(db).Except(roles, StringComparer.Ordinal).ToList();
        if (absent.Count > 0)
        {
            throw new PostconditionException($"the operator has not made {string.Join(", ", absent)}: nothing was changed");
        }
        var leaving = roles.Where(r => LoginNames.Release(db, r) is { } release && !list.Releases.Contains(release)).ToArray();
        var why = (await RowsAsync(c, RightsSql, leaving, ct)).Select(r => $"{r[0]} has {r[2]} right(s) in {r[1]}").ToList();
        if (leaving.Length > 0 && await HasStateAsync(c, ct))
        {
            foreach (var pair in await RowsAsync(c, "SELECT coalesce(newest, ''), coalesce(previous, '') FROM release.state WHERE one = 1", [], ct))
            {
                why.AddRange(leaving.Where(l => pair.Contains(LoginNames.Release(db, l))).Select(l => $"{l} is of a release that this database still works with"));
            }
        }
        return why.Count == 0 ? leaving : throw new PostconditionException($"a login cannot leave: {string.Join("; ", why)}. Nothing was changed");
    }

    /// <summary>CONNECT for the listed logins, and for none that leaves: all of it, or nothing.</summary>
    public static async Task ConnectAsync(NpgsqlConnection c, string db, string[] listed, string[] leaving, Report report, CancellationToken ct)
    {
        var holders = await HoldersAsync(c, ct);
        var (take, give) = (leaving.Where(holders.Contains).ToArray(), listed.Where(l => !holders.Contains(l)).ToArray());
        string[] statements =
        [
            .. (await RowsAsync(c, "SELECT format('REVOKE CONNECT ON DATABASE %I FROM %I', current_database(), n) FROM unnest(@names::text[]) n", take, ct)).Select(r => (string)r[0]),
            .. (await RowsAsync(c, "SELECT format('GRANT CONNECT ON DATABASE %I TO %I', current_database(), n) FROM unnest(@names::text[]) n", give, ct)).Select(r => (string)r[0]),
        ];
        if (statements.Length > 0)
        {
            await using var transaction = await c.BeginTransactionAsync(ct);
            foreach (var sql in statements)
            {
                await using var command = new NpgsqlCommand(sql, c, transaction);
                await command.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
            report.Changes.AddRange(take.Select(l => $"database {db}: CONNECT taken from {l}"));
            report.Changes.AddRange(give.Select(l => $"database {db}: CONNECT given to {l}"));
        }
        holders = await HoldersAsync(c, ct);
        if (!listed.All(holders.Contains) || leaving.Any(holders.Contains))
        {
            throw new PostconditionException($"CONNECT on {db} is not what the list of logins says");
        }
        report.Verified.Add($"database {db}: CONNECT for {(listed.Length == 0 ? "no login of a release" : string.Join(", ", listed))}" + (leaving.Length == 0 ? "" : $", and not for {string.Join(", ", leaving)}"));
    }

    /// <summary>
    /// Null when the migrator has not made its table yet: then it writes the mark itself. This is asked of every tenant, also
    /// of one without a list, whose product may have a table of that name for something else: only one with the mark counts.
    /// </summary>
    public static async Task<bool?> OwnerMarkAsync(NpgsqlConnection c, CancellationToken ct) =>
        (await RowsAsync(c, """
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('release.state') AND attname = 'owner_mark' AND atttypid = 'boolean'::regtype AND NOT attisdropped)
               AND EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('release.state') AND attname = 'one' AND atttypid = 'integer'::regtype AND NOT attisdropped)
            """, [], ct))[0][0] is true ? (await RowsAsync(c, "SELECT owner_mark FROM release.state WHERE one = 1", [], ct)).Any(r => r[0] is true) : null;

    /// <summary>
    /// The mark says that nobody works as the owner any more: true only after its sessions were seen gone, and false from the
    /// moment on when somebody may work as the owner again.
    /// </summary>
    public static async Task MarkOwnerAsync(NpgsqlConnection c, bool mark, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"UPDATE release.state SET owner_mark = {(mark ? "true" : "false")} WHERE one = 1", c);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new PostconditionException("release.state has no row for the mark of the owner");
        }
    }

    private static async Task<bool> HasStateAsync(NpgsqlConnection c, CancellationToken ct) =>
        (await RowsAsync(c, "SELECT to_regclass('release.state') IS NOT NULL", [], ct))[0][0] is true;

    private static async Task<HashSet<string>> HoldersAsync(NpgsqlConnection c, CancellationToken ct) =>
        [.. (await RowsAsync(c, HoldersSql, [], ct)).Select(r => (string)r[0])];

    private static async Task<List<object[]>> RowsAsync(NpgsqlConnection c, string sql, string[] names, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, c);
        if (sql.Contains("@names", StringComparison.Ordinal))
        {
            command.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names });
        }
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<object[]>();
        while (await reader.ReadAsync(ct))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }
}

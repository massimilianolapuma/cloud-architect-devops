using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace TenantProvisioner;

/// <summary>
/// What no resource declares for a tenant (design D6 step 4, plan Task 10, PC2, PC14):
/// <list type="bullet">
/// <item>CONNECT revoked from PUBLIC on the tenant's database, as its owner;</item>
/// <item>in OpenBao, a policy and a Kubernetes-auth role bound to the tenant's service
/// account and namespace (CP-D19), a transit key, and the database credential at the
/// tenant's KV v2 path, from which External Secrets delivers it;</item>
/// <item>for a tenant with a list of logins (ADR 0014): CONNECT for each listed release and for none that leaves, their
/// credentials in one more entry, and the end of whoever still works as the owner;</item>
/// <item>the postconditions, verified before the run ends.</item>
/// </list>
/// Every step reads first and writes only what differs, so a second run changes nothing
/// ("the same program may sometimes be started twice"). Deprovisioning removes the OpenBao
/// objects and verifies their absence, and the database's on the shared cluster.
/// </summary>
public sealed class Provisioner(OpenBaoClient bao, BaoSettings settings, TimeSpan databaseWait)
{
    /// <summary>True when PUBLIC holds CONNECT on the current database.</summary>
    public const string PublicCanConnectSql = """
        SELECT EXISTS (
          SELECT 1 FROM pg_database d,
                 aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a
          WHERE d.datname = current_database() AND a.grantee = 0 AND a.privilege_type = 'CONNECT')
        """;

    // The path holds the tenant's namespace, because the one policy of all tenants takes it from who signs in
    // (reference/gitops/bootstrap/parts.sh). The Job writes no policy and no role: a name cannot limit what is in one.
    private string KvPath(TenantTarget t) => $"{settings.KvMount}/data/tenants/{t.BaoName}/db";
    private string KvMetadataPath(TenantTarget t) => $"{settings.KvMount}/metadata/tenants/{t.BaoName}/db";
    // One entry for all releases, written whole: a login that has left is gone from it.
    private string LoginsPath(TenantTarget t) => $"{settings.KvMount}/data/tenants/{t.BaoName}/logins";
    private string LoginsMetadataPath(TenantTarget t) => $"{settings.KvMount}/metadata/tenants/{t.BaoName}/logins";
    private string KeyPath(TenantTarget t) => $"{settings.TransitMount}/keys/{t.BaoName}";

    /// <summary>Called after each step, where a test ends the Job.</summary>
    internal Action<string> Done { get; init; } = _ => { };

    /// <param name="logins">
    /// Null for a tenant without a list. A list that would lock out a release with rights is refused before anything
    /// but PUBLIC's CONNECT and the mark of the owner is changed.
    /// </param>
    public async Task<Report> ProvisionAsync(TenantTarget t, DbCredential credential, DbEndpoint connect, CancellationToken ct, TenantLogins? logins = null)
    {
        var report = new Report();
        string[] leaving = [];

        // 1. REVOKE CONNECT ... FROM PUBLIC, as the database's owner. The statement is
        //    built by the server with format('%I'): the name is never concatenated.
        await using (var c = await OpenWhenReadyAsync(connect, credential, t.DbName, databaseWait, ct, OwnSession))
        {
            if (await ScalarAsync<bool>(c, PublicCanConnectSql, ct))
            {
                var sql = await ScalarAsync<string>(c, "SELECT format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', current_database())", ct);
                await ExecuteAsync(c, sql, ct);
                report.Changes.Add($"database {t.DbName}: REVOKE CONNECT FROM PUBLIC");
            }
            Done("public");
            // Whoever gets the owner's credential below may work as the owner. A mark that stayed true would keep the next
            // leaving from ending that session. It holds also if the list is refused, and no session is ended here.
            if (logins is not { List.Owner: false } && await LoginsInDatabase.OwnerMarkAsync(c, ct) == true)
            {
                await LoginsInDatabase.MarkOwnerAsync(c, false, ct);
                report.Changes.Add($"database {t.DbName}: the mark is gone, somebody may work as the owner");
            }
            Done("unmarked");
            if (logins is not null)
            {
                leaving = await LoginsInDatabase.LeavingAsync(c, t.DbName, logins.List, ct);
            }
            Done("looked");
        }

        // 2. Transit key of the tenant (envelope encryption of selected fields, ADR 0005).
        if (await bao.ReadAsync(KeyPath(t), ct) is null)
        {
            await bao.WriteAsync(KeyPath(t), new { type = "aes256-gcm96" }, ct);
            report.Changes.Add($"transit key {t.BaoName}");
        }
        Done("key");

        // 3. The database credential at the tenant's KV v2 path.
        var wanted = CredentialData(t, credential);
        var stored = await bao.ReadAsync(KvPath(t), ct);
        if (stored is null || !SameData(stored.Value.GetProperty("data").GetProperty("data"), wanted))
        {
            await bao.WriteAsync(KvPath(t), new { data = wanted }, ct);
            report.Changes.Add($"credential {settings.KvMount}/tenants/{t.BaoName}/db");
        }
        Done("credential");

        // 4. The logins of the releases. The mark of the owner is the last act of the Job.
        if (logins is not null)
        {
            await LoginsAsync(t, credential, connect, logins, leaving, report, ct);
        }

        await VerifyProvisionedAsync(t, credential, connect, wanted, report, ct);
        return report;
    }

    /// <summary>
    /// Each step can be repeated, and none asks what an earlier run has done, so a Job killed anywhere is made good by the
    /// next one. While the mark is not there every run ends the owner's sessions: an old process may hold one with the
    /// old password. It cannot open another, because the operator set the new password before this Job began.
    /// </summary>
    private async Task LoginsAsync(TenantTarget t, DbCredential credential, DbEndpoint connect, TenantLogins logins, string[] leaving, Report report, CancellationToken ct)
    {
        await using var c = await OpenWhenReadyAsync(connect, credential, t.DbName, databaseWait, ct, OwnSession);
        await LoginsInDatabase.ConnectAsync(c, t.DbName, logins.List.Roles(t.DbName), leaving, report, ct);
        Done("connect");

        var wanted = logins.List.Releases.Zip(logins.Credentials).ToDictionary(x => LoginNames.Property(x.First), x => CredentialData(t, x.Second), StringComparer.Ordinal);
        var stored = await bao.ReadAsync(LoginsPath(t), ct);
        if (stored is null ? wanted.Count > 0 : !SameLogins(stored.Value, wanted))
        {
            await bao.WriteAsync(LoginsPath(t), new { data = wanted }, ct);
            report.Changes.Add($"credentials {settings.KvMount}/tenants/{t.BaoName}/logins: {(wanted.Count == 0 ? "none" : string.Join(", ", wanted.Keys))}");
        }
        stored = await bao.ReadAsync(LoginsPath(t), ct);
        Check(stored is null ? wanted.Count == 0 : SameLogins(stored.Value, wanted), $"credentials at {settings.KvMount}/tenants/{t.BaoName}/logins differ");
        report.Verified.Add($"OpenBao: the credentials of {logins.List.Releases.Count} login(s) of {t.BaoName} as declared, and of no other");
        Done("entry");

        if (logins.List.Owner)
        {
            return;
        }
        var mark = await LoginsInDatabase.OwnerMarkAsync(c, ct);
        if (mark == true)
        {
            report.Verified.Add($"nobody works as the owner {t.DbName}: the mark is there");
            return;
        }
        var ended = await EndOthersAsync(c, credential.Username, [], DateTime.UtcNow + databaseWait, ct);
        if (ended > 0)
        {
            report.Changes.Add($"role {credential.Username}: ended {ended} session(s) of whoever still worked as the owner");
        }
        report.Verified.Add($"role {credential.Username} has no other session");
        Done("sessions");
        if (mark is null)
        {
            return; // no release yet: the migrator makes the table, and the mark with it
        }
        await LoginsInDatabase.MarkOwnerAsync(c, true, ct);
        report.Changes.Add($"database {t.DbName}: the mark that nobody works as the owner");
        Done("mark");
    }

    /// <summary>PostgreSQL only asks a session to end, so this repeats until none is left. Gives the most that it saw.</summary>
    private static async Task<long> EndOthersAsync(NpgsqlConnection c, string owner, string[] logins, DateTime end, CancellationToken ct)
    {
        long ended = 0;
        long left;
        while ((left = await Moves.MoveSession.EndOthersAsync(c, logins, ct)) > 0)
        {
            Check(DateTime.UtcNow < end, $"role {owner}{(logins.Length == 0 ? "" : $" and the logins {string.Join(", ", logins)}")} still have {left} session(s)");
            ended = Math.Max(ended, left);
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
        return ended;
    }

    private static bool SameLogins(JsonElement answer, Dictionary<string, Dictionary<string, string>> wanted) =>
        answer.GetProperty("data").GetProperty("data") is { ValueKind: JsonValueKind.Object } data
        && data.EnumerateObject().Count() == wanted.Count
        && wanted.All(login => data.TryGetProperty(login.Key, out var stored) && SameData(stored, login.Value));

    private async Task VerifyProvisionedAsync(TenantTarget t, DbCredential credential, DbEndpoint connect,
        Dictionary<string, string> wanted, Report report, CancellationToken ct)
    {
        await using (var c = await WaitForDatabaseAsync(connect, credential, t.DbName, ct))
        {
            Check(!await ScalarAsync<bool>(c, PublicCanConnectSql, ct), $"PUBLIC still has CONNECT on {t.DbName}");
            report.Verified.Add($"database {t.DbName} opens with the tenant's credential; PUBLIC has no CONNECT");
        }
        try
        {
            await using var other = await WaitForDatabaseAsync(connect, credential, "postgres", ct);
            throw new PostconditionException($"role {credential.Username} can open database postgres");
        }
        catch (PostgresException e) when (DbTls.Says(connect, e, PostgresErrorCodes.InsufficientPrivilege))
        {
            report.Verified.Add($"role {credential.Username} cannot open database postgres ({e.SqlState})");
        }

        Check(await bao.ReadAsync(KeyPath(t), ct) is not null, $"transit key {t.BaoName} missing");
        var stored = await bao.ReadAsync(KvPath(t), ct);
        Check(stored is not null && SameData(stored.Value.GetProperty("data").GetProperty("data"), wanted),
            $"credential at {settings.KvMount}/tenants/{t.BaoName}/db differs");
        report.Verified.Add($"OpenBao: transit key and credential of {t.BaoName} as declared");
    }

    /// <param name="keepKey">
    /// On a return to a hub that still has the tenant's old copy (ADR 0018): the database and the credential go, and the
    /// Transit key stays. The returned tenant uses it again, and this hub's older backups open only with it.
    /// </param>
    /// <param name="logins">Null for a tenant without a list: then nothing is asked of the entry of the logins.</param>
    public async Task<Report> DeprovisionAsync(TenantTarget t, DbCredential? credential, DbEndpoint connect, CancellationToken ct, bool keepKey = false, LoginList? logins = null)
    {
        var report = new Report();

        if (await bao.ReadAsync(KvMetadataPath(t), ct) is not null)
        {
            await bao.DeleteAsync(KvMetadataPath(t), ct);
            report.Changes.Add($"credential {settings.KvMount}/tenants/{t.BaoName}/db deleted, all versions");
        }
        if (logins is not null)
        {
            if (await bao.ReadAsync(LoginsMetadataPath(t), ct) is not null)
            {
                await bao.DeleteAsync(LoginsMetadataPath(t), ct);
                report.Changes.Add($"credentials {settings.KvMount}/tenants/{t.BaoName}/logins deleted, all versions");
            }
            Check(await bao.ReadAsync(LoginsMetadataPath(t), ct) is null, $"credentials {LoginsMetadataPath(t)} still exist");
            report.Verified.Add($"OpenBao: credentials of the logins of {t.BaoName} absent");
        }
        if (!keepKey && await bao.ReadAsync(KeyPath(t), ct) is not null)
        {
            // A transit key can be deleted only once deletion_allowed is set.
            await bao.WriteAsync(KeyPath(t) + "/config", new { deletion_allowed = true }, ct);
            await bao.DeleteAsync(KeyPath(t), ct);
            report.Changes.Add($"transit key {t.BaoName} deleted");
        }

        Check(await bao.ReadAsync(KvMetadataPath(t), ct) is null, $"credential {KvMetadataPath(t)} still exists");
        var key = await bao.ReadAsync(KeyPath(t), ct) is not null;
        Check(key == keepKey, keepKey ? $"transit key {KeyPath(t)} should have been kept, and is not there" : $"transit key {KeyPath(t)} still exists");
        report.Verified.Add(keepKey
            ? $"OpenBao: credential of {t.BaoName} absent; transit key {t.BaoName} KEPT, for the return"
            : $"OpenBao: credential and transit key of {t.BaoName} absent");

        if (t.Tier == "standard")
        {
            ArgumentNullException.ThrowIfNull(credential);
            await VerifyDatabaseAbsentAsync(t, credential, connect, report, ct);
        }
        else
        {
            report.Verified.Add($"database {t.DbName} goes with the tenant's own cluster when the file is removed (checked by the volume purge step)");
        }
        return report;
    }

    /// <summary>The database is gone when the tenant's own role gets 3D000 (invalid_catalog_name) for it.</summary>
    private Task VerifyDatabaseAbsentAsync(TenantTarget t, DbCredential credential, DbEndpoint connect, Report report, CancellationToken ct) =>
        VerifyAbsentAsync(connect, credential, t.DbName, databaseWait, report, ct);

    public static async Task VerifyAbsentAsync(DbEndpoint connect, DbCredential credential, string db, TimeSpan wait, Report report, CancellationToken ct)
    {
        var end = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                await using var c = await OpenAsync(connect, credential.Username, credential.Password, db, ct);
            }
            catch (PostgresException e) when (DbTls.Says(connect, e, PostgresErrorCodes.InvalidCatalogName))
            {
                report.Verified.Add($"database absent: {db} on {connect.Host} ({e.SqlState})");
                return;
            }
            if (DateTime.UtcNow > end)
            {
                throw new PostconditionException($"database {db} still exists on {connect.Host}");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>True when new sessions of the current database start read-only (a setting of the database).</summary>
    public const string FrozenSql = """
        SELECT EXISTS (
          SELECT 1 FROM pg_db_role_setting s JOIN pg_database d ON d.oid = s.setdatabase
          WHERE d.datname = current_database() AND s.setrole = 0
            AND 'default_transaction_read_only=on' = ANY (s.setconfig))
        """;

    /// <summary>
    /// The freeze of a tier change's source (design D10, copy phase), as the database's owner:
    /// new sessions start read-only (<c>ALTER DATABASE ... SET default_transaction_read_only</c>,
    /// built by the server with <c>format('%I')</c>), and the role's other sessions on the
    /// database are ended, so that writers reconnect into read-only sessions. Reads, and the
    /// import's <c>pg_dump</c>, go on. A client that sets the parameter off in its own session
    /// could still write: it stops well-behaved writers, it is not a lock. Idempotent.
    /// </summary>
    public static async Task<Report> FreezeAsync(DbEndpoint connect, DbCredential credential, string db, TimeSpan wait, CancellationToken ct)
    {
        var report = new Report();
        await using (var c = await OpenWhenReadyAsync(connect, credential, db, wait, ct))
        {
            if (!await ScalarAsync<bool>(c, FrozenSql, ct))
            {
                var sql = await ScalarAsync<string>(c, "SELECT format('ALTER DATABASE %I SET default_transaction_read_only = on', current_database())", ct);
                await ExecuteAsync(c, sql, ct);
                report.Changes.Add($"database {db}: default_transaction_read_only = on for new sessions");
            }
            var ended = await ScalarAsync<long>(c, """
                SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity
                 WHERE datname = current_database() AND usename = current_user AND pid <> pg_backend_pid()
                """, ct);
            if (ended > 0)
            {
                report.Changes.Add($"database {db}: ended {ended} other session(s) of {credential.Username}");
            }
        }
        await using (var fresh = await OpenAsync(connect, credential.Username, credential.Password, db, ct))
        {
            Check(await ScalarAsync<string>(fresh, "SHOW default_transaction_read_only", ct) == "on", $"a new session on {db} is not read-only");
        }
        report.Verified.Add($"database {db}: a new session is read-only");
        return report;
    }

    /// <summary>
    /// Start-up options of the session that closes a database: writable although a tier change froze it,
    /// and exempt from the timeouts that it sets. Options of the client win over those of the database.
    /// </summary>
    private const string OwnSession =
        "-c default_transaction_read_only=off -c idle_session_timeout=0 -c idle_in_transaction_session_timeout=0 -c statement_timeout=0";

    /// <summary>
    /// Before a database is dropped (a purge, the retire phase of a tier change): makes the database
    /// useless to new sessions and ends every other session of the tenant's role. A statement that is
    /// still running blocks DROP DATABASE and can outlive its Pod (measured in
    /// reference/gitops-promotion, G4), and a product that is running connects again within a second.
    /// <para>
    /// The database gets timeouts of one millisecond, idle and per statement, which its owner may set and
    /// which go with it. The role's own next session can set them aside when it starts, as this one does
    /// (<see cref="OwnSession"/>), so a Job that was killed at any point is finished by the next attempt:
    /// a connection limit of zero, tried first, locked its own second attempt out (53300). A client
    /// that sets the same options could stay too: like the freeze, it stops well-behaved ones.
    /// </para>
    /// PostgreSQL lets a role end its own sessions, so there is no right here beyond the tenant's
    /// credential: not pg_signal_backend, which reaches every tenant of the server. A database that is
    /// already gone (3D000) has nothing to end. Idempotent.
    /// </summary>
    /// <param name="logins">
    /// The logins of the releases, by their whole names. The owner is a member of each, for the migrator, and a member may
    /// end the sessions of that role: no right of its own is needed here either.
    /// </param>
    public static async Task<Report> EndSessionsAsync(DbEndpoint connect, DbCredential credential, string db, TimeSpan wait, CancellationToken ct, Action? closedForTests = null, LoginList? logins = null)
    {
        const string CloseSql = """
            SELECT string_agg(format('ALTER DATABASE %I SET %s = 1', current_database(), setting), '; ')
              FROM unnest(ARRAY['idle_session_timeout', 'idle_in_transaction_session_timeout', 'statement_timeout']) setting
            """;
        var report = new Report();
        var end = DateTime.UtcNow + wait;
        var releases = logins?.Roles(db) ?? [];
        var of = $"role {credential.Username}{string.Concat(releases.Select(r => $", {r}"))}";
        while (true)
        {
            try
            {
                await using var c = await OpenAsync(connect, credential.Username, credential.Password, db, ct, OwnSession);
                await ExecuteAsync(c, await ScalarAsync<string>(c, CloseSql, ct), ct);
                report.Changes.Add($"database {db}: new sessions end after a millisecond");
                closedForTests?.Invoke();
                var ended = await EndOthersAsync(c, credential.Username, releases, end, ct);
                if (ended > 0)
                {
                    report.Changes.Add($"{of}: ended {ended} session(s)");
                }
                report.Verified.Add($"{of}: no other session");
                return report;
            }
            catch (PostgresException e) when (DbTls.Says(connect, e, PostgresErrorCodes.InvalidCatalogName))
            {
                report.Verified.Add($"database {db} is absent ({e.SqlState}): nothing to end");
                return report;
            }
            // The role may not log in yet: CloudNativePG lifts the suspension's refusal asynchronously.
            catch (Exception e) when (DateTime.UtcNow < end && NotYet(e))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    /// <summary>
    /// The copy is complete (design D10, before the cutover): the source is frozen, and the
    /// two databases have the same tables (outside the system schemas) with the same number
    /// of rows each. Table names come from the catalog, quoted by the server.
    /// </summary>
    public static async Task<Report> VerifyCopyAsync(DbEndpoint sourceConnect, DbCredential source, string sourceDb,
        DbEndpoint destinationConnect, DbCredential destination, string destinationDb, CancellationToken ct, TimeSpan? wait = null)
    {
        var report = new Report();
        await using var dst = await OpenWhenReadyAsync(destinationConnect, destination, destinationDb, wait ?? TimeSpan.Zero, ct);
        await using var src = await OpenAsync(sourceConnect, source.Username, source.Password, sourceDb, ct);
        Check(await ScalarAsync<string>(src, "SHOW default_transaction_read_only", ct) == "on",
            $"source {sourceDb} is not frozen: new sessions are not read-only");

        const string TablesSql = """
            SELECT format('%I.%I', schemaname, tablename) FROM pg_tables
             WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY 1
            """;
        var tables = await ListAsync(src, TablesSql, ct);
        var copied = await ListAsync(dst, TablesSql, ct);
        var missing = tables.Except(copied, StringComparer.Ordinal).ToList();
        Check(missing.Count == 0, $"tables missing on the destination: {string.Join(", ", missing)}");
        long rows = 0;
        foreach (var table in tables)
        {
            var a = await ScalarAsync<long>(src, $"SELECT count(*) FROM {table}", ct);
            var b = await ScalarAsync<long>(dst, $"SELECT count(*) FROM {table}", ct);
            Check(a == b, $"table {table}: {a} rows on the source, {b} on the destination");
            rows += a;
        }
        report.Verified.Add($"copy: {tables.Count} tables, {rows} rows, equal on {sourceDb}@{sourceConnect.Host} and {destinationDb}@{destinationConnect.Host}; source frozen");
        return report;
    }

    internal static async Task<NpgsqlConnection> OpenWhenReadyAsync(DbEndpoint connect, DbCredential credential, string db, TimeSpan wait, CancellationToken ct, string? options = null)
    {
        var end = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return await OpenAsync(connect, credential.Username, credential.Password, db, ct, options);
            }
            catch (Exception e) when (DateTime.UtcNow < end && NotYet(e))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    private static async Task<List<string>> ListAsync(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(reader.GetString(0));
        }
        return list;
    }

    /// <summary>Waits for the database and the role's password (CloudNativePG applies them asynchronously).</summary>
    private Task<NpgsqlConnection> WaitForDatabaseAsync(DbEndpoint connect, DbCredential credential, string db, CancellationToken ct) =>
        OpenWhenReadyAsync(connect, credential, db, databaseWait, ct);

    /// <summary>
    /// What CloudNativePG has not applied yet: the database (3D000), the role or its password
    /// (28P01, 28000), or a connection that could not be made. Or all connections of the role are taken for a moment
    /// (53300): a tenant that works as the owner can hold every one. Anything else fails at once.
    /// This decides only to try again until the time is up. It is evidence of nothing.
    /// </summary>
    internal static bool NotYet(Exception e) => e switch
    {
        PostgresException p => p.SqlState is PostgresErrorCodes.InvalidCatalogName
            or PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification
            or PostgresErrorCodes.TooManyConnections,
        NpgsqlException n => n.IsTransient,
        _ => false,
    };

    /// <summary>
    /// First of the options of every session. A tenant may set the search path of its own database, and a function or an
    /// operator of its own with the name of one of the server's would then answer the Job's questions in its place.
    /// </summary>
    private const string OwnNames = "-c search_path=pg_catalog";

    public static async Task<NpgsqlConnection> OpenAsync(DbEndpoint connect, string user, string password, string db, CancellationToken ct, string? options = null)
    {
        var csb = DbTls.Builder(connect, new DbCredential(user, password), db);
        csb.Timeout = 10;
        csb.Options = options is null ? OwnNames : $"{OwnNames} {options}";
        var c = new NpgsqlConnection(csb.ConnectionString);
        try
        {
            await c.OpenAsync(ct);
            return c;
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
    }

    private static Dictionary<string, string> CredentialData(TenantTarget t, DbCredential credential) => new()
    {
        ["username"] = credential.Username,
        ["password"] = credential.Password,
        ["host"] = t.DbHost,
        ["port"] = t.DbPort.ToString(CultureInfo.InvariantCulture),
        ["dbname"] = t.DbName,
    };

    private static bool SameData(JsonElement data, Dictionary<string, string> wanted) =>
        data.ValueKind == JsonValueKind.Object
        && data.EnumerateObject().Count() == wanted.Count
        && wanted.All(kv => data.TryGetProperty(kv.Key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == kv.Value);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new PostconditionException(message);
        }
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        return (T)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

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
/// <item>the postconditions, verified before the run ends.</item>
/// </list>
/// Every step reads first and writes only what differs, so a second run changes nothing
/// ("the same program may sometimes be started twice"). Deprovisioning removes the OpenBao
/// objects and verifies their absence, and the database's on the shared cluster.
/// </summary>
public sealed class Provisioner(OpenBaoClient bao, BaoSettings settings, TimeSpan databaseWait)
{
    private const int RoleTtlSeconds = 600;

    /// <summary>True when PUBLIC holds CONNECT on the current database.</summary>
    public const string PublicCanConnectSql = """
        SELECT EXISTS (
          SELECT 1 FROM pg_database d,
                 aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a
          WHERE d.datname = current_database() AND a.grantee = 0 AND a.privilege_type = 'CONNECT')
        """;

    public static string PolicyFor(string id, BaoSettings settings) =>
        $"path \"{settings.KvMount}/data/tenants/{id}/*\" {{\n  capabilities = [\"read\"]\n}}\n";

    private string KvPath(TenantTarget t) => $"{settings.KvMount}/data/tenants/{t.Id}/db";
    private string KvMetadataPath(TenantTarget t) => $"{settings.KvMount}/metadata/tenants/{t.Id}/db";
    private string RolePath(TenantTarget t) => $"auth/{settings.AuthMount}/role/{t.BaoName}";
    private static string PolicyPath(TenantTarget t) => $"sys/policies/acl/{t.BaoName}";
    private string KeyPath(TenantTarget t) => $"{settings.TransitMount}/keys/{t.BaoName}";

    public async Task<Report> ProvisionAsync(TenantTarget t, DbCredential credential, DbEndpoint connect, CancellationToken ct)
    {
        var report = new Report();

        // 1. REVOKE CONNECT ... FROM PUBLIC, as the database's owner. The statement is
        //    built by the server with format('%I'): the name is never concatenated.
        await using (var c = await WaitForDatabaseAsync(connect, credential, t.DbName, ct))
        {
            if (await ScalarAsync<bool>(c, PublicCanConnectSql, ct))
            {
                var sql = await ScalarAsync<string>(c, "SELECT format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', current_database())", ct);
                await ExecuteAsync(c, sql, ct);
                report.Changes.Add($"database {t.DbName}: REVOKE CONNECT FROM PUBLIC");
            }
        }

        // 2. Policy: read on the tenant's own KV path only.
        var policy = PolicyFor(t.Id, settings);
        var current = await bao.ReadAsync(PolicyPath(t), ct);
        if (current?.GetProperty("data").GetProperty("policy").GetString() != policy)
        {
            await bao.WriteAsync(PolicyPath(t), new { policy }, ct);
            report.Changes.Add($"policy {t.BaoName}");
        }

        // 3. Kubernetes-auth role bound to the tenant's service account and namespace.
        var role = await bao.ReadAsync(RolePath(t), ct);
        if (role is null || !RoleMatches(role.Value.GetProperty("data"), t))
        {
            await bao.WriteAsync(RolePath(t), new
            {
                bound_service_account_names = new[] { t.ServiceAccount },
                bound_service_account_namespaces = new[] { t.Namespace },
                token_policies = new[] { t.BaoName },
                token_ttl = RoleTtlSeconds,
            }, ct);
            report.Changes.Add($"kubernetes role {t.BaoName}");
        }

        // 4. Transit key of the tenant (envelope encryption of selected fields, ADR 0005).
        if (await bao.ReadAsync(KeyPath(t), ct) is null)
        {
            await bao.WriteAsync(KeyPath(t), new { type = "aes256-gcm96" }, ct);
            report.Changes.Add($"transit key {t.BaoName}");
        }

        // 5. The database credential at the tenant's KV v2 path.
        var wanted = CredentialData(t, credential);
        var stored = await bao.ReadAsync(KvPath(t), ct);
        if (stored is null || !SameData(stored.Value.GetProperty("data").GetProperty("data"), wanted))
        {
            await bao.WriteAsync(KvPath(t), new { data = wanted }, ct);
            report.Changes.Add($"credential {settings.KvMount}/tenants/{t.Id}/db");
        }

        await VerifyProvisionedAsync(t, credential, connect, policy, wanted, report, ct);
        return report;
    }

    private async Task VerifyProvisionedAsync(TenantTarget t, DbCredential credential, DbEndpoint connect, string policy,
        Dictionary<string, string> wanted, Report report, CancellationToken ct)
    {
        await using (var c = await OpenAsync(connect, credential.Username, credential.Password, t.DbName, ct))
        {
            Check(!await ScalarAsync<bool>(c, PublicCanConnectSql, ct), $"PUBLIC still has CONNECT on {t.DbName}");
            report.Verified.Add($"database {t.DbName} opens with the tenant's credential; PUBLIC has no CONNECT");
        }
        try
        {
            await using var other = await OpenAsync(connect, credential.Username, credential.Password, "postgres", ct);
            throw new PostconditionException($"role {credential.Username} can open database postgres");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            report.Verified.Add($"role {credential.Username} cannot open database postgres ({e.SqlState})");
        }

        Check((await bao.ReadAsync(PolicyPath(t), ct))?.GetProperty("data").GetProperty("policy").GetString() == policy,
            $"policy {t.BaoName} differs");
        var role = await bao.ReadAsync(RolePath(t), ct);
        Check(role is not null && RoleMatches(role.Value.GetProperty("data"), t), $"kubernetes role {t.BaoName} differs");
        Check(await bao.ReadAsync(KeyPath(t), ct) is not null, $"transit key {t.BaoName} missing");
        var stored = await bao.ReadAsync(KvPath(t), ct);
        Check(stored is not null && SameData(stored.Value.GetProperty("data").GetProperty("data"), wanted),
            $"credential at {settings.KvMount}/tenants/{t.Id}/db differs");
        report.Verified.Add($"OpenBao: policy, kubernetes role, transit key and credential of {t.BaoName} as declared");
    }

    public async Task<Report> DeprovisionAsync(TenantTarget t, DbCredential? credential, DbEndpoint connect, CancellationToken ct)
    {
        var report = new Report();

        if (await bao.ReadAsync(KvMetadataPath(t), ct) is not null)
        {
            await bao.DeleteAsync(KvMetadataPath(t), ct);
            report.Changes.Add($"credential {settings.KvMount}/tenants/{t.Id}/db deleted, all versions");
        }
        if (await bao.ReadAsync(RolePath(t), ct) is not null)
        {
            await bao.DeleteAsync(RolePath(t), ct);
            report.Changes.Add($"kubernetes role {t.BaoName} deleted");
        }
        if (await bao.ReadAsync(PolicyPath(t), ct) is not null)
        {
            await bao.DeleteAsync(PolicyPath(t), ct);
            report.Changes.Add($"policy {t.BaoName} deleted");
        }
        if (await bao.ReadAsync(KeyPath(t), ct) is not null)
        {
            // A transit key can be deleted only once deletion_allowed is set.
            await bao.WriteAsync(KeyPath(t) + "/config", new { deletion_allowed = true }, ct);
            await bao.DeleteAsync(KeyPath(t), ct);
            report.Changes.Add($"transit key {t.BaoName} deleted");
        }

        foreach (var (path, what) in new[]
        {
            (KvMetadataPath(t), "credential"), (RolePath(t), "kubernetes role"), (PolicyPath(t), "policy"), (KeyPath(t), "transit key"),
        })
        {
            Check(await bao.ReadAsync(path, ct) is null, $"{what} {path} still exists");
        }
        report.Verified.Add($"OpenBao: credential, kubernetes role, policy and transit key of {t.BaoName} absent");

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
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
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
    public static async Task<Report> EndSessionsAsync(DbEndpoint connect, DbCredential credential, string db, TimeSpan wait, CancellationToken ct, Action? closedForTests = null)
    {
        const string EndSql = """
            SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE usename = current_user AND pid <> pg_backend_pid()
            """;
        const string CloseSql = """
            SELECT string_agg(format('ALTER DATABASE %I SET %s = 1', current_database(), setting), '; ')
              FROM unnest(ARRAY['idle_session_timeout', 'idle_in_transaction_session_timeout', 'statement_timeout']) setting
            """;
        var report = new Report();
        var end = DateTime.UtcNow + wait;
        long ended = 0;
        while (true)
        {
            try
            {
                await using var c = await OpenAsync(connect, credential.Username, credential.Password, db, ct, OwnSession);
                await ExecuteAsync(c, await ScalarAsync<string>(c, CloseSql, ct), ct);
                report.Changes.Add($"database {db}: new sessions end after a millisecond");
                closedForTests?.Invoke();
                // pg_terminate_backend only asks: repeat until none is left.
                long left;
                while ((left = await ScalarAsync<long>(c, EndSql, ct)) > 0 && DateTime.UtcNow < end)
                {
                    ended = Math.Max(ended, left);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                }
                Check(left == 0, $"role {credential.Username} still has {left} session(s) on {connect.Host}");
                if (ended > 0)
                {
                    report.Changes.Add($"role {credential.Username}: ended {ended} session(s)");
                }
                report.Verified.Add($"role {credential.Username} has no other session");
                return report;
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
            {
                report.Verified.Add($"database {db} is absent ({e.SqlState}): nothing to end");
                return report;
            }
            // The role may not log in yet: CloudNativePG lifts the suspension's refusal asynchronously. Or its
            // connections are all taken for a moment (53300), by a product that connects again.
            catch (Exception e) when (DateTime.UtcNow < end && (NotYet(e) || e is PostgresException { SqlState: PostgresErrorCodes.TooManyConnections }))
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

    private static async Task<NpgsqlConnection> OpenWhenReadyAsync(DbEndpoint connect, DbCredential credential, string db, TimeSpan wait, CancellationToken ct)
    {
        var end = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return await OpenAsync(connect, credential.Username, credential.Password, db, ct);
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
    /// (28P01, 28000), or a connection that could not be made. Anything else fails at once.
    /// </summary>
    private static bool NotYet(Exception e) => e switch
    {
        PostgresException p => p.SqlState is PostgresErrorCodes.InvalidCatalogName
            or PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification,
        NpgsqlException n => n.IsTransient,
        _ => false,
    };

    public static async Task<NpgsqlConnection> OpenAsync(DbEndpoint connect, string user, string password, string db, CancellationToken ct, string? options = null)
    {
        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = connect.Host,
            Port = connect.Port,
            Database = db,
            Username = user,
            Password = password,
            // Encrypted; the server certificate is not verified in the proof (no CA distributed).
            SslMode = connect.Encrypt ? SslMode.Require : SslMode.Disable,
            Timeout = 10,
            Pooling = false,
            Options = options,
        };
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

    private static bool RoleMatches(JsonElement data, TenantTarget t) =>
        Strings(data, "bound_service_account_names").SequenceEqual([t.ServiceAccount])
        && Strings(data, "bound_service_account_namespaces").SequenceEqual([t.Namespace])
        && Strings(data, "token_policies").SequenceEqual([t.BaoName])
        && data.TryGetProperty("token_ttl", out var ttl) && ttl.GetInt64() == RoleTtlSeconds;

    private static IEnumerable<string> Strings(JsonElement data, string name) =>
        data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString() ?? "")
            : [];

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

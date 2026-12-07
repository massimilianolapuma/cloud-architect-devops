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
    private async Task VerifyDatabaseAbsentAsync(TenantTarget t, DbCredential credential, DbEndpoint connect, Report report, CancellationToken ct)
    {
        var end = DateTime.UtcNow + databaseWait;
        while (true)
        {
            try
            {
                await using var c = await OpenAsync(connect, credential.Username, credential.Password, t.DbName, ct);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
            {
                report.Verified.Add($"database absent: {t.DbName} ({e.SqlState})");
                return;
            }
            if (DateTime.UtcNow > end)
            {
                throw new PostconditionException($"database {t.DbName} still exists");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>Waits for the database and the role's password (CloudNativePG applies them asynchronously).</summary>
    private async Task<NpgsqlConnection> WaitForDatabaseAsync(DbEndpoint connect, DbCredential credential, string db, CancellationToken ct)
    {
        var end = DateTime.UtcNow + databaseWait;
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

    public static async Task<NpgsqlConnection> OpenAsync(DbEndpoint connect, string user, string password, string db, CancellationToken ct)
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

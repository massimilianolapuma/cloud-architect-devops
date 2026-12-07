using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>
/// The cluster side of the tests, set up by test-cluster.sh: port-forwards to the shared
/// CloudNativePG cluster (PROVISIONER_TEST_PG_PORT) and to OpenBao
/// (PROVISIONER_TEST_BAO_ADDR), and a token of the service account the Job runs as
/// (PROVISIONER_TEST_SA_JWT). Without them the tests fail; they never skip.
/// Every kubectl call names context cad.
/// </summary>
public sealed class ClusterEnvironment
{
    private const string DataNamespace = "data";
    private readonly string _baoAddress;
    private readonly string _jwt;

    public ClusterEnvironment()
    {
        var port = Require("PROVISIONER_TEST_PG_PORT");
        _baoAddress = Require("PROVISIONER_TEST_BAO_ADDR");
        _jwt = Require("PROVISIONER_TEST_SA_JWT");
        // Without TLS: see DbEndpoint. The in-cluster Job always connects with TLS.
        Connect = new DbEndpoint("127.0.0.1", int.Parse(port, System.Globalization.CultureInfo.InvariantCulture), Encrypt: false);
    }

    /// <summary>Where the tests reach PostgreSQL: the port-forward, not the in-cluster name.</summary>
    public DbEndpoint Connect { get; }

    public static string NewTenantId() => "jt" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    public TenantTarget Target(string id) => TenantTarget.Create(
        id, "standard", TenantIds.DatabaseName(id), $"tenant-{id}", "tenant-secrets",
        "shared-rw.data.svc.cluster.local.", 5432);

    public async Task<Provisioner> ProvisionerAsync(CancellationToken ct, TimeSpan? databaseWait = null)
    {
        var bao = await LoginAsync(ct);
        return new Provisioner(bao, new BaoSettings(), databaseWait ?? TimeSpan.FromSeconds(60));
    }

    private async Task<OpenBaoClient> LoginAsync(CancellationToken ct)
    {
        var bao = new OpenBaoClient(new HttpClient { BaseAddress = new Uri(_baoAddress) });
        await bao.LoginKubernetesAsync("kubernetes", "provisioner", _jwt, ct);
        return bao;
    }

    /// <summary>The tenant chart's objects for a standard tenant, with a password made here.</summary>
    public async Task<DbCredential> CreateTenantDatabaseAsync(string id, CancellationToken ct)
    {
        var db = TenantIds.DatabaseName(id);
        var password = RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", 32);
        await Kubectl(ct, stdin: $$"""
            apiVersion: v1
            kind: Secret
            metadata:
              name: tenant-{{id}}-db
              namespace: {{DataNamespace}}
              labels: {cnpg.io/reload: "true", tenant.cad/id: "{{id}}"}
            type: kubernetes.io/basic-auth
            stringData:
              username: {{db}}
              password: {{password}}
            ---
            apiVersion: postgresql.cnpg.io/v1
            kind: DatabaseRole
            metadata: {name: tenant-{{id}}, namespace: {{DataNamespace}}}
            spec:
              cluster: {name: shared}
              name: {{db}}
              login: true
              passwordSecret: {name: tenant-{{id}}-db}
              databaseRoleReclaimPolicy: delete
            ---
            apiVersion: postgresql.cnpg.io/v1
            kind: Database
            metadata: {name: tenant-{{id}}, namespace: {{DataNamespace}}}
            spec:
              cluster: {name: shared}
              name: {{db}}
              owner: {{db}}
              ensure: present
            """, "apply", "-f", "-");
        await WaitAppliedAsync("databaserole", id, ct);
        await WaitAppliedAsync("database", id, ct);
        return new DbCredential(db, password);
    }

    public async Task MarkDatabaseAbsentAsync(string id, CancellationToken ct)
    {
        await Kubectl(ct, null, "-n", DataNamespace, "patch", "database.postgresql.cnpg.io", $"tenant-{id}",
            "--type", "merge", "-p", """{"spec":{"ensure":"absent"}}""");
        await WaitAppliedAsync("database", id, ct);
    }

    /// <summary>What removing the tenant file does: Database, DatabaseRole (dropped), Secret.</summary>
    public async Task RemoveTenantObjectsAsync(string id, CancellationToken ct)
    {
        await Kubectl(ct, null, "-n", DataNamespace, "delete", "--ignore-not-found", "--wait", "--timeout=120s",
            "database.postgresql.cnpg.io/tenant-" + id, "databaserole.postgresql.cnpg.io/tenant-" + id, "secret/tenant-" + id + "-db");
    }

    /// <summary>Removes what a test made, whatever state it stopped in; never hides the test's own failure.</summary>
    public async Task CleanUpAsync(string id, DbCredential? credential, CancellationToken ct)
    {
        try
        {
            await MarkDatabaseAbsentAsync(id, ct);
            var provisioner = await ProvisionerAsync(ct);
            await provisioner.DeprovisionAsync(Target(id), credential, Connect, ct);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"clean-up of {id}: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            await RemoveTenantObjectsAsync(id, ct);
        }
    }

    public async Task<TenantSnapshot> SnapshotAsync(string id, DbCredential credential, CancellationToken ct)
    {
        await using var c = await OpenAsync(credential, ct);
        var acl = await c.ScalarAsync<string>("SELECT datacl::text FROM pg_database WHERE datname = current_database()", ct);
        var publicConnect = await c.ScalarAsync<bool>(Provisioner.PublicCanConnectSql, ct);

        var bao = await LoginAsync(ct);
        var policy = (await bao.ReadAsync($"sys/policies/acl/tenant-{id}", ct))!.Value.GetProperty("data").GetProperty("policy").GetString()!;
        var role = (await bao.ReadAsync($"auth/kubernetes/role/tenant-{id}", ct))!.Value.GetProperty("data");
        var roleConfig = string.Join("|",
            role.GetProperty("bound_service_account_names").GetRawText(),
            role.GetProperty("bound_service_account_namespaces").GetRawText(),
            role.GetProperty("token_policies").GetRawText(),
            role.GetProperty("token_ttl").GetRawText());
        var key = (await bao.ReadAsync($"transit/keys/tenant-{id}", ct))!.Value.GetProperty("data").GetProperty("keys");
        var created = key.EnumerateObject().Select(p => p.Value.GetInt64()).Min();
        var meta = (await bao.ReadAsync($"secret/metadata/tenants/{id}/db", ct))!.Value.GetProperty("data");
        var versions = meta.GetProperty("versions").EnumerateObject().Count();
        var stored = (await bao.ReadAsync($"secret/data/tenants/{id}/db", ct))!.Value
            .GetProperty("data").GetProperty("data").GetProperty("password").GetString()!;
        return new TenantSnapshot(publicConnect, acl, policy, roleConfig, created, versions, stored);
    }

    public async Task<bool> OpenBaoObjectsAbsentAsync(string id, CancellationToken ct)
    {
        var bao = await LoginAsync(ct);
        foreach (var path in new[]
        {
            $"sys/policies/acl/tenant-{id}", $"auth/kubernetes/role/tenant-{id}",
            $"transit/keys/tenant-{id}", $"secret/metadata/tenants/{id}/db",
        })
        {
            if (await bao.ReadAsync(path, ct) is not null)
            {
                return false;
            }
        }
        return true;
    }

    public async Task ExecuteAsTenantAsync(DbCredential credential, string sql, CancellationToken ct)
    {
        await using var c = await OpenAsync(credential, ct);
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> TableExistsAsync(DbCredential credential, string table, CancellationToken ct)
    {
        await using var c = await OpenAsync(credential, ct);
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@t) IS NOT NULL", c);
        cmd.Parameters.AddWithValue("t", table);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private Task<NpgsqlConnection> OpenAsync(DbCredential credential, CancellationToken ct) =>
        Provisioner.OpenAsync(Connect, credential.Username, credential.Password, credential.Username, ct);

    private static async Task WaitAppliedAsync(string kind, string id, CancellationToken ct)
    {
        var end = DateTime.UtcNow.AddSeconds(120);
        while (true)
        {
            var status = await Kubectl(ct, null, "-n", DataNamespace, "get", $"{kind}.postgresql.cnpg.io", $"tenant-{id}",
                "-o", "jsonpath={.status.applied}/{.status.observedGeneration}/{.metadata.generation}");
            var parts = status.Split('/');
            if (parts[0] == "true" && parts[1] == parts[2])
            {
                return;
            }
            if (DateTime.UtcNow > end)
            {
                throw new TimeoutException($"{kind} tenant-{id} not applied: {status}");
            }
            await Task.Delay(1000, ct);
        }
    }

    private static async Task<string> Kubectl(CancellationToken ct, string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo("kubectl")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add("cad");
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi)!;
        if (stdin is not null)
        {
            await p.StandardInput.WriteAsync(stdin);
        }
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"kubectl {args.FirstOrDefault(a => !a.StartsWith('-'))} failed: {await stderr}");
        }
        return (await stdout).Trim();
    }

    private static string Require(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v
            ? v
            : throw new InvalidOperationException($"{name} is not set: run these tests with task provisioning:test");
}

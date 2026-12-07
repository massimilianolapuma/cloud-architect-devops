using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>
/// Plan Task 10, Step 3, run in machine cad against the shared CloudNativePG cluster and
/// the OpenBao that the bootstrap installed (task provisioning:test). The tenant's
/// database and role are made the way the tenant chart makes them: a basic-auth Secret,
/// a DatabaseRole and a Database in namespace data. Each test uses a tenant id of its own
/// and removes what it created.
/// </summary>
[Trait("Category", "Cluster")]
public class ClusterTests(ClusterEnvironment env) : IClassFixture<ClusterEnvironment>
{
    [Fact]
    public async Task Provision_Twice_SecondIsNoOp()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var id = ClusterEnvironment.NewTenantId();
        var credential = await env.CreateTenantDatabaseAsync(id, ct);
        var target = env.Target(id);
        var provisioner = await env.ProvisionerAsync(ct);
        try
        {
            var first = await provisioner.ProvisionAsync(target, credential, env.Connect, ct);
            Assert.Contains(first.Changes, c => c.Contains("REVOKE CONNECT", StringComparison.Ordinal));
            Assert.Contains(first.Changes, c => c.StartsWith("policy", StringComparison.Ordinal));
            Assert.Contains(first.Changes, c => c.StartsWith("kubernetes role", StringComparison.Ordinal));
            Assert.Contains(first.Changes, c => c.StartsWith("transit key", StringComparison.Ordinal));
            Assert.Contains(first.Changes, c => c.StartsWith("credential", StringComparison.Ordinal));
            var before = await env.SnapshotAsync(id, credential, ct);
            Assert.False(before.PublicCanConnect);

            var second = await provisioner.ProvisionAsync(target, credential, env.Connect, ct);

            Assert.Empty(second.Changes);
            Assert.Equal(before, await env.SnapshotAsync(id, credential, ct));
        }
        finally
        {
            await env.CleanUpAsync(id, credential, ct);
        }
    }

    [Fact]
    public async Task Provision_AfterDeprovision_StartsEmpty()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var id = ClusterEnvironment.NewTenantId();
        var target = env.Target(id);
        var provisioner = await env.ProvisionerAsync(ct);
        DbCredential? current = null;
        try
        {
            var first = current = await env.CreateTenantDatabaseAsync(id, ct);
            await provisioner.ProvisionAsync(target, first, env.Connect, ct);
            var gen1 = await env.SnapshotAsync(id, first, ct);
            await env.ExecuteAsTenantAsync(first, "CREATE TABLE marker (x int); INSERT INTO marker VALUES (1)", ct);

            // The purge as the chart declares it: the database absent, then the Job.
            await env.MarkDatabaseAbsentAsync(id, ct);
            var purge = await provisioner.DeprovisionAsync(target, first, env.Connect, ct);
            Assert.Contains(purge.Verified, v => v.StartsWith("database absent", StringComparison.Ordinal));
            Assert.True(await env.OpenBaoObjectsAbsentAsync(id, ct));
            await env.RemoveTenantObjectsAsync(id, ct);
            current = null;

            // Transit reports key creation times in seconds: make sure a new key cannot share one.
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            var second = current = await env.CreateTenantDatabaseAsync(id, ct);
            await provisioner.ProvisionAsync(target, second, env.Connect, ct);
            var gen2 = await env.SnapshotAsync(id, second, ct);

            Assert.True(gen2.TransitKeyCreated > gen1.TransitKeyCreated, "the transit key is a new one");
            Assert.Equal(1, gen2.CredentialVersions);
            Assert.Equal(second.Password, gen2.StoredPassword);
            Assert.NotEqual(first.Password, gen2.StoredPassword);
            Assert.False(await env.TableExistsAsync(second, "marker", ct));
        }
        finally
        {
            await env.CleanUpAsync(id, current, ct);
        }
    }

    [Fact]
    public async Task Deprovision_WhileDatabaseExists_FailsVerification()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var id = ClusterEnvironment.NewTenantId();
        var credential = await env.CreateTenantDatabaseAsync(id, ct);
        var provisioner = await env.ProvisionerAsync(ct, databaseWait: TimeSpan.FromSeconds(5));
        try
        {
            await provisioner.ProvisionAsync(env.Target(id), credential, env.Connect, ct);
            var error = await Assert.ThrowsAsync<PostconditionException>(
                () => provisioner.DeprovisionAsync(env.Target(id), credential, env.Connect, ct));
            Assert.Contains("still exists", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await env.CleanUpAsync(id, credential, ct);
        }
    }
}

/// <summary>State that the tests compare: database ACL, OpenBao objects, stored credential.</summary>
public sealed record TenantSnapshot(
    bool PublicCanConnect,
    string DatabaseAcl,
    string Policy,
    string RoleConfig,
    long TransitKeyCreated,
    int CredentialVersions,
    string StoredPassword);

internal static class NpgsqlExtensions
{
    public static async Task<T> ScalarAsync<T>(this NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        return (T)(await cmd.ExecuteScalarAsync(ct))!;
    }
}

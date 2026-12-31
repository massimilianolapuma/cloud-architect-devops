using System.Net;
using System.Net.Http.Json;
using Npgsql;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// The registry on a real PostgreSQL (task services:test:db, machine cad).
/// These are the tests a fake cannot prove: the 409 and re-onboarding come
/// from the uniqueness constraint and INSERT ... ON CONFLICT, not from a read
/// before the insert. Without TENANT_MANAGER_TEST_DB they fail; they never skip.
/// </summary>
[Trait("Category", "Database")]
public sealed class RegistryDatabaseTests : IDisposable
{
    private readonly string _connectionString;
    private readonly ApiFactory _factory;

    public RegistryDatabaseTests()
    {
        _connectionString = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
            ?? throw new InvalidOperationException(
                "TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
        _factory = new ApiFactory(_connectionString);
    }

    public void Dispose() => _factory.Dispose();

    // Ids unique per test run, so the tests share one database without reset.
    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..20];

    private static object Body(string id) => new { id, displayName = "Test tenant", env = "prod", tier = "standard" };

    private async Task<long> Scalar(string sql, string id)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task<long> OutboxCount(string id) =>
        Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id", id);

    private async Task<HttpStatusCode[]> PostInParallel(string id, int count)
    {
        // Warm up the server and the connection pool so the requests overlap.
        await _factory.ClientAs("reader").GetAsync("/tenants");
        var clients = Enumerable.Range(0, count).Select(_ => _factory.ClientAs("operator")).ToArray();
        using var start = new Barrier(count);
        var tasks = clients.Select(client => Task.Run(async () =>
        {
            start.SignalAndWait();
            return (await client.PostAsJsonAsync("/tenants", Body(id))).StatusCode;
        }));
        return await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Post_DuplicateId_Returns409_AndQueuesOneOutboxEntry()
    {
        var id = NewId("dup");
        var client = _factory.ClientAs("operator");

        var first = await client.PostAsJsonAsync("/tenants", Body(id));
        var second = await client.PostAsJsonAsync("/tenants", Body(id));

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(1, await OutboxCount(id));
    }

    [Fact]
    public async Task Post_SameIdInParallel_OneAcceptedOneConflict()
    {
        var id = NewId("par");

        var codes = await PostInParallel(id, 2);

        Assert.Single(codes, HttpStatusCode.Accepted);
        Assert.Single(codes, HttpStatusCode.Conflict);
        Assert.Equal(1, await OutboxCount(id));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM tenants WHERE id = @id", id));
    }

    [Fact]
    public async Task Post_DeletedIdInParallel_OneAcceptedOneConflict()
    {
        var id = NewId("del");
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var seed = new NpgsqlCommand(
                "INSERT INTO tenants (id, display_name, env, tier, cluster, class, ring, state, generation, updated_at) " +
                "VALUES (@id, 'Old tenant', 'test', 'standard', 'pool-a', 'customer', 'standard', 'deleted', 1, now())", connection);
            seed.Parameters.AddWithValue("id", id);
            await seed.ExecuteNonQueryAsync();
        }

        var codes = await PostInParallel(id, 2);

        Assert.Single(codes, HttpStatusCode.Accepted);
        Assert.Single(codes, HttpStatusCode.Conflict);
        Assert.Equal(2, await Scalar("SELECT generation FROM tenants WHERE id = @id", id));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND generation = 2", id));
    }

    [Fact]
    public async Task Events_AreAppendOnly()
    {
        var id = NewId("evt");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));

        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            Scalar("UPDATE tenant_events SET subject = 'mallory' WHERE tenant_id = @id RETURNING 1", id));
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            Scalar("DELETE FROM tenant_events WHERE tenant_id = @id RETURNING 1", id));

        Assert.Equal("P0001", update.SqlState);
        Assert.Equal("P0001", delete.SqlState);
    }

    [Fact]
    public async Task Offboarding_TwoSubjects_GraceZero_SuspendsFirst_AndQueuesNoPurge()
    {
        var id = NewId("off");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync($"/tenants/{id}");

        var same = await _factory.ClientAs("offboarder", "alice").PostAsync($"/tenants/{id}/offboarding/approval", null);
        var second = await _factory.ClientAs("offboarder", "bob").PostAsync($"/tenants/{id}/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Forbidden, same.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(1, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'suspend'", id));
        Assert.Equal(0, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'purge'", id));
        // Both times are the service's: the server's now() is another machine's clock, some milliseconds behind now and then.
        Assert.Equal(1, await Scalar(
            "SELECT count(*) FROM tenants WHERE id = @id AND state = 'suspended' AND purge_after <= updated_at AND purge_after > updated_at - interval '1 minute' AND suspension_applied_at IS NULL", id));
    }

    [Theory]
    [InlineData("env", "production")]
    [InlineData("env", null)]
    [InlineData("cluster", "Not A Name")]
    [InlineData("cluster", null)]
    [InlineData("ring", "snapshot")]
    [InlineData("ring", null)]
    public async Task TheTable_RefusesARowWithoutAKnownEnvironmentOrACluster(string column, string? value)
    {
        var id = NewId("chk");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Scalar(
            $"UPDATE tenants SET {column} = {(value is null ? "NULL" : $"'{value}'")} WHERE id = @id RETURNING 1", id));

        Assert.Equal(value is null ? PostgresErrorCodes.NotNullViolation : PostgresErrorCodes.CheckViolation, refused.SqlState);
    }

    [Fact]
    public async Task Suspend_ThenResume_OnPostgres()
    {
        var id = NewId("sus");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));

        var suspend = await _factory.ClientAs("operator", "olga").PostAsync($"/tenants/{id}/suspension", null);
        var again = await _factory.ClientAs("operator", "olga").PostAsync($"/tenants/{id}/suspension", null);
        var resume = await _factory.ClientAs("operator", "oscar").DeleteAsync($"/tenants/{id}/suspension");

        Assert.Equal(HttpStatusCode.Accepted, suspend.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, resume.StatusCode);
        Assert.Equal(1, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'suspend'", id));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'resume'", id));
    }

    [Fact]
    public async Task Class_OnPostgres_IsInTheRowAndInTheEvent()
    {
        var id = NewId("cls");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", new Dictionary<string, string> { ["id"] = id, ["displayName"] = "HQ", ["env"] = "prod", ["tier"] = "standard", ["class"] = "internal" });

        Assert.Equal(1, await Scalar("SELECT count(*) FROM tenants WHERE id = @id AND class = 'internal' AND ring = 'internal'", id));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM tenant_events WHERE tenant_id = @id AND kind = 'onboard' AND detail->>'class' = 'internal'", id));
    }

    [Fact]
    public async Task ChangeRing_OnPostgres_WritesRowEventAndOutboxEntry()
    {
        var id = NewId("rng");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));

        var early = await _factory.ClientAs("operator", "olga").PutAsJsonAsync($"/tenants/{id}/ring", new { ring = "early" });
        var refused = await _factory.ClientAs("operator", "olga").PutAsJsonAsync($"/tenants/{id}/ring", new { ring = "premium" });

        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Conflict), (early.StatusCode, refused.StatusCode));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM tenants WHERE id = @id AND ring = 'early'", id));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'change-ring'", id));
        Assert.Equal(1, await Scalar(
            "SELECT count(*) FROM tenant_events WHERE tenant_id = @id AND kind = 'change-ring' AND subject = 'olga' AND detail->>'from' = 'standard'", id));
    }

    [Fact]
    public async Task Outbox_Complete_RecordsCommitShaOnce()
    {
        var id = NewId("obx");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        var outbox = new PostgresOutbox(dataSource);
        var item = Assert.Single(await outbox.PendingAsync(10_000, CancellationToken.None), i => i.TenantId == id);
        var sha = new string('a', 40);

        await outbox.CompleteAsync(item, sha, CancellationToken.None);
        await outbox.CompleteAsync(item, sha, CancellationToken.None); // a retry after a crash

        Assert.DoesNotContain(await outbox.PendingAsync(10_000, CancellationToken.None), i => i.TenantId == id);
        Assert.Equal(1, await Scalar(
            $"SELECT count(*) FROM tenant_events WHERE tenant_id = @id AND kind = 'committed' AND commit_sha = '{sha}'", id));
    }

    [Fact]
    public async Task PurgeLookup_AcceptsOnlyAVerificationEventOfTheSameTenant()
    {
        var id = NewId("prg");
        var other = NewId("prg");
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        var outbox = new PostgresOutbox(dataSource);
        async Task<long> Insert(string tenant, string kind)
        {
            await using var command = dataSource.CreateCommand(
                "INSERT INTO tenant_events (tenant_id, generation, kind, subject, request_id, outcome) " +
                "VALUES (@t, 1, @k, 'hook', 'r', 'accepted') RETURNING id");
            command.Parameters.AddWithValue("t", tenant);
            command.Parameters.AddWithValue("k", kind);
            return (long)(await command.ExecuteScalarAsync())!;
        }
        var verified = await Insert(id, "purge-verified");
        var approval = await Insert(id, "offboarding-approved");

        Assert.True(await outbox.IsPurgeVerifiedAsync(id, new PurgeVerified(verified), CancellationToken.None));
        Assert.False(await outbox.IsPurgeVerifiedAsync(other, new PurgeVerified(verified), CancellationToken.None));
        Assert.False(await outbox.IsPurgeVerifiedAsync(id, new PurgeVerified(approval), CancellationToken.None));
    }
}

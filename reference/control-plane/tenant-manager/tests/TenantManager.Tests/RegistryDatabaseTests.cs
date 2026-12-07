using System.Net;
using System.Net.Http.Json;
using Npgsql;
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

    private static object Body(string id) => new { id, displayName = "Test tenant", tier = "standard" };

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
                "INSERT INTO tenants (id, display_name, tier, state, generation, updated_at) " +
                "VALUES (@id, 'Old tenant', 'standard', 'deleted', 1, now())", connection);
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
    public async Task Offboarding_TwoSubjects_GraceZero_SetsDeleting_AndQueuesPurge()
    {
        var id = NewId("off");
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync($"/tenants/{id}");

        var same = await _factory.ClientAs("offboarder", "alice").PostAsync($"/tenants/{id}/offboarding/approval", null);
        var second = await _factory.ClientAs("offboarder", "bob").PostAsync($"/tenants/{id}/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Forbidden, same.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(1, await Scalar("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'purge'", id));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM tenants WHERE id = @id AND state = 'deleting'", id));
    }
}

using System.Net.Http.Json;
using Npgsql;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.GitOps;

/// <summary>
/// From request to signed commit on a real PostgreSQL (task services:test:db):
/// the API queues one entry, the worker writes one commit and records its SHA.
/// </summary>
[Trait("Category", "Database")]
public sealed class OutboxDatabaseTests : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly string _connectionString;
    private readonly ApiFactory _factory;
    private readonly GitTestRepo _repo;

    public OutboxDatabaseTests(SigningKeyFixture keys)
    {
        _connectionString = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
            ?? throw new InvalidOperationException(
                "TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
        _factory = new ApiFactory(_connectionString);
        _repo = new GitTestRepo(keys);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _repo.Dispose();
    }

    [Fact]
    public async Task Post_ThenWorker_OneSignedCommit_ShaInEvents()
    {
        var id = $"wrk-{Guid.NewGuid():N}"[..20];
        Assert.Equal(System.Net.HttpStatusCode.Accepted,
            (await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", new { id, displayName = "W", tier = "premium" })).StatusCode);

        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        var registry = new PostgresTenantRegistry(dataSource, TimeProvider.System);
        var outbox = new OnlyTenant(new PostgresOutbox(dataSource), id);
        var processor = new OutboxProcessor(registry, outbox,
            new GitCliWriter(_repo.Options(), new PostgresOutbox(dataSource)),
            new PlacementOptions { StandardCluster = "cad", PremiumCluster = "cad" });

        Assert.Equal(1, await processor.ProcessPendingAsync(CancellationToken.None));
        Assert.Equal(0, await processor.ProcessPendingAsync(CancellationToken.None));

        var log = Assert.Single(_repo.Log());
        Assert.EndsWith($"tenant({id}): onboard", log);
        Assert.Contains("tier: \"premium\"", _repo.FileAtHead($"tenants/{id}.yaml"));
        await using var command = dataSource.CreateCommand(
            "SELECT commit_sha FROM tenant_events WHERE tenant_id = @id AND kind = 'committed'");
        command.Parameters.AddWithValue("id", id);
        Assert.Equal(log[..40], (string?)await command.ExecuteScalarAsync());
    }

    /// <summary>The test database is shared: the worker here sees only this test's tenant.</summary>
    private sealed class OnlyTenant(IOutboxStore inner, string tenantId) : IOutboxStore
    {
        public async Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct) =>
            (await inner.PendingAsync(10_000, ct)).Where(i => i.TenantId == tenantId).Take(max).ToList();

        public Task CompleteAsync(OutboxItem item, string commitSha, CancellationToken ct) =>
            inner.CompleteAsync(item, commitSha, ct);
    }
}

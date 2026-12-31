using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>
/// The Job that ends a tenant's sessions before its database is dropped, on a plain PostgreSQL 17 (task
/// services:test:db): what decides here is the server's own rules, not CloudNativePG's. Without
/// TENANT_MANAGER_TEST_DB these tests fail; they never skip.
/// </summary>
[Trait("Category", "Database")]
public sealed class EndSessionsDatabaseTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly string _server = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
        ?? throw new InvalidOperationException("TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
    private readonly string _name = $"tenant_es_{Guid.NewGuid():N}"[..24];
    private DbCredential _tenant = null!;
    private DbEndpoint _endpoint = null!;
    private NpgsqlConnection? _busy; // closed after its database: closing it first would wait for the statement

    public async Task InitializeAsync()
    {
        var server = new NpgsqlConnectionStringBuilder(_server);
        _endpoint = new DbEndpoint(server.Host!, server.Port, Encrypt: false);
        _tenant = new DbCredential(_name, Guid.NewGuid().ToString("N"));
        // As the chart declares them: an ordinary role that owns its database, 25 connections before a drop.
        await AdminAsync($"CREATE ROLE {_name} LOGIN PASSWORD '{_tenant.Password}' CONNECTION LIMIT 25");
        await AdminAsync($"CREATE DATABASE {_name} OWNER {_name}");
    }

    public async Task DisposeAsync()
    {
        await AdminAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");
        await AdminAsync($"DROP ROLE IF EXISTS {_name}");
        if (_busy is not null)
        {
            await _busy.DisposeAsync();
        }
    }

    private async Task AdminAsync(string sql)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Pooling = false }.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    private Task<NpgsqlConnection> OpenAsync() => Provisioner.OpenAsync(_endpoint, _tenant.Username, _tenant.Password, _name, CancellationToken.None);

    private Task<Report> EndAsync() => Provisioner.EndSessionsAsync(_endpoint, _tenant, _name, Wait, CancellationToken.None);

    /// <summary>A statement that runs on, as after the end of its Pod.</summary>
    private async Task<Task> RunningStatementAsync()
    {
        _busy = await OpenAsync();
        return new NpgsqlCommand("SELECT pg_sleep(600)", _busy) { CommandTimeout = 0 }.ExecuteScalarAsync();
    }

    [Fact]
    public async Task ARunningStatement_IsEnded_AndTheDatabaseCanBeDropped()
    {
        var statement = await RunningStatementAsync();

        await EndAsync();

        await Assert.ThrowsAnyAsync<NpgsqlException>(() => statement);
        await AdminAsync($"DROP DATABASE {_name}");
    }

    /// <summary>The retire phase of a tier change: the copy phase left the source read-only.</summary>
    [Fact]
    public async Task AFrozenDatabase_IsNoObstacle()
    {
        await Provisioner.FreezeAsync(_endpoint, _tenant, _name, Wait, CancellationToken.None);
        var statement = await RunningStatementAsync();

        await EndAsync();

        await Assert.ThrowsAnyAsync<NpgsqlException>(() => statement);
        await AdminAsync($"DROP DATABASE {_name}");
    }

    /// <summary>A Pod killed after it closed the database and before it ended the sessions: the next attempt finishes.</summary>
    [Fact]
    public async Task AnAttemptKilledHalfway_IsFinishedByTheNext()
    {
        var statement = await RunningStatementAsync();
        using var killed = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provisioner.EndSessionsAsync(_endpoint, _tenant, _name, Wait, killed.Token,
            closedForTests: killed.Cancel));
        Assert.False(statement.IsCompleted);

        await EndAsync();
        await EndAsync(); // and once more, as a Job that Argo CD makes again

        await Assert.ThrowsAnyAsync<NpgsqlException>(() => statement);
        await AdminAsync($"DROP DATABASE {_name}");
    }

    /// <summary>A product that connects again within milliseconds does not keep the database from being dropped.</summary>
    [Fact]
    public async Task AProductThatKeepsConnecting_DoesNotBlockTheDrop()
    {
        using var stop = new CancellationTokenSource();
        var opened = 0;
        var product = Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var c = await OpenAsync();
                    Interlocked.Increment(ref opened);
                    while (!stop.IsCancellationRequested)
                    {
                        await new NpgsqlCommand("SELECT 1", c).ExecuteScalarAsync();
                        await Task.Delay(50);
                    }
                }
                catch (NpgsqlException)
                {
                    await Task.Delay(20);
                }
            }
        })).ToArray();
        while (Volatile.Read(ref opened) < 5)
        {
            await Task.Delay(20);
        }

        try
        {
            await EndAsync();
            await AdminAsync($"DROP DATABASE {_name}");
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(product);
        }
    }

    [Fact]
    public async Task ADatabaseThatIsGone_HasNothingToEnd()
    {
        await AdminAsync($"DROP DATABASE {_name}");

        Assert.Contains((await EndAsync()).Verified, v => v.Contains("3D000", StringComparison.Ordinal));
    }
}

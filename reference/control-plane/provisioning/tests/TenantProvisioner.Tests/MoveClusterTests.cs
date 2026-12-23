using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>
/// The tier change's steps on the shared CloudNativePG cluster of the bootstrap (task
/// provisioning:test): the freeze of the source and the verification of the copy (design D10).
/// </summary>
[Trait("Category", "Cluster")]
public class MoveClusterTests(ClusterEnvironment env) : IClassFixture<ClusterEnvironment>
{
    [Fact]
    public async Task Freeze_EndsOtherSessions_NewSessionsAreReadOnly_ReadsGoOn_SecondRunChangesNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var id = ClusterEnvironment.NewTenantId();
        var credential = await env.CreateTenantDatabaseAsync(id, ct);
        try
        {
            await env.ExecuteAsTenantAsync(credential, "CREATE TABLE writes (seq int); INSERT INTO writes VALUES (1)", ct);
            await using var open = await Provisioner.OpenAsync(env.Connect, credential.Username, credential.Password, credential.Username, ct);

            var first = await Provisioner.FreezeAsync(env.Connect, credential, credential.Username, TimeSpan.FromSeconds(30), ct);
            var second = await Provisioner.FreezeAsync(env.Connect, credential, credential.Username, TimeSpan.FromSeconds(30), ct);

            Assert.Contains(first.Changes, c => c.Contains("default_transaction_read_only", StringComparison.Ordinal));
            Assert.Contains(first.Changes, c => c.Contains("1 other session", StringComparison.Ordinal));
            Assert.Empty(second.Changes);
            Assert.ThrowsAny<Exception>(() => new NpgsqlCommand("SELECT 1", open).ExecuteScalar());
            var write = await Assert.ThrowsAsync<PostgresException>(() =>
                env.ExecuteAsTenantAsync(credential, "INSERT INTO writes VALUES (2)", ct));
            Assert.Equal("25006", write.SqlState);
            await env.ExecuteAsTenantAsync(credential, "SELECT count(*) FROM writes", ct);
        }
        finally
        {
            await env.CleanUpAsync(id, credential, ct);
        }
    }

    /// <summary>
    /// Before a purge (ADR 0012): a statement that runs on after its Pod has ended blocks DROP DATABASE.
    /// The tenant's own role ends it, with no right of an administrator.
    /// </summary>
    [Fact]
    public async Task EndSessions_EndsARunningStatementOfTheRole_AndNothingOfAnotherTenant_ThenTheDatabaseTakesNoNewOne()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var (id, other) = (ClusterEnvironment.NewTenantId(), ClusterEnvironment.NewTenantId());
        var credential = await env.CreateTenantDatabaseAsync(id, ct);
        var neighbour = await env.CreateTenantDatabaseAsync(other, ct);
        try
        {
            await using var busy = await Provisioner.OpenAsync(env.Connect, credential.Username, credential.Password, id.DbOf(), ct);
            await using var untouched = await Provisioner.OpenAsync(env.Connect, neighbour.Username, neighbour.Password, other.DbOf(), ct);
            var statement = new NpgsqlCommand("SELECT pg_sleep(600)", busy) { CommandTimeout = 0 }.ExecuteScalarAsync(ct);

            var first = await Provisioner.EndSessionsAsync(env.Connect, credential, id.DbOf(), TimeSpan.FromSeconds(30), ct);
            var again = await Assert.ThrowsAsync<PostgresException>(() => env.ExecuteAsTenantAsync(credential, "SELECT 1", ct));

            Assert.Contains(first.Changes, c => c.Contains("1 session", StringComparison.Ordinal));
            var ended = await Assert.ThrowsAnyAsync<NpgsqlException>(() => statement);
            Assert.True(ended is not PostgresException p || p.SqlState == PostgresErrorCodes.AdminShutdown, ended.Message);
            Assert.Equal(PostgresErrorCodes.TooManyConnections, again.SqlState);
            Assert.Equal(1, await new NpgsqlCommand("SELECT 1", untouched).ExecuteScalarAsync(ct));
            // As when the Job runs again after the drop: SQLSTATE 3D000, nothing to end.
            var absent = await Provisioner.EndSessionsAsync(env.Connect, credential, "tenant_absent", TimeSpan.FromSeconds(5), ct);
            Assert.Contains(absent.Verified, v => v.Contains("3D000", StringComparison.Ordinal));
        }
        finally
        {
            await env.CleanUpAsync(id, credential, ct);
            await env.CleanUpAsync(other, neighbour, ct);
        }
    }

    [Fact]
    public async Task VerifyCopy_SameTablesAndRows_Passes_ARowMissing_Fails_SourceNotFrozen_Fails()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var src = ClusterEnvironment.NewTenantId();
        var dst = ClusterEnvironment.NewTenantId();
        var source = await env.CreateTenantDatabaseAsync(src, ct);
        var destination = await env.CreateTenantDatabaseAsync(dst, ct);
        try
        {
            const string Rows = "CREATE TABLE \"Mixed Case\" (id int); INSERT INTO \"Mixed Case\" SELECT generate_series(1, 50);" +
                                "CREATE TABLE writes (seq int); INSERT INTO writes VALUES (1), (2)";
            await env.ExecuteAsTenantAsync(source, Rows, ct);
            await env.ExecuteAsTenantAsync(destination, Rows, ct);
            var notFrozen = await Assert.ThrowsAsync<PostconditionException>(() =>
                Provisioner.VerifyCopyAsync(env.Connect, source, src.DbOf(), env.Connect, destination, dst.DbOf(), ct));
            Assert.Contains("not frozen", notFrozen.Message, StringComparison.Ordinal);

            await Provisioner.FreezeAsync(env.Connect, source, src.DbOf(), TimeSpan.FromSeconds(30), ct);
            var ok = await Provisioner.VerifyCopyAsync(env.Connect, source, src.DbOf(), env.Connect, destination, dst.DbOf(), ct);
            Assert.Contains(ok.Verified, v => v.Contains("2 tables, 52 rows", StringComparison.Ordinal));

            await env.ExecuteAsTenantAsync(destination, "DELETE FROM writes WHERE seq = 2", ct);
            var missing = await Assert.ThrowsAsync<PostconditionException>(() =>
                Provisioner.VerifyCopyAsync(env.Connect, source, src.DbOf(), env.Connect, destination, dst.DbOf(), ct));
            Assert.Contains("public.writes", missing.Message, StringComparison.Ordinal);
        }
        finally
        {
            await env.CleanUpAsync(src, source, ct);
            await env.CleanUpAsync(dst, destination, ct);
        }
    }
}

internal static class TenantIdExtensions
{
    public static string DbOf(this string id) => TenantIds.DatabaseName(id);
}

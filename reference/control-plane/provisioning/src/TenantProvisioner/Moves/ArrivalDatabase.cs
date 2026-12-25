using System.Diagnostics;
using Npgsql;

namespace TenantProvisioner.Moves;

/// <summary>What stands in the database of an arriving tenant.</summary>
/// <param name="HasObjects">Something that is not the server's own or an extension's.</param>
/// <param name="Loading">The mark of a load that has not been accepted.</param>
public sealed record ArrivalState(bool HasObjects, bool Loading);

/// <summary>The empty database <c>tenant_&lt;id&gt;</c> of an arriving tenant, into which a move is loaded.</summary>
public interface IArrivalDatabase
{
    /// <summary>A session with the lock of the database. It runs none of the tenant's code.</summary>
    Task<IArrivalLock> LockAsync(string password, CancellationToken ct);

    /// <summary>Loads a dump as the tenant's own role, in one transaction: all of it, or nothing. <b>Here the tenant's code runs.</b></summary>
    Task LoadAsync(string password, Func<Stream, CancellationToken, Task> dump, CancellationToken ct);

    /// <summary>The version of pg_restore at this side.</summary>
    Task<string> ToolAsync(CancellationToken ct);
}

public interface IArrivalLock : IAsyncDisposable
{
    Task<ArrivalState> StateAsync(CancellationToken ct);

    Task MarkAsync(bool loading, CancellationToken ct);

    /// <summary>Drops everything that the tenant's role owns in this database.</summary>
    Task EmptyAsync(CancellationToken ct);

    /// <summary>
    /// Fails if this session has lost the lock. The tenant's code runs under the same role and may end this session, so
    /// it is asked again after the load.
    /// </summary>
    Task CheckHeldAsync(CancellationToken ct);

    /// <summary>Ends every other session of the tenant's role, until there is none.</summary>
    Task EndOthersAsync(CancellationToken ct);
}

/// <summary>
/// The end of a load, by the provisioning Job of an accepted tenant, before the product's wave. A tenant accepted while
/// it was closed gets it at its first resume.
/// </summary>
public static class Acceptance
{
    /// <summary>
    /// Under the lock of the load: deletes the key pair, so no load can begin any more; ends every other session of the
    /// role, so none goes on; takes the mark away. In that order, so a Job killed anywhere is finished by the next. The
    /// Job runs again in every later state of this generation: then neither pair nor mark is there, and it touches
    /// nothing, above all not the sessions of the living product.
    /// </summary>
    public static async Task RunAsync(IArrivalDatabase database, string password, MovePair pair, Report report, CancellationToken ct)
    {
        await using var held = await database.LockAsync(password, ct);
        var loading = (await held.StateAsync(ct)).Loading;
        if (!loading && !await pair.ExistsAsync(ct))
        {
            report.Verified.Add($"the load of this arrival was closed before: no key pair {pair.Name}, no mark");
            return;
        }
        await pair.DeleteAsync(ct);
        report.Changes.Add($"key pair {pair.Name} deleted");
        await held.EndOthersAsync(ct);
        await held.CheckHeldAsync(ct);
        await held.MarkAsync(loading: false, ct);
        if ((await held.StateAsync(ct)).Loading)
        {
            throw new PostconditionException("the mark of the load is still there");
        }
        report.Changes.Add("the mark of the load removed");
        report.Verified.Add($"the load is closed: key pair {pair.Name} absent, no other session of the role, no mark");
    }
}

/// <summary>
/// The arriving database on its server. The mark is a comment on the database, as in the restore of ADR 0016. The
/// tenant's role owns the database and can write that comment too: README, "What the tenant's own code can do".
/// </summary>
public sealed class PostgresArrival(DbEndpoint server, string role, string db, TimeSpan wait) : IArrivalDatabase
{
    public const string Mark = "loading";

    /// <summary>
    /// Whatever is owned by somebody other than the server's own administrator is in pg_shdepend, of every kind, large
    /// objects included; tables and functions of that administrator are looked for apart. Extensions and what belongs to
    /// them do not count: the operator makes them before the load.
    /// </summary>
    internal const string StateSql = """
        SELECT EXISTS (
                 SELECT 1 FROM pg_shdepend s
                  WHERE s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) AND s.deptype = 'o'
                    AND s.classid <> 'pg_extension'::regclass
                    AND NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.classid = s.classid AND e.objid = s.objid AND e.deptype = 'e'))
            OR EXISTS (
                 SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                  WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                    AND NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.classid = 'pg_class'::regclass AND e.objid = c.oid AND e.deptype = 'e'))
            OR EXISTS (
                 SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                  WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                    AND NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.classid = 'pg_proc'::regclass AND e.objid = p.oid AND e.deptype = 'e')),
               coalesce(shobj_description((SELECT oid FROM pg_database WHERE datname = current_database()), 'pg_database') = 'loading', false)
        """;

    public async Task<IArrivalLock> LockAsync(string password, CancellationToken ct)
    {
        var credential = new DbCredential(role, password);
        var c = await Provisioner.OpenWhenReadyAsync(server, credential, db, wait, ct, MoveSession.Options);
        try
        {
            await PostgresLogin.TakeLockAsync(c, ct);
            return new Held(c, wait);
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
    }

    public async Task LoadAsync(string password, Func<Stream, CancellationToken, Task> dump, CancellationToken ct) =>
        await PgTools.RunAsync(PgTools.Restore(server, new DbCredential(role, password), db), dump, null, ct);

    public Task<string> ToolAsync(CancellationToken ct) => PgTools.VersionAsync("pg_restore", ct);

    private sealed class Held(NpgsqlConnection c, TimeSpan wait) : IArrivalLock
    {
        public async Task<ArrivalState> StateAsync(CancellationToken ct)
        {
            await using var command = MoveSession.Command(c, StateSql);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new ArrivalState(reader.GetBoolean(0), reader.GetBoolean(1));
        }

        public async Task MarkAsync(bool loading, CancellationToken ct) => await MoveSession.ExecuteAsync(c,
            await MoveSession.ScalarAsync<string>(c, $"SELECT format('COMMENT ON DATABASE %I IS {(loading ? $"''{Mark}''" : "NULL")}', current_database())", ct), ct);

        public Task EmptyAsync(CancellationToken ct) => MoveSession.ExecuteAsync(c, "DROP OWNED BY CURRENT_USER CASCADE", ct);

        public async Task CheckHeldAsync(CancellationToken ct)
        {
            if (!await MoveSession.ScalarAsync<bool>(c, "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted)", ct))
            {
                throw new PostconditionException("the lock of the load was lost");
            }
        }

        public async Task EndOthersAsync(CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            while (await MoveSession.ScalarAsync<long>(c, MoveSession.EndOthers, ct) > 0) // it only asks: until none is found
            {
                if (clock.Elapsed > wait)
                {
                    throw new PostconditionException("the tenant's role still has other sessions");
                }
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }

        public ValueTask DisposeAsync() => c.DisposeAsync();
    }
}

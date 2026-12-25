using System.Diagnostics;
using Npgsql;

namespace TenantProvisioner.Moves;

/// <summary>What stands in the database of an arriving tenant.</summary>
/// <param name="HasObjects">Something that is not the server's own or an extension's.</param>
/// <param name="Comment">The comment on the database: the mark of a load (<see cref="LoadMark"/>), or somebody else's text.</param>
public sealed record ArrivalState(bool HasObjects, string? Comment);

/// <summary>The empty database <c>tenant_&lt;id&gt;</c> of an arriving tenant, into which a move is loaded.</summary>
public interface IArrivalDatabase
{
    /// <summary>A session with the lock of the database. It runs none of the tenant's code.</summary>
    Task<IArrivalLock> LockAsync(string password, CancellationToken ct);

    /// <summary>Loads a dump as the tenant's own role, in one transaction: all of it, or nothing. <b>Here the tenant's code runs.</b> <paramref name="dump"/> gives the dump from its beginning, each time it is asked.</summary>
    Task LoadAsync(string password, Func<Stream, CancellationToken, Task> dump, CancellationToken ct);

    /// <summary>The version of pg_restore at this side.</summary>
    Task<string> ToolAsync(CancellationToken ct);
}

public interface IArrivalLock : IAsyncDisposable
{
    Task<ArrivalState> StateAsync(CancellationToken ct);

    /// <summary>Writes the mark, or takes it away.</summary>
    Task MarkAsync(LoadMark? mark, CancellationToken ct);

    /// <summary>The rows of each table, counted now. No code of the tenant runs for it.</summary>
    Task<IReadOnlyDictionary<string, long>> RowsAsync(CancellationToken ct);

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
    /// Under the lock of the load. While the key pair is there a load could still begin, so nothing is taken from what a
    /// Job said earlier: the database must have the mark of exactly the accepted result, and must hold its tables with
    /// their rows. If not, the pair stays and the Job fails, so nothing opens. Then the pair goes, every other session of
    /// the role is ended, and the mark is taken away; a Job killed in between is finished by the next, which finds no
    /// pair and that same mark, and looks at the data once more. In every later state of this generation neither is there, and nothing is touched, above
    /// all not the sessions of the living product.
    /// </summary>
    /// <param name="accepted">What was accepted, from the signed tenant file. Null if the Job was not told.</param>
    /// <param name="signed">The lists of that result, checked against its hash, or null if this Job cannot see the files.</param>
    public static async Task RunAsync(IArrivalDatabase database, string password, MovePair pair, LoadMark? accepted,
        Func<CancellationToken, Task<TenantLists?>> signed, Report report, CancellationToken ct)
    {
        await using var held = await database.LockAsync(password, ct);
        var state = await held.StateAsync(ct);
        var open = await pair.ExistsAsync(ct);
        if (!open && !LoadMark.Claims(state.Comment))
        {
            report.Verified.Add($"the load of this arrival was closed before: no key pair {pair.Name}, no mark");
            return;
        }
        if (WhyNot(state.Comment, open, accepted) is { } why)
        {
            throw new MoveRefusedException($"{why}: nothing was changed");
        }
        // Also when the pair is gone already: that is only what OpenBao says, and nobody has written since.
        report.Verified.Add(await CheckDataAsync(held, state, await signed(ct), ct));
        if (open)
        {
            await pair.DeleteAsync(ct);
            report.Changes.Add($"key pair {pair.Name} deleted");
        }
        await held.EndOthersAsync(ct);
        await held.CheckHeldAsync(ct);
        await held.MarkAsync(null, ct);
        if ((await held.StateAsync(ct)).Comment is not null)
        {
            throw new PostconditionException("the mark of the load is still there");
        }
        report.Changes.Add("the mark of the load removed");
        report.Verified.Add($"the load is closed: key pair {pair.Name} absent, no other session of the role, no mark");
    }

    /// <summary>
    /// Why the load that is there is not the one to close, or null. The pair goes before the mark, so a mark without a
    /// pair is what a killed Job leaves, if it is the accepted one; a pair without a mark is never that.
    /// </summary>
    private static string? WhyNot(string? comment, bool open, LoadMark? accepted)
    {
        var pair = open ? "the key pair is there" : "the key pair is gone";
        return accepted is null ? $"{pair}, the load is open, and this Job was not told which result was accepted"
            : comment is null ? $"{pair}, and the database has no mark: nothing was loaded, or somebody took the mark away"
            : LoadMark.Read(comment) is not { } mark ? $"{pair}, and the comment on the database is not a mark that can be read"
            : mark != accepted ? $"{pair}, and the database has the mark of {Name(mark)}, while {Name(accepted)} was accepted"
            : null;
    }

    private static string Name(LoadMark mark) => $"{(mark.IsRehearsal ? "rehearsal" : "stop")} {mark.Number} with result {mark.ResultHash[..8]}";

    /// <summary>The cheap part of the lists: which tables, and how many rows in each.</summary>
    private static async Task<string> CheckDataAsync(IArrivalLock held, ArrivalState state, TenantLists? signed, CancellationToken ct)
    {
        if (!state.HasObjects)
        {
            throw new MoveRefusedException("the database that is accepted is empty: nothing was changed");
        }
        if (signed is null)
        {
            return "the database is not empty. Its rows were NOT compared: this Job does not see the source's lists";
        }
        var rows = await held.RowsAsync(ct);
        var wrong = signed.Tables.Where(t => !rows.TryGetValue(t.Name, out var n) || n != t.Rows).Select(t => t.Name)
            .Concat(rows.Keys.Except(signed.Tables.Select(t => t.Name), StringComparer.Ordinal)).ToList();
        return wrong.Count == 0 ? $"{rows.Count} tables with {rows.Values.Sum()} rows, as in the signed lists"
            : throw new MoveRefusedException($"the database has not the tables and rows of the accepted lists: {string.Join(", ", wrong)}; nothing was changed");
    }
}

/// <summary>
/// The arriving database on its server. The mark is a comment on the database, as in the restore of ADR 0016. The
/// tenant's role owns the database and can write that comment too: README, "What the tenant's own code can do".
/// </summary>
public sealed class PostgresArrival(DbEndpoint server, string role, string db, TimeSpan wait) : IArrivalDatabase
{
    /// <summary>
    /// Whatever is owned by somebody other than the server's own administrator is in pg_shdepend, of every kind, large
    /// objects included; tables and functions of that administrator are looked for apart. Extensions and what belongs to
    /// them do not count: the operator makes them before the load. Of a composite type (dblink has one) only the type
    /// belongs to the extension and not its row in pg_class; an index stands with its table.
    /// </summary>
    internal const string StateSql = """
        SELECT EXISTS (
                 SELECT 1 FROM pg_shdepend s
                  WHERE s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) AND s.deptype = 'o'
                    AND s.classid <> 'pg_extension'::regclass
                    AND NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.classid = s.classid AND e.objid = s.objid AND e.deptype = 'e'))
            OR EXISTS (
                 SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                  WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND c.relkind NOT IN ('i', 'I')
                    AND NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.deptype = 'e'
                                       AND (e.classid = 'pg_class'::regclass AND e.objid = c.oid OR e.classid = 'pg_type'::regclass AND e.objid = c.reltype)))
            OR EXISTS (
                 SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                  WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                    AND NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.classid = 'pg_proc'::regclass AND e.objid = p.oid AND e.deptype = 'e')),
               shobj_description((SELECT oid FROM pg_database WHERE datname = current_database()), 'pg_database')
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

    public async Task LoadAsync(string password, Func<Stream, CancellationToken, Task> dump, CancellationToken ct)
    {
        try
        {
            await PgTools.RunAsync(PgTools.Restore(server, new DbCredential(role, password), db), dump, null, ct);
        }
        catch (ToolException e) when (e.Entry is { } entry)
        {
            // The name comes from the dump's own table of contents, not from what the program printed.
            throw new PostconditionException($"{e.Message}, at {await PgTools.EntryAsync(entry, dump, ct) ?? $"entry {entry}"}");
        }
    }

    public Task<string> ToolAsync(CancellationToken ct) => PgTools.VersionAsync("pg_restore", ct);

    private sealed class Held(NpgsqlConnection c, TimeSpan wait) : IArrivalLock
    {
        public async Task<ArrivalState> StateAsync(CancellationToken ct)
        {
            await using var command = MoveSession.Command(c, StateSql);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new ArrivalState(reader.GetBoolean(0), await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1));
        }

        /// <summary>A mark has no character that a string literal could end with: a word, a number and a hash.</summary>
        public async Task MarkAsync(LoadMark? mark, CancellationToken ct) => await MoveSession.ExecuteAsync(c,
            await MoveSession.ScalarAsync<string>(c, $"SELECT format('COMMENT ON DATABASE %I IS {(mark is null ? "NULL" : $"''{mark}''")}', current_database())", ct), ct);

        public async Task<IReadOnlyDictionary<string, long>> RowsAsync(CancellationToken ct)
        {
            await MoveSession.ExecuteAsync(c, "SET row_security = off; SET quote_all_identifiers = off", ct); // hidden rows are an error, names as in the lists
            var rows = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var table in await MoveSession.TablesAsync(c, ct))
            {
                rows[table.Name] = await MoveSession.ScalarAsync<long>(c, $"SELECT count(*) FROM ONLY {table.Name}", ct);
            }
            return rows;
        }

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

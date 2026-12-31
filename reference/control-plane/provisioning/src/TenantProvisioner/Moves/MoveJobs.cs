using System.Diagnostics;

namespace TenantProvisioner.Moves;

/// <summary>What a Job of a move works on: its purpose, and the encrypted columns declared at step 1. Both come from
/// this side's own signed tenant file, never from what the other side sent.</summary>
public sealed record MoveTask(ListHeader Header, IReadOnlyCollection<EncryptedColumn> Encrypted);

/// <summary>The target's pair as the source knows it. <paramref name="PublicKey"/> has to be the one in the
/// <c>arrival</c> whose signature this side's service checked: the plaintexts are sealed for whoever has its other half.</summary>
public sealed record TargetKey(string Pair, string PublicKey);

public interface ITenantPods
{
    /// <summary>The Pods of a namespace that have not ended.</summary>
    Task<int> LivingAsync(string ns, CancellationToken ct);
}

/// <summary>The tenant's database at this side, opened with the password that is valid now.</summary>
public interface ITenantData
{
    /// <summary>Opens the database for lists, all of one moment.</summary>
    Task<IListSource> OpenAsync(string password, CancellationToken ct);

    /// <summary>Dumps the snapshot of an open source, as the tenant's role.</summary>
    Task DumpAsync(string password, string snapshot, Func<Stream, CancellationToken, Task> to, CancellationToken ct);
}

/// <summary>
/// Mode <c>out</c>, at the source, in a stop: waits until the tenant has no Pod, closes the login, sees that
/// the logins of the releases are closed and that nothing runs, makes the files, and looks
/// again. If one thing is not so it fails and there is no result. The login stays closed: a later Job opens it
/// (<see cref="StopPassword.ReopenAsync"/>).
/// </summary>
public sealed class OutJob(StopPassword password, ITenantPods pods, ITenantData data, IFieldCipher cipher, ISourceFiles files)
{
    public TimeSpan Wait { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long it waits for the Pods before it touches the login. Zero: it looks once.</summary>
    public TimeSpan PodsWait { get; init; }
    public TimeSpan PodsPause { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SayEvery { get; init; } = TimeSpan.FromMinutes(1);
    public Action<string> Say { get; init; } = Console.WriteLine;

    public async Task<SourceResult> RunAsync(MoveTask task, TargetKey target, CancellationToken ct)
    {
        var stop = task.Header.Stop ?? throw new MoveRefusedException("mode out needs a stop: a rehearsal has a mode of its own");
        files.Begin();
        var erasures = await SourceFiles.ErasuresAsync(files, ct); // before the login is closed: a person brings it
        await WaitForPodsAsync(task.Header.Tenant, ct);
        await using var login = await password.CloseAsync(stop, ct); // holds the lock until the end
        await CheckLoginsAreClosedAsync(login.Session, Wait, ct); // before the sessions: an open login would only open the next
        await CheckNothingRunsAsync(task, login.Session, ct);
        var (lists, result) = await SourceFiles.MakeAsync(task, target, login.Password, erasures, data, cipher, files, ct);
        // A login that is open now may have written behind the files, so nobody waits here. Asked again at the very end: the
        // sessions in between can take minutes.
        await CheckLoginsAreClosedAsync(login.Session, TimeSpan.Zero, ct);
        await CheckNothingRunsAsync(task, login.Session, ct);
        await password.CheckOldIsRefusedAsync(ct);
        await CheckLoginsAreClosedAsync(login.Session, TimeSpan.Zero, ct);
        await files.FinishAsync(lists, result.ToString(), ct);
        return result;
    }

    /// <summary>A migration may be running, and it needs the login. Whoever is still there at the end stops the move, and nothing was changed.</summary>
    private async Task WaitForPodsAsync(string tenant, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? said = null;
        int living;
        while ((living = await pods.LivingAsync(MoveNames.Key(tenant), ct)) > 0)
        {
            var left = PodsWait - clock.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                throw new PodsLeftException(tenant, living);
            }
            if (said is null || clock.Elapsed - said >= SayEvery)
            {
                Say($"waits for {living} Pod(s) of tenant {tenant} to end");
                said = clock.Elapsed;
            }
            await Task.Delay(left < PodsPause ? left : PodsPause, ct);
        }
    }

    /// <summary>
    /// The chart closes the logins of the releases before this Job begins, and in an ordinary run they are closed. An
    /// administrator can have opened one, no tenant file may name it, or the stop is being called off while this Job works.
    /// </summary>
    private async Task CheckLoginsAreClosedAsync(ILoginSession session, TimeSpan wait, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        IReadOnlyList<string> open;
        while ((open = await session.OpenLoginsAsync(ct)).Count > 0)
        {
            if (clock.Elapsed >= wait)
            {
                throw new PostconditionException($"still open in a stop: {string.Join(", ", open)}");
            }
            await Task.Delay(Pause, ct);
        }
    }

    private async Task CheckNothingRunsAsync(MoveTask task, ILoginSession session, CancellationToken ct)
    {
        var living = await pods.LivingAsync(MoveNames.Key(task.Header.Tenant), ct);
        if (living > 0)
        {
            throw new PostconditionException($"tenant {task.Header.Tenant} still has {living} Pod(s)");
        }
        // The server only asks a session to end, so look until none is left.
        var clock = Stopwatch.StartNew();
        long left;
        await session.EndOwnSessionsAsync(ct);
        while ((left = await session.OtherSessionsAsync(ct)) > 0)
        {
            if (clock.Elapsed > Wait)
            {
                throw new PostconditionException($"the database of tenant {task.Header.Tenant} still has {left} other session(s)");
            }
            await Task.Delay(Pause, ct);
            await session.EndOwnSessionsAsync(ct);
        }
    }
}

/// <summary>
/// Mode <c>rehearsal</c>, at the source, while the tenant works: the same files from one snapshot. It touches neither
/// password nor sessions, and its result carries the mark that no departure takes.
/// </summary>
public sealed class RehearsalJob(ITenantData data, IFieldCipher cipher, ISourceFiles files)
{
    public async Task<SourceResult> RunAsync(MoveTask task, string password, TargetKey target, CancellationToken ct)
    {
        if (!task.Header.IsRehearsal)
        {
            throw new MoveRefusedException("mode rehearsal makes no lists for a stop");
        }
        files.Begin();
        var (lists, result) = await SourceFiles.MakeAsync(task, target, password, await SourceFiles.ErasuresAsync(files, ct), data, cipher, files, ct);
        await files.FinishAsync(lists, result.ToString(), ct);
        return result;
    }
}

internal static class SourceFiles
{
    public static async Task<byte[]> ErasuresAsync(ISourceFiles files, CancellationToken ct)
    {
        var erasures = await files.ErasuresAsync(ct);
        _ = Erasures.Count(erasures); // readable, or nothing is made
        return erasures;
    }

    /// <summary>
    /// Lists, sealed fields and dump, all from one snapshot. One pass over the encrypted columns gives both the second
    /// list and the sealed file.
    /// </summary>
    public static async Task<(string Lists, SourceResult Result)> MakeAsync(MoveTask task, TargetKey target, string password, byte[] erasures,
        ITenantData data, IFieldCipher cipher, ISourceFiles files, CancellationToken ct)
    {
        await using var sealedFile = files.CreateSealed();
        using var writer = new SealedWriter(sealedFile, task.Header, target.Pair, target.PublicKey, erasures);
        await using var source = await data.OpenAsync(password, ct);
        var lists = (await ListBuilder.BuildAsync(source, task.Header, task.Encrypted,
            new FieldReading(cipher, MoveNames.Key(task.Header.Tenant), writer.HashKey, writer.AddAsync), ct));
        var dump = "";
        await using (var dumpFile = files.CreateDump())
        {
            await data.DumpAsync(password, source.Snapshot, async (clear, token) => dump = await SealedStream.SealAsync(clear, dumpFile, writer.DumpKey, token), ct);
        }
        using var hash = new KeyedHash(writer.HashKey, "erasures");
        hash.Raw(erasures);
        return (lists.ToText(), new SourceResult(task.Header, lists.Hash, dump, await writer.CompleteAsync(ct), hash.Finish()));
    }
}

/// <summary>What the target found: its own lists, and how they compare with the source's.</summary>
/// <param name="Erasures">The SHA-256 of the file with the source's erasures. Null in a rehearsal, or if the lists are not equal.</param>
public sealed record Arrival(TenantLists Lists, ListComparison Comparison, string? Erasures = null);

/// <summary>
/// Mode <c>in</c>, at the target. In this order: what came is compared with the signed hash; under the lock the sealed
/// file is opened with the key pair, and only then is anything emptied; the dump is loaded, the fields are encrypted
/// again and read back, and the same lists are made. A rehearsal does the same, and empties the database afterwards.
/// The mark <c>loading</c> stays until the acceptance, so the Job can run again; from the acceptance on the pair is
/// gone, and a Job that comes late stops before it empties anything.
/// </summary>
public sealed class InJob(MovePair pair, IFieldCipher cipher, ITenantData data, IArrivalDatabase database, IFieldWriter fields, IArrivalFiles files)
{
    /// <param name="mark">What is loaded: stop or rehearsal, its number, and the signed hash of the source's result.</param>
    public async Task<Arrival> RunAsync(MoveTask task, string password, LoadMark mark, CancellationToken ct)
    {
        if (mark.IsRehearsal != task.Header.IsRehearsal || (task.Header.Stop is { } stop && stop != mark.Number))
        {
            throw new MoveRefusedException("the mark of the load is not of this Job");
        }
        var result = SourceResult.Checked(await files.ResultAsync(ct), mark.ResultHash, task.Header);
        var expected = TenantLists.Checked(await files.ListsAsync(ct), result);
        var tool = await database.ToolAsync(ct);
        if (expected.Tool != tool)
        {
            throw new MoveRefusedException($"the source has pg_dump {expected.Tool}, this hub {tool}: both need the same image");
        }
        await using var dump = await files.OpenDumpAsync(result.DumpSha256, ct);

        await using var held = await database.LockAsync(password, ct);
        await using var given = files.OpenSealed();
        using var file = await SealedReader.OpenAsync(given, result.SealedSha256, task.Header, pair, ct); // needs the pair
        using (var erasures = new KeyedHash(file.HashKey, "erasures"))
        {
            erasures.Raw(file.Erasures);
            _ = erasures.Finish() == result.ErasuresHmac ? Erasures.Count(file.Erasures) : throw new MoveRefusedException("the list of erasures is not the one in the source's result");
        }
        await PrepareAsync(held, mark, ct);
        await database.LoadAsync(password, (to, token) =>
        {
            dump.Position = 0;
            return SealedStream.OpenAsync(dump, to, file.DumpKey, token);
        }, ct);
        await held.CheckHeldAsync(ct);

        var key = MoveNames.Key(task.Header.Tenant);
        await file.WriteBackAsync(cipher, key, fields, task.Encrypted, expected.Fields, ct);
        TenantLists lists;
        await using (var source = await data.OpenAsync(password, ct))
        {
            lists = await ListBuilder.BuildAsync(source, task.Header, task.Encrypted, new FieldReading(cipher, key, file.HashKey), ct);
        }
        var arrival = new Arrival(lists, ListComparison.Of(expected, lists));

        await held.CheckHeldAsync(ct);
        await held.MarkAsync(mark, ct); // again: the tenant's code ran since, and may have changed it
        if (task.Header.IsRehearsal)
        {
            await held.EmptyAsync(ct);
            await CheckEmptyAsync(held, mark, ct);
        }
        else if (arrival.Comparison.Equal)
        {
            // The last act: the only thing that is written out in clear, and only of a load that is right.
            var erasures = SourceErasures.Of(mark.ResultHash, file.HashKey, file.Erasures);
            await files.WriteErasuresAsync(erasures, ct);
            arrival = arrival with { Erasures = erasures.HashOfFile() };
        }
        return arrival;
    }

    /// <summary>Goes on only over a database that is empty and unmarked, or that has the mark of a load which this one may replace.</summary>
    private static async Task PrepareAsync(IArrivalLock held, LoadMark mark, CancellationToken ct)
    {
        var state = await held.StateAsync(ct);
        if (mark.WhyNotOver(state) is { } why)
        {
            throw new MoveRefusedException($"{why}: nothing was emptied");
        }
        await held.MarkAsync(mark, ct);
        if (state.HasObjects)
        {
            await held.EmptyAsync(ct);
        }
        await CheckEmptyAsync(held, mark, ct);
    }

    private static async Task CheckEmptyAsync(IArrivalLock held, LoadMark mark, CancellationToken ct)
    {
        if (await held.StateAsync(ct) != new ArrivalState(HasObjects: false, mark.ToString()))
        {
            throw new PostconditionException("the database is not empty, or has lost the mark of the load");
        }
    }
}

using System.Diagnostics;

namespace TenantProvisioner.Moves;

/// <summary>What a Job of a move works on: its purpose, and the encrypted columns declared at step 1. Both come from
/// this side's own signed tenant file, never from what the other side sent.</summary>
public sealed record MoveTask(ListHeader Header, IReadOnlyCollection<EncryptedColumn> Encrypted);

/// <summary>The target's pair as the source knows it. <paramref name="PublicKeyPem"/> has to be the one in the
/// <c>arrival</c> whose signature this side's service checked: the plaintexts are sealed for whoever has its other half.</summary>
public sealed record TargetKey(string Pair, string PublicKeyPem);

/// <summary>What the source hands over beside the dump: the lists, and the result to sign.</summary>
public sealed record SourceOutput(TenantLists Lists, SourceResult Result);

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

    /// <summary>
    /// For a rehearsal: exports one snapshot, dumps from it, and gives <paramref name="beside"/> a source that reads
    /// the same snapshot. Returns where the dump is.
    /// </summary>
    Task<string> DumpAsync(string password, Func<IListSource, Task> beside, CancellationToken ct);
}

/// <summary>
/// Mode <c>out</c>, at the source, in a stop: closes the login, sees that nothing runs, makes the lists and the sealed
/// fields, and looks again. If one thing is not so it fails and there is no result. The login stays closed: a later Job
/// opens it (<see cref="StopPassword.ReopenAsync"/>).
/// </summary>
public sealed class OutJob(StopPassword password, ITenantPods pods, ITenantData data, IFieldCipher cipher)
{
    public TimeSpan Wait { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(500);

    public async Task<SourceOutput> RunAsync(MoveTask task, TargetKey target, Stream sealedFile, CancellationToken ct)
    {
        var stop = task.Header.Stop ?? throw new MoveRefusedException("mode out needs a stop: a rehearsal has a mode of its own");
        await using var login = await password.CloseAsync(stop, ct); // holds the lock until the end
        await CheckNothingRunsAsync(task, login.Session, ct);
        SourceOutput output;
        await using (var source = await data.OpenAsync(login.Password, ct))
        {
            output = await Sealing.ListAsync(task, source, cipher, target, sealedFile, ct);
        }
        await CheckNothingRunsAsync(task, login.Session, ct);
        await password.CheckOldIsRefusedAsync(ct);
        return output;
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
/// Mode <c>rehearsal</c>, at the source, while the tenant works: dump, lists and sealed fields from one snapshot. It
/// touches neither password nor sessions, and its result carries the mark that no departure takes.
/// </summary>
public sealed class RehearsalJob(ITenantData data, IFieldCipher cipher)
{
    public async Task<(SourceOutput Output, string Dump)> RunAsync(MoveTask task, string password, TargetKey target, Stream sealedFile, CancellationToken ct)
    {
        if (!task.Header.IsRehearsal)
        {
            throw new MoveRefusedException("mode rehearsal makes no lists for a stop");
        }
        SourceOutput? output = null;
        var dump = await data.DumpAsync(password, async source => output = await Sealing.ListAsync(task, source, cipher, target, sealedFile, ct), ct);
        return (output!, dump);
    }
}

/// <summary>What came from the source, and the one value beside it that did not: <paramref name="SignedHash"/>, of the
/// result, out of a record whose signature this side's service checked.</summary>
public sealed record FromSource(string SignedHash, string Result, string Lists, Stream SealedFile);

/// <summary>What the target found: its own lists, and how they compare with the source's.</summary>
public sealed record Arrival(TenantLists Lists, ListComparison Comparison);

/// <summary>
/// Mode <c>in</c>, at the target, on the loaded copy: checks what came against the signed hash, encrypts the fields
/// again, reads them back from the database and makes the same lists. The same steps serve the target's half of a
/// rehearsal, with the key made for the copy; this side's own task decides which. A Job that was killed is run again.
/// </summary>
public sealed class InJob(MovePair pair, IFieldCipher cipher, ITenantData data, IFieldWriter fields)
{
    public async Task<Arrival> RunAsync(MoveTask task, string password, FromSource from, CancellationToken ct)
    {
        var result = SourceResult.Checked(from.Result, from.SignedHash, task.Header);
        var expected = TenantLists.Parse(from.Lists);
        if (expected.Hash != result.ListsSha256 || expected.Header != task.Header)
        {
            throw new MoveRefusedException("the source's lists are not those of its result");
        }
        var key = task.Header.IsRehearsal ? MoveNames.RehearsalKey(task.Header.Tenant) : MoveNames.Key(task.Header.Tenant);
        using var file = await SealedReader.OpenAsync(from.SealedFile, result.SealedSha256, task.Header, pair, ct);
        await file.WriteBackAsync(cipher, key, fields, task.Encrypted, expected.Fields, ct);
        await using var source = await data.OpenAsync(password, ct);
        var lists = await ListBuilder.BuildAsync(source, task.Header, task.Encrypted, new FieldReading(cipher, key, file.HashKey), ct);
        return new Arrival(lists, ListComparison.Of(expected, lists));
    }
}

internal static class Sealing
{
    /// <summary>One pass over the encrypted columns gives both the second list and the sealed file.</summary>
    public static async Task<SourceOutput> ListAsync(MoveTask task, IListSource source, IFieldCipher cipher, TargetKey target, Stream file, CancellationToken ct)
    {
        using var writer = new SealedWriter(file, task.Header, target.Pair, target.PublicKeyPem);
        var lists = await ListBuilder.BuildAsync(source, task.Header, task.Encrypted,
            new FieldReading(cipher, MoveNames.Key(task.Header.Tenant), writer.HashKey, writer.AddAsync), ct);
        return new SourceOutput(lists, new SourceResult(task.Header, lists.Hash, await writer.CompleteAsync(ct)));
    }
}

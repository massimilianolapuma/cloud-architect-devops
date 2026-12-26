using System.Text;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Moves;

/// <summary>
/// The store did not answer, or holds something that cannot be believed. Nobody knows then what is in it, so
/// nothing is done: it is never taken for a store without the record.
/// </summary>
public sealed class RecordStoreException(string message, bool unreachable = false) : Exception(message)
{
    /// <summary>It gave no answer at all. Otherwise it answered, and what it said cannot be taken.</summary>
    public bool Unreachable => unreachable;
}

/// <summary>
/// The hub's own archive of records, outside its cluster (ADR 0017). Names are <c>&lt;id&gt;/&lt;generation&gt;/&lt;kind&gt;</c>
/// and <c>_ids/&lt;number&gt;</c>. A record is added once and stays. Whoever signs one stores it before handing it
/// out, whoever receives one stores it before acting on it, and no hub writes in the store of another.
/// </summary>
public interface IRecordStore
{
    /// <summary>The file under this name as it is now; null when there is none.</summary>
    Task<string?> ReadAsync(string name, CancellationToken ct);

    /// <summary>What names the store as it is now: another one after every record that is added.</summary>
    Task<string> HeadAsync(CancellationToken ct);

    /// <summary>Everything at one head, in one look.</summary>
    Task<RecordFiles> ReadAllAsync(CancellationToken ct);

    /// <summary>Every name, sorted.</summary>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Adds a file. The same file again is no error, so that a step can be repeated. Refuses another file under a
    /// name that is taken, and a <c>refused</c> beside a <c>taken</c> or the other way round, at the moment of the
    /// write and not of an earlier look. When it returns the file is in the store.
    /// </summary>
    Task PutAsync(string name, string file, CancellationToken ct);
}

/// <summary>The store at one moment. <paramref name="Heads"/>: every head that it ever had, this one too.</summary>
public sealed record RecordFiles(string Head, IReadOnlySet<string> Heads, IReadOnlyDictionary<string, string> Files);

/// <summary>What every store refuses, whatever it is made of.</summary>
public static class RecordStoreRules
{
    /// <summary>The answer that excludes this one; null for a name that is no answer.</summary>
    public static string? OppositeOf(string name) => name.Split('/') switch
    {
        [var id, var generation, RecordKinds.Taken] => $"{id}/{generation}/{RecordKinds.Refused}",
        [var id, var generation, RecordKinds.Refused] => $"{id}/{generation}/{RecordKinds.Taken}",
        _ => null,
    };

    /// <summary>True when it is there already; false when it may be written.</summary>
    public static bool IsThere(string name, string file, string? there, bool opposite) =>
        there is not null ? there == file ? true : throw new MoveRefusedException($"the store has another {name}: a record is never changed")
        : opposite ? throw new MoveRefusedException($"the store has {OppositeOf(name)}: one move has one answer")
        : false;
}

/// <summary>
/// The store as a Git repository made with <c>reference/provider-migration/store/init.sh</c>. Its hook refuses a
/// change, a deletion and a forced push, so this class needs no right that could do one. Every read asks the
/// remote first. The records carry their own signatures; the commits are not signed.
/// <para>
/// The store only grows. So the head that this process saw, and the one that the registry keeps (<paramref name="heads"/>), have
/// to be behind the one that is fetched. If one is not, the store came back from an older copy, and it is not read.
/// </para>
/// </summary>
public sealed class GitRecordStore(string hub, string remote, string workDir, IRecordStoreHeads? heads = null) : IRecordStore, IDisposable
{
    private const string Ref = "refs/remotes/origin/main";
    private const int Attempts = 5;
    private readonly GitRemote _remote = GitRemote.Of(remote);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _head;

    /// <summary>Test seam: runs before each push, to make the store move under the writer.</summary>
    internal Func<Task>? BeforePushForTests { get; set; }

    public Task<string?> ReadAsync(string name, CancellationToken ct) => AloneAsync(async () =>
    {
        await FetchAsync(ct);
        return await FileAsync(name, ct);
    }, ct);

    public Task<string> HeadAsync(CancellationToken ct) => AloneAsync(async () =>
    {
        await FetchAsync(ct);
        return _head!;
    }, ct);

    public Task<RecordFiles> ReadAllAsync(CancellationToken ct) => AloneAsync(async () =>
    {
        await FetchAsync(ct);
        var heads = (await OkAsync(ct, "rev-list", Ref)).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        // One checkout and the files on disk, in place of a question to git for each of them.
        await OkAsync(ct, "checkout", "--quiet", "--force", "--detach", Ref);
        await OkAsync(ct, "clean", "--quiet", "-fdx");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in (await OkAsync(ct, "ls-tree", "-r", Ref)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var (mode, name) = (line[..6], line[(line.IndexOf('\t') + 1)..]);
            if (name != "_store")
            {
                files[name] = mode == "100644" ? await File.ReadAllTextAsync(Path.Combine(workDir, name), ct) : throw new RecordStoreException($"{name} in the store is no plain file");
            }
        }
        return new RecordFiles(_head!, heads, files);
    }, ct);

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => AloneAsync<IReadOnlyList<string>>(async () =>
    {
        await FetchAsync(ct);
        return (await OkAsync(ct, "ls-tree", "-r", "--name-only", Ref)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(n => n != "_store").Order(StringComparer.Ordinal).ToList();
    }, ct);

    public Task PutAsync(string name, string file, CancellationToken ct) => AloneAsync(async () =>
    {
        for (var attempt = 1; ; attempt++)
        {
            await FetchAsync(ct);
            if (RecordStoreRules.IsThere(name, file, await FileAsync(name, ct),
                RecordStoreRules.OppositeOf(name) is { } other && await FileAsync(other, ct) is not null))
            {
                return true;
            }
            await OkAsync(ct, "checkout", "--quiet", "--force", "--detach", Ref);
            await OkAsync(ct, "clean", "--quiet", "-fdx");
            var path = Path.Combine(workDir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file, new UTF8Encoding(false), ct);
            await OkAsync(ct, "add", "--", name);
            await OkAsync(ct, "-c", "user.name=tenant-manager", "-c", "user.email=tenant-manager@cad.local", "commit", "--quiet", "--no-gpg-sign", "-m", name);
            if (BeforePushForTests is not null)
            {
                await BeforePushForTests();
            }
            // Built on the head that was looked at, and never forced: whatever came in between is looked at again.
            var push = await GitAsync(ct, "push", "--porcelain", "origin", "HEAD:refs/heads/main");
            if (push.ExitCode == 0)
            {
                return true;
            }
            var said = push.StdOut + push.StdErr;
            var moved = said.Contains("[rejected]", StringComparison.Ordinal) || said.Contains("cannot lock ref", StringComparison.Ordinal)
                || said.Contains("failed to update ref", StringComparison.Ordinal) || said.Contains("incorrect old value", StringComparison.Ordinal);
            if (!moved || attempt == Attempts)
            {
                throw Failed("push", push.StdErr);
            }
        }
    }, ct);

    public void Dispose() => _gate.Dispose();

    private async Task<T> AloneAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new RecordStoreException($"the record store cannot be used: {e.Message}", unreachable: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FetchAsync(CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(workDir, ".git")))
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(workDir))!;
            Directory.CreateDirectory(parent);
            var clone = await GitCli.RunAsync(parent, ["clone", "--quiet", "--no-checkout", _remote.Url, workDir], null, ct, _remote);
            if (clone.ExitCode != 0)
            {
                throw Failed("clone", clone.StdErr, unreachable: true);
            }
        }
        // Read before the store is: another instance may add a record and write the new head down in between.
        var last = heads is null ? null : await heads.LastAsync(ct);
        await OkAsync(ct, "remote", "set-url", "origin", _remote.Url);
        if (await GitAsync(ct, "fetch", "--quiet", "--prune", "origin") is { ExitCode: not 0 } failed)
        {
            throw Failed("fetch", failed.StdErr, unreachable: true);
        }
        // An empty repository, or the one of another hub, would look like a store without the record.
        var store = await GitAsync(ct, "show", $"{Ref}:_store");
        if (store.ExitCode != 0 || store.StdOut != $"tenant-move-store 1\nhub: {hub}\n")
        {
            throw new RecordStoreException($"the repository does not say that it is the record store of {hub}");
        }
        var now = (await OkAsync(ct, "rev-parse", Ref)).Trim();
        foreach (var known in new[] { _head, last }.OfType<string>().Where(k => k != now).Distinct(StringComparer.Ordinal))
        {
            // 1: not behind it. Anything else: this store does not have that commit at all.
            if ((await GitAsync(ct, "merge-base", "--is-ancestor", known, now)).ExitCode != 0)
            {
                throw new RecordStoreException($"the record store of {hub} is at {now} and does not have {known}, which was its head: it came back from an older copy, and records are missing. {MoveWitness.WayOut}. After a restore: stop this instance, start it with Recovery:Enabled, and compare");
            }
        }
        if (heads is not null && last != now)
        {
            await heads.SawAsync(last, now, ct);
        }
        _head = now;
    }

    /// <summary>Asked of the tree first: a file that is not there and a file that cannot be read are two answers.</summary>
    private async Task<string?> FileAsync(string name, CancellationToken ct) =>
        (await OkAsync(ct, "ls-tree", "-r", "--name-only", Ref, "--", name)).Trim() == name ? await OkAsync(ct, "show", $"{Ref}:{name}") : null;

    private Task<GitResult> GitAsync(CancellationToken ct, params string[] args) => GitCli.RunAsync(workDir, args, null, ct, _remote);

    private async Task<string> OkAsync(CancellationToken ct, params string[] args)
    {
        var result = await GitAsync(ct, args);
        return result.ExitCode == 0 ? result.StdOut : throw Failed(args[0], result.StdErr);
    }

    private static RecordStoreException Failed(string what, string stderr, bool unreachable = false) => new($"the record store: git {what} failed: {GitCliWriter.Redact(stderr.Trim())}", unreachable);
}

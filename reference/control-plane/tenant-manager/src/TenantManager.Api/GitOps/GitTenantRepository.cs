using System.Text.RegularExpressions;
using TenantManager.Api.Domain;
using TenantManager.Api.Recovery;

namespace TenantManager.Api.GitOps;

/// <summary>The head of the tenants repository as read, signed or not, and its files under <c>tenants/</c>.</summary>
public sealed record RepositoryHead(string? Sha, bool SignedByService, IReadOnlyDictionary<string, string> Files);

/// <summary>A commit that removed the file of a tenant, and the file as it was. An offboarding says so in its subject.</summary>
public sealed record RemovedFile(string TenantId, string Commit, string Subject, bool Offboard, string File);

/// <summary>Reads the tenants repository for the reconciler; never writes.</summary>
public interface ITenantRepository
{
    Task<RepositoryHead> ReadHeadAsync(CancellationToken ct);

    /// <summary>
    /// The file of a tenant at a commit, the one that Argo CD says it compared; null when the commit
    /// is not in the repository or has no such file. Says nothing about signatures: Argo CD checks
    /// them before it compares.
    /// </summary>
    Task<string?> FileAtAsync(string commit, string tenantId, CancellationToken ct);
}

/// <summary>
/// Reads the remote head with the <c>git</c> command line, in a clone of its own next to the
/// writer's (<c>&lt;WorkDir&gt;-reader</c>), so that reading never disturbs a write. It reads
/// a head that is not signed by the service too, and says so: the reconciler must be able
/// to report what an unverified commit added without acting on it (design D3).
/// </summary>
public sealed partial class GitTenantRepository(GitOpsOptions options) : ITenantRepository
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly GitRemote _remote = GitRemote.Of(options.Remote);

    private string Dir => Path.GetFullPath(options.WorkDir).TrimEnd(Path.DirectorySeparatorChar) + "-reader";

    private string RemoteRef => $"refs/remotes/origin/{options.Branch}";

    public async Task<RepositoryHead> ReadHeadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await FetchAsync(ct);
            if ((await Git(ct, "rev-parse", "--verify", "-q", RemoteRef)).ExitCode != 0)
            {
                return new RepositoryHead(null, true, new Dictionary<string, string>());
            }

            var parts = (await Ok(ct, "log", "-1", "--format=%H|%G?|%GF|%GP", RemoteRef)).Trim().Split('|');
            var signed = parts[1] is "G" or "U" && parts.Skip(2)
                .Any(fpr => string.Equals(fpr, options.SigningKey, StringComparison.OrdinalIgnoreCase));

            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            var paths = (await Ok(ct, "ls-tree", "-r", "--name-only", RemoteRef, "--", "tenants/"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var path in paths)
            {
                files[path] = await Ok(ct, "show", $"{RemoteRef}:{path}");
            }
            return new RepositoryHead(parts[0], signed, files);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> FileAtAsync(string commit, string tenantId, CancellationToken ct)
    {
        // The commit comes from outside: a full SHA and nothing that git could read as an option or a name.
        if (!CommitSha().IsMatch(commit) || !TenantIds.IsValid(tenantId))
        {
            return null;
        }
        await _gate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(Path.Combine(Dir, ".git")) || (await Git(ct, "cat-file", "-e", $"{commit}^{{commit}}")).ExitCode != 0)
            {
                await FetchAsync(ct);
            }
            var file = await Git(ct, "show", $"{commit}:tenants/{tenantId}.yaml");
            return file.ExitCode == 0 ? file.StdOut : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Every removal of a tenant file in the history of a commit, newest first (platform recovery). Says
    /// nothing about signatures: a head signed by the service approves what is below it. A merge, which
    /// the service never makes, is listed once for each parent whose file it leaves out, and is never an offboarding.
    /// </summary>
    public async Task<IReadOnlyList<RemovedFile>> RemovalsAsync(string head, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if ((await Ok(ct, "rev-parse", "--is-shallow-repository")).Trim() != "false")
            {
                throw new RecoveryRefusedException("the tenants repository comes without its whole history: nobody can tell which tenants were offboarded");
            }
            var removals = new List<RemovedFile>();
            var log = await Ok(ct, "log", "-m", "--full-history", "--no-renames", "--diff-filter=D", "--name-only", "--format=%x01%H%x02%s%x02%P", head, "--", "tenants/");
            foreach (var commit in log.Split('\u0001', StringSplitOptions.RemoveEmptyEntries))
            {
                var lines = commit.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var (sha, subject, parents) = lines[0].Split('\u0002') is [var s, .. var words, var p] ? (s, string.Join('\u0002', words), p.Split(' ')) : throw new InvalidOperationException("git log: not in the form asked for");
                foreach (var path in lines.Skip(1))
                {
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (!TenantIds.IsValid(id) || path != $"tenants/{id}.yaml" || removals.Any(r => r.Commit == sha && r.TenantId == id))
                    {
                        continue; // git names a merge once for each parent
                    }
                    foreach (var parent in parents)
                    {
                        if (await Git(ct, "show", $"{parent}:{path}") is { ExitCode: 0 } had)
                        {
                            removals.Add(new RemovedFile(id, sha, subject, parents.Length == 1 && subject == $"tenant({id}): offboard", had.StdOut));
                        }
                    }
                }
            }
            return removals;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FetchAsync(CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(Dir, ".git")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Dir)!);
            var clone = await GitCli.RunAsync(Path.GetDirectoryName(Dir)!, ["clone", "--quiet", "--no-checkout", _remote.Url, Dir], options.GnupgHome, ct, _remote);
            if (clone.ExitCode != 0)
            {
                throw new InvalidOperationException($"git clone failed: {GitCliWriter.Redact(clone.StdErr)}");
            }
        }
        // Also for a clone from before the credential was kept out of the address.
        await Ok(ct, "remote", "set-url", "origin", _remote.Url);
        await Ok(ct, "fetch", "--quiet", "--prune", "origin");
    }

    [GeneratedRegex("^[0-9a-f]{40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitSha();

    private Task<GitResult> Git(CancellationToken ct, params string[] args) => GitCli.RunAsync(Dir, args, options.GnupgHome, ct, _remote);

    private async Task<string> Ok(CancellationToken ct, params string[] args)
    {
        var result = await Git(ct, args);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {args[0]} failed: {GitCliWriter.Redact(result.StdErr.Trim())}");
        }
        return result.StdOut;
    }
}

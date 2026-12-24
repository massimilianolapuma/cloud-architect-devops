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

    /// <summary>The commits below a head, newest first.</summary>
    Task<IReadOnlyList<CommitLine>> HistoryAsync(string head, CancellationToken ct);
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

    public async Task<IReadOnlyList<CommitLine>> HistoryAsync(string head, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return CommitLine.Parse(await Ok(ct, "log", "--topo-order", CommitLine.Format, head));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Every removal of a tenant file in the history of a commit, newest first (platform recovery). Says
    /// nothing about signatures: a head signed by the service approves what is below it. A merge is looked at
    /// against each parent: a file that one of them had and the merge does not is a removal of the merge itself,
    /// unless a removal of that generation, or of a later one, came in with the other parents.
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
            // --full-history: git leaves out a side of a merge whose files are the same as the result's.
            var commits = Lines(await Ok(ct, "log", "--topo-order", "--full-history", "--format=%H%x1f%P%x1f%s", head)).Select(l => l.Split('\u001f', 3)).ToList();
            var removals = new List<RemovedFile>();
            var log = await Ok(ct, "log", "--full-history", "--no-merges", "--no-renames", "--diff-filter=D", "--name-only", "--format=%x01%H%x02%s", head, "--", "tenants/");
            foreach (var commit in log.Split('\u0001', StringSplitOptions.RemoveEmptyEntries))
            {
                var lines = Lines(commit);
                var (sha, subject) = (lines[0].Split('\u0002')[0], lines[0].Split('\u0002')[1]);
                foreach (var path in lines.Skip(1))
                {
                    await AddAsync(sha, subject, path, $"{sha}^");
                }
            }
            foreach (var merge in Enumerable.Reverse(commits).Where(c => c[1].Contains(' '))) // the oldest first: it may explain a later one
            {
                foreach (var parent in merge[1].Split(' '))
                {
                    HashSet<string>? cameIn = null;
                    foreach (var path in Lines(await Ok(ct, "diff-tree", "-r", "--no-renames", "--diff-filter=D", "--name-only", parent, merge[0], "--", "tenants/")))
                    {
                        cameIn ??= Lines(await Ok(ct, "rev-list", $"{parent}..{merge[0]}")).ToHashSet(StringComparer.Ordinal);
                        var generation = GenerationOf(await Ok(ct, "show", $"{parent}:{path}"));
                        if (generation is null || !removals.Any(r => $"tenants/{r.TenantId}.yaml" == path && cameIn.Contains(r.Commit) && GenerationOf(r.File) >= generation))
                        {
                            await AddAsync(merge[0], merge[2], path, parent);
                        }
                    }
                }
            }
            var order = commits.Select((c, i) => (Sha: c[0], i)).ToDictionary(c => c.Sha, c => c.i, StringComparer.Ordinal);
            return removals.OrderBy(r => order[r.Commit]).ToList();

            async Task AddAsync(string sha, string subject, string path, string had)
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (TenantIds.IsValid(id) && path == $"tenants/{id}.yaml")
                {
                    removals.Add(new RemovedFile(id, sha, subject, subject == $"tenant({id}): offboard", await Ok(ct, "show", $"{had}:{path}")));
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static int? GenerationOf(string file) => Generation().Match(file) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var g) ? g : null;

    [GeneratedRegex("^generation: ([0-9]+)$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Generation();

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

namespace TenantManager.Api.GitOps;

/// <summary>The head of the tenants repository as read, signed or not, and its files under <c>tenants/</c>.</summary>
public sealed record RepositoryHead(string? Sha, bool SignedByService, IReadOnlyDictionary<string, string> Files);

/// <summary>Reads the tenants repository for the reconciler; never writes.</summary>
public interface ITenantRepository
{
    Task<RepositoryHead> ReadHeadAsync(CancellationToken ct);
}

/// <summary>
/// Reads the remote head with the <c>git</c> command line, in a clone of its own next to the
/// writer's (<c>&lt;WorkDir&gt;-reader</c>), so that reading never disturbs a write. It reads
/// a head that is not signed by the service too, and says so: the reconciler must be able
/// to report what an unverified commit added without acting on it (design D3).
/// </summary>
public sealed class GitTenantRepository(GitOpsOptions options) : ITenantRepository
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string Dir => Path.GetFullPath(options.WorkDir).TrimEnd(Path.DirectorySeparatorChar) + "-reader";

    private string RemoteRef => $"refs/remotes/origin/{options.Branch}";

    public async Task<RepositoryHead> ReadHeadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(Path.Combine(Dir, ".git")))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Dir)!);
                var clone = await GitCli.RunAsync(Path.GetDirectoryName(Dir)!, ["clone", "--quiet", "--no-checkout", options.Remote, Dir], options.GnupgHome, ct);
                if (clone.ExitCode != 0)
                {
                    throw new InvalidOperationException($"git clone failed: {GitCliWriter.Redact(clone.StdErr)}");
                }
            }
            await Ok(ct, "fetch", "--quiet", "--prune", "origin");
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

    private Task<GitResult> Git(CancellationToken ct, params string[] args) => GitCli.RunAsync(Dir, args, options.GnupgHome, ct);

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

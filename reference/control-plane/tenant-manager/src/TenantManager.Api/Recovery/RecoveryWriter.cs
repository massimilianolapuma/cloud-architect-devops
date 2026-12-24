using TenantManager.Api.GitOps;

namespace TenantManager.Api.Recovery;

/// <summary>
/// Writes the files of a signed list on the commit that the people saw, and on no other (platform recovery,
/// step 12): one signed commit for each file, all in one push that the server takes only while its head is
/// that commit. It is not <see cref="GitCliWriter"/>, which answers a rejected push by writing again on the
/// new head: here a head that moved, forward or back, leads back to the comparison.
/// </summary>
public sealed class RecoveryWriter(GitOpsOptions options)
{
    private readonly GitRemote _remote = GitRemote.Of(options.Remote);

    private string Dir => Path.GetFullPath(options.WorkDir).TrimEnd(Path.DirectorySeparatorChar) + "-recovery";

    public async Task WriteAsync(string? expectedHead, IReadOnlyList<FileChange> changes, string trailer, Func<string, string, CancellationToken, Task> record, Func<Task> beforePush, CancellationToken ct)
    {
        if (changes.Count == 0)
        {
            return;
        }
        // A clone of its own, new every time: nothing of an earlier try is left in it.
        if (Directory.Exists(Dir))
        {
            Directory.Delete(Dir, recursive: true);
        }
        Directory.CreateDirectory(Dir);
        await Ok(ct, "init", "--quiet", $"--initial-branch={options.Branch}", ".");
        await Ok(ct, "remote", "add", "origin", _remote.Url);
        await Ok(ct, "fetch", "--quiet", "origin");
        var head = await Git(ct, "rev-parse", "--verify", "-q", $"refs/remotes/origin/{options.Branch}");
        if ((head.ExitCode == 0 ? head.StdOut.Trim() : null) != expectedHead)
        {
            throw Moved();
        }
        if (expectedHead is not null)
        {
            await Ok(ct, "reset", "--quiet", "--hard", expectedHead);
        }

        var made = new List<(string TenantId, string Sha)>();
        foreach (var change in changes)
        {
            var full = Path.Combine(Dir, change.Path);
            if (change.Content is null)
            {
                await Ok(ct, "rm", "--quiet", "--", change.Path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, change.Content, ct);
                await Ok(ct, "add", "--", change.Path);
            }
            await Ok(ct, "-c", $"user.name={options.AuthorName}", "-c", $"user.email={options.AuthorEmail}", "commit", "--quiet", $"-S{options.SigningKey}",
                "-m", GitCliWriter.Message(change.TenantId, change.Content, change.Before), "-m", trailer);
            made.Add((change.TenantId, (await Git(ct, "rev-parse", "HEAD")).StdOut.Trim()));
        }

        // Before they leave, as the normal writer does: a run that dies after the push must not leave strangers.
        foreach (var (tenantId, sha) in made)
        {
            await record(tenantId, sha, ct);
        }
        await beforePush();
        var branch = $"refs/heads/{options.Branch}";
        // The lease names the commit on the list. Without it a head that went back would accept this push.
        var push = await Git(ct, "push", "--porcelain", $"--force-with-lease={branch}:{expectedHead}", "origin", $"HEAD:{branch}");
        if (push.ExitCode != 0)
        {
            throw (push.StdOut + push.StdErr).Contains("rejected]", StringComparison.Ordinal) ? Moved()
                : new InvalidOperationException($"git push failed: {GitCliWriter.Redact(push.StdErr.Trim())}");
        }
    }

    private static RecoveryRefusedException Moved() =>
        new("the head of the tenants repository is not the commit on the signed list, and no file was written: back to the comparison (step 11), no second try");

    private Task<GitResult> Git(CancellationToken ct, params string[] args) => GitCli.RunAsync(Dir, args, options.GnupgHome, ct, _remote);

    private async Task Ok(CancellationToken ct, params string[] args)
    {
        var result = await Git(ct, args);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {args.First(a => !a.StartsWith('-') && !a.Contains('='))} failed: {GitCliWriter.Redact(result.StdErr.Trim())}");
        }
    }
}

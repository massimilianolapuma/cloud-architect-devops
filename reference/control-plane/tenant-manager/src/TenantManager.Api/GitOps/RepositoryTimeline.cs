namespace TenantManager.Api.GitOps;

/// <summary>One commit of the tenants repository, as its log shows it.</summary>
public sealed record CommitLine(string Sha, string Author, string At, string Subject)
{
    public const string Format = "--format=%H%x1f%an%x1f%cI%x1f%s";

    public static IReadOnlyList<CommitLine> Parse(string log) => log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Split('\u001f', 4)).Select(p => new CommitLine(p[0], p[1], p[2], p[3])).ToList();
}

/// <summary>The commits that this registry knows: those that an instance on it was about to push, and those in its events.</summary>
public interface ICommitLog
{
    Task<bool> KnowsAsync(string sha, CancellationToken ct);

    /// <summary>A commit of its events was in the repository, and since then nobody accepted an empty one.</summary>
    Task<bool> KnowsAnyAsync(CancellationToken ct);

    Task RecordAsync(IReadOnlyList<string> shas, CancellationToken ct);
}

/// <summary>The registry is older than the repository, or the repository was lost: nothing is written.</summary>
public sealed class OtherTimelineException(string message) : Exception(message);

/// <summary>
/// Whether this registry and the tenants repository are of one history. An instance records every commit in its
/// registry before it pushes it, so a commit that the service made and that the registry does not know was made
/// after the backup that the registry was restored from. Then an instance in normal mode would write what the
/// older rows say over what was decided since, a suspension among it: it writes nothing, and says why, until a
/// comparison has made the two agree (platform recovery).
/// <para>
/// A crash between the push and its event is no such case, because the commit was recorded first; nor are two
/// instances on one registry. A commit by hand with the service's key does not have the service's author and
/// form: the reconciler repairs what it did, as before.
/// </para>
/// <para>
/// It cannot see what left no commit: a registry that is older only by requests that were never pushed, by a
/// confirmation, a withdrawal or a recorded restore. Nor does it stop a registry that is newer than the
/// repository: that is the normal direction, and what the reconciler is for.
/// </para>
/// </summary>
public sealed class RepositoryTimeline(ICommitLog log, GitOpsOptions options)
{
    /// <summary>Recorded like a commit when a recovery ends with a repository that is rightly empty.</summary>
    public const string EmptyAccepted = "empty repository accepted";

    private volatile string? _blocked;
    private volatile bool _checked;

    /// <summary>Why nothing is written, as found last; null when nothing is in the way.</summary>
    public string? Blocked => _blocked;

    /// <summary>The two were compared at least once since the start.</summary>
    public bool Checked => _checked;

    /// <summary>Compares the head as just read; <paramref name="history"/>, newest first, is asked for only when the registry does not know it.</summary>
    public async Task<string?> CheckAsync(string? head, Func<CancellationToken, Task<IReadOnlyList<CommitLine>>> history, CancellationToken ct)
    {
        _blocked = head is null
            ? await log.KnowsAnyAsync(ct) ? "the tenants repository is empty, and this registry knows commits of it: the repository was lost. " + WhatToDo : null
            : await log.KnowsAsync(head, ct) ? null : await UnknownAsync(await history(ct), ct);
        _checked = true;
        return _blocked;
    }

    public Task RecordAsync(string sha, CancellationToken ct) => log.RecordAsync([sha], ct);

    private const string WhatToDo = "Nothing is written. Stop this instance, start it with Recovery:Enabled, and compare (platform recovery, steps 8 to 12)";

    private async Task<string?> UnknownAsync(IReadOnlyList<CommitLine> newestFirst, CancellationToken ct)
    {
        foreach (var commit in newestFirst)
        {
            if (await log.KnowsAsync(commit.Sha, ct))
            {
                return null; // from here down it is this registry's history
            }
            if (commit.Author == options.AuthorName && commit.Subject.StartsWith("tenant(", StringComparison.Ordinal))
            {
                return $"commit {commit.Sha} of {commit.At}, \"{commit.Subject}\", was made by the service, and this registry does not know it: the registry is older than the tenants repository. {WhatToDo}";
            }
        }
        return null;
    }
}

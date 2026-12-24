namespace TenantManager.Api.GitOps;

/// <summary>One commit of the tenants repository, as its log shows it.</summary>
public sealed record CommitLine(string Sha, IReadOnlyList<string> Parents, string Author, string At, string Subject)
{
    public const string Format = "--format=%H%x1f%P%x1f%an%x1f%cI%x1f%s";

    public static IReadOnlyList<CommitLine> Parse(string log) => log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Split('\u001f', 5))
        .Select(p => new CommitLine(p[0], p[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), p[2], p[3], p[4])).ToList();
}

/// <summary>
/// What the registry itself says of the commits made from it. There is no table for it alone: a commit is
/// written into the row of its tenant and into its events, in one step and before the push, so whatever an
/// older dump replaces of the two, and whatever it leaves, shows.
/// </summary>
public interface ICommitLog
{
    /// <summary>The tenants whose row and events do not name the same last commit: only a part of the registry was restored.</summary>
    Task<IReadOnlyList<string>> DisagreeingAsync(CancellationToken ct);

    /// <summary>Those of these commits that the registry knows.</summary>
    Task<IReadOnlySet<string>> KnownAsync(IReadOnlyList<string> shas, CancellationToken ct);

    /// <summary>A commit of its events was in the repository, and since then nobody accepted an empty one.</summary>
    Task<bool> KnowsAnyAsync(CancellationToken ct);

    /// <summary>Before the push of a commit for a tenant. Refused for a tenant without a row.</summary>
    Task RecordAsync(string tenantId, string sha, CancellationToken ct);
}

/// <summary>The registry is older than the repository, or the repository was lost: nothing is written.</summary>
public sealed class OtherTimelineException(string message) : Exception(message);

/// <summary>
/// Whether this registry may write into the tenants repository: only while it can show that it is not older. An
/// instance in normal mode on a restored registry would write what the older rows say over what was decided
/// since, a suspension among it. The rule has two halves, and nothing is written unless both hold:
/// <list type="number">
/// <item>the registry is whole: of every tenant, the row and the events name the same last commit;</item>
/// <item>the registry knows every commit in the repository that the service made, except those below one that
/// it knows.</item>
/// </list>
/// Everything else that is in doubt counts as "no": before the first comparison, after one that failed, after a
/// head that the service did not sign, and after the lock of the writers was lost (<see cref="WriterGate"/>).
/// <para>
/// It cannot see what left no commit: a registry that is older only by requests that were never pushed, by a
/// confirmation, a withdrawal or a recorded restore. Nor a repository that is as old as the registry: then
/// only the cluster knows more, and the comparison of the platform recovery is what asks it.
/// </para>
/// </summary>
public sealed class RepositoryTimeline(ICommitLog log, GitOpsOptions options)
{
    /// <summary>Recorded like a commit when a recovery ends with a repository that is rightly empty.</summary>
    public const string EmptyAccepted = "empty repository accepted";

    private const string WhatToDo = "Nothing is written. Stop this instance, start it with Recovery:Enabled, and compare (platform recovery, steps 8 to 12)";

    private readonly Lock _lock = new();
    private string? _whyNot = "the registry was not compared with the tenants repository yet since the start";
    private int _doubts;

    /// <summary>Why nothing is written now; null when the last comparison found nothing in the way.</summary>
    public string? WhyNot
    {
        get { lock (_lock) { return _whyNot; } }
    }

    /// <summary>What was found before counts no more, also a comparison that is under way: the next one decides.</summary>
    public void Doubt(string why)
    {
        lock (_lock)
        {
            _doubts++;
            _whyNot = why;
        }
    }

    /// <summary>The head, read now. One that cannot be read, or that the service did not sign, ends what was found before.</summary>
    public async Task<RepositoryHead> ReadHeadAsync(ITenantRepository repository, CancellationToken ct)
    {
        var head = await OrDoubt(() => repository.ReadHeadAsync(ct));
        if (!head.SignedByService)
        {
            Doubt($"head {head.Sha} is not signed by the service key");
        }
        return head;
    }

    /// <summary>For a step that cannot be taken back: reads and compares now. Null when it may be taken.</summary>
    public async Task<string?> ProveNowAsync(ITenantRepository repository, CancellationToken ct)
    {
        var head = await ReadHeadAsync(repository, ct);
        return head.SignedByService ? await CheckAsync(head.Sha, c => repository.HistoryAsync(head.Sha!, c), ct) : WhyNot;
    }

    /// <summary>Compares a head that was just read and that the service signed. <paramref name="history"/>, children before their parents, is asked for only when the registry does not know the head.</summary>
    public async Task<string?> CheckAsync(string? head, Func<CancellationToken, Task<IReadOnlyList<CommitLine>>> history, CancellationToken ct)
    {
        int doubts;
        lock (_lock)
        {
            doubts = _doubts;
        }
        var why = await OrDoubt(() => CompareAsync(head, history, ct));
        lock (_lock)
        {
            if (doubts == _doubts || why is not null)
            {
                _whyNot = why;
            }
            return _whyNot;
        }
    }

    public Task RecordAsync(string tenantId, string sha, CancellationToken ct) => log.RecordAsync(tenantId, sha, ct);

    private async Task<T> OrDoubt<T>(Func<Task<T>> step)
    {
        try
        {
            return await step();
        }
        catch
        {
            Doubt("the last comparison of the registry with the tenants repository failed");
            throw;
        }
    }

    private async Task<string?> CompareAsync(string? head, Func<CancellationToken, Task<IReadOnlyList<CommitLine>>> history, CancellationToken ct)
    {
        if (await log.DisagreeingAsync(ct) is { Count: > 0 } torn)
        {
            return $"the rows and the events of {string.Join(", ", torn.Take(5))}{(torn.Count > 5 ? $" and {torn.Count - 5} more" : "")} do not name the same last commit: only a part of the registry was restored. {WhatToDo}";
        }
        if (head is null)
        {
            return await log.KnowsAnyAsync(ct) ? $"the tenants repository is empty, and this registry knows commits of it: the repository was lost. {WhatToDo}" : null;
        }
        if ((await log.KnownAsync([head], ct)).Count > 0)
        {
            return null; // the service built it on a head that it had compared
        }
        var commits = await history(ct);
        var known = await log.KnownAsync(commits.Select(c => c.Sha).ToList(), ct);
        var below = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits)
        {
            // Of a merge each side counts for itself: only what is below a known commit is this registry's history.
            if (known.Contains(commit.Sha) || below.Contains(commit.Sha))
            {
                below.UnionWith(commit.Parents);
            }
            else if (commit.Author == options.AuthorName || commit.Subject.StartsWith("tenant(", StringComparison.Ordinal))
            {
                return $"commit {commit.Sha} of {commit.At}, \"{commit.Subject}\", was made by the service, and this registry does not know it: the registry is older than the tenants repository. {WhatToDo}";
            }
        }
        return null;
    }
}

using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Api.GitOps;

/// <summary>
/// The heads of the tenants repository that this registry recorded itself. The service writes only on one of
/// them: it is the one ordinary writer, so any other head means that the registry is older than the repository,
/// that the repository was replaced, or that somebody else wrote. Which of the three, only a person can say.
/// </summary>
public interface IRepositoryHeads
{
    /// <summary>Why nothing may be written, pushed or purged on this head, as just read; null when it is recorded.</summary>
    Task<string?> WhyNotAsync(string? head, CancellationToken ct);

    /// <summary>The same for one tenant: it may be in doubt while the others go on.</summary>
    Task<string?> WhyNotAsync(string? head, string tenant, CancellationToken ct) => WhyNotAsync(head, ct);

    /// <summary>
    /// Why the head itself is not one that the registry recorded. What only closes is written on it all the same, and is not recorded:
    /// the head stays a foreign one until a comparison or two people say what it is.
    /// </summary>
    Task<string?> WhyForeignAsync(string? head, CancellationToken ct) => WhyNotAsync(head, ct);

    /// <summary>
    /// Before the push of a commit made on this head: from now on that commit is recorded too, whether its push
    /// arrives or not. False: the head is not a recorded one, and nothing may be pushed.
    /// </summary>
    Task<bool> AboutToPushAsync(string? head, string commit, CancellationToken ct);

    /// <summary>One person names the head that they looked at; the second one, another subject, makes it a recorded one: true.</summary>
    Task<bool> ConfirmAsync(string head, Audit audit, CancellationToken ct);
}

/// <summary>The head is not one that the registry recorded: nothing is written.</summary>
public sealed class UnknownHeadException(string message) : Exception(message);

/// <summary>
/// The one row of <c>repository_head</c>: the head that the service last wrote on, null for an empty
/// repository, and the commits that it was about to push on it. One of them may have arrived without anybody
/// here seeing it: a crash, a time-out, or another instance.
/// </summary>
public sealed record RecordedHead(string? Last, IReadOnlyList<string> Pending)
{
    /// <summary>The whole rule. <paramref name="row"/> null: there is none, or it came with another dump than the tenants.</summary>
    public static string? WhyNot(RecordedHead? row, bool everCommitted, string? head)
    {
        if (row is null ? head is null && !everCommitted : head == row.Last || (head is not null && row.Pending.Contains(head)))
        {
            return null;
        }
        return $"the head of the tenants repository, {head ?? "none: it is empty"}, is not the one that this registry recorded, {(row is null ? "none" : row.Last ?? "an empty repository")}. "
            + "Nothing is written, and no sync or purge is started. After a restore: stop this instance, start it with Recovery:Enabled, and compare. "
            + "If the registry was not restored, two offboarders look at that head and confirm it: POST /repository-head/confirmation";
    }
}

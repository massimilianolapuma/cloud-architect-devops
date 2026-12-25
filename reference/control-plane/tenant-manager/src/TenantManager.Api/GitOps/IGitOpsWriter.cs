namespace TenantManager.Api.GitOps;

/// <summary>The tenant's lifecycle as written in <c>tenants/&lt;id&gt;.yaml</c>.</summary>
public enum Lifecycle
{
    Active,
    Suspended,
    Purge,
}

public static class LifecycleNames
{
    /// <summary>The value of <c>lifecycle</c> in the tenant file and in the Jobs' labels.</summary>
    public static string Of(Lifecycle lifecycle) => lifecycle switch
    {
        Lifecycle.Active => "active",
        Lifecycle.Suspended => "suspended",
        Lifecycle.Purge => "purge",
        _ => throw new ArgumentOutOfRangeException(nameof(lifecycle)),
    };
}

/// <summary>
/// The content of <c>tenants/&lt;id&gt;.yaml</c> and nothing else (plan Task 9).
/// <paramref name="Move"/> is set during a tier change, and in the four states of a move between hubs. Of
/// these, <paramref name="Stop"/> goes with <c>departing</c> and <c>departed</c>, and <paramref name="Chart"/>,
/// the digest of the only product chart that may follow, with <c>prepared</c> and <c>arriving</c>.
/// <paramref name="Files"/>: what the Job of an arrival may open. <paramref name="RehearsalRun"/>: at the source, the
/// rehearsal that runs while the tenant works.
/// </summary>
public sealed record TenantSpec(
    string Id,
    string Env,
    int Generation,
    string Tier,
    string Class,
    string Cluster,
    string Ring,
    Lifecycle Lifecycle,
    string? Move = null,
    int? Stop = null,
    string? Chart = null,
    SourceFiles? Files = null,
    int? RehearsalRun = null);

/// <summary>
/// The files of the source that signed records name, by the hash of the result that made them: those of the highest
/// stop, those of the last rehearsal, or both. Each hash goes with its number.
/// </summary>
public sealed record SourceFiles(int SourceGeneration, string? Copied, int? Stop, string? Rehearsal, int? RehearsalRun)
{
    public bool IsWhole => SourceGeneration > 0 && (Copied is not null || Rehearsal is not null) && Pair(Copied, Stop) && Pair(Rehearsal, RehearsalRun);

    private static bool Pair(string? hash, int? number) => hash is null ? number is null : Moves.MoveText.IsHash(hash) && number > 0;
}

/// <summary>
/// Proof that the purge of a tenant was verified: the id of the verification
/// event in <c>tenant_events</c>. <see cref="IGitOpsWriter.RemoveTenantAsync"/>
/// cannot be called without one, and the writer refuses when the event does not
/// exist.
/// </summary>
public sealed record PurgeVerified(long EventId);

/// <summary>
/// Runs a push while the row that the file was made from is still the one that was read, and keeps it so
/// until the push has ended. False, and nothing pushed, when the row is another one by now.
/// </summary>
public delegate Task<bool> PushGuard(Func<CancellationToken, Task> push, CancellationToken ct);

/// <summary>The row changed before its file was pushed: read it again and decide again.</summary>
public sealed class RowChangedException(string message) : Exception(message);

/// <summary>
/// Writes the desired state of one tenant to the GitOps repository and returns
/// the commit SHA. Suspension and purge are commits of
/// <see cref="WriteTenantAsync"/> with <see cref="TenantSpec.Lifecycle"/> set;
/// removal of the file comes last, after the purge is verified. Implemented in
/// plan Task 9; called only by the outbox worker, never inside a request.
/// </summary>
public interface IGitOpsWriter
{
    Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct, PushGuard? guard = null);

    Task<string> RemoveTenantAsync(string id, PurgeVerified proof, CancellationToken ct);

    /// <summary>The reconciler's repair of a missing or differing file; null when nothing was written.</summary>
    Task<string?> RestoreTenantAsync(TenantSpec spec, CancellationToken ct, PushGuard? guard = null);
}

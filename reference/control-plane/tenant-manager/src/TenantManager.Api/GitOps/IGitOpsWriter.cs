using TenantManager.Api.Domain;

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
/// The content of <c>tenants/&lt;id&gt;.yaml</c> and nothing else (plan Task 9; the format is in
/// reference/gitops/tenants/README.md, with an example for each state of a move).
/// <paramref name="Move"/> is set during a tier change, and in the states of a move between hubs (ADR 0018).
/// <paramref name="OfHubs"/>: what such a move, or one that has ended, has to say besides.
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
    HubFields? OfHubs = null)
{
    /// <summary>The product chart renders no Pod and no Job; only of an active tenant. The tenant chart takes no notice.</summary>
    public bool ProductWaits { get; init; }

    /// <summary>The logins of the tenant's releases (ADR 0014); null for no list. In every state, also of a tenant that is closed.</summary>
    public LoginList? Logins { get; init; }

    /// <summary>Those that still exist and leave; null where none does.</summary>
    public LoginList? LoginsLeave { get; init; }

    /// <summary>Of which request the lists are (<see cref="LoginsRequests"/>); null without a list, and for one from before this field.</summary>
    public string? LoginsRequest { get; init; }
}

/// <summary>The fields of a move between hubs, in the order of the file.</summary>
/// <param name="Stop">The number of the last stop of this generation. It stays after a call-off.</param>
/// <param name="Arrival">At the source, in a stop and in a rehearsal: from the signed <c>arrival</c>.</param>
/// <param name="ArrivalChart">At the target, from the arrival on and for the life of the generation.</param>
/// <param name="Copied">At the target: the files of the stop that the Job may open. It stays like the chart: the acceptance names the load that it accepts.</param>
/// <param name="Accepting">Until the Job of the acceptance has succeeded: it needs the files. In the file it comes after <c>copied</c>.</param>
/// <param name="OldCopy">Of a return that was only prepared, or of a refused arrival: a database of this id is here still, and the chart renders its removal and nothing else. <c>stop</c> is then the last one here.</param>
/// <param name="Rehearsal">At the source a number only; at the target the files of the rehearsal.</param>
/// <param name="EncryptedColumns">Wherever a Job works on them.</param>
public sealed record HubFields(int? Stop = null, ArrivalKey? Arrival = null, string? ArrivalChart = null, SourceFiles? Copied = null, SourceFiles? Rehearsal = null, string? EncryptedColumns = null, bool Accepting = false, bool OldCopy = false);

public sealed record ArrivalKey(int Generation, string PublicKey);

/// <summary>The files of one stop or one rehearsal of the source: the hash of the result that made them, and for which generation there.</summary>
public sealed record SourceFiles(string? Result, int? Generation, int Stop);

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

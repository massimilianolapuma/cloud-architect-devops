namespace TenantManager.Api.Moves;

public static class MoveJobModes
{
    /// <summary>At the source: sees that all is closed, then makes the lists and the dump.</summary>
    public const string Out = "out";

    /// <summary>At the target: encrypts the fields again and makes the same lists.</summary>
    public const string In = "in";

    /// <summary>Lists of a snapshot, while the tenant works. They never serve a departure or an acceptance.</summary>
    public const string Rehearsal = "rehearsal";
}

/// <summary>
/// What the Job of a move said, in the termination message of its Pod. Every value may be missing, and a
/// missing one is no answer: <see cref="Domain.TenantRules"/> refuses it.
/// </summary>
public sealed record MoveJobResult(int? Pods, int? Sessions, bool? LoginsClosed, bool? FieldsOpen, string? DataList, string? KeysList);

/// <summary>A Job of a move, from its labels: which tenant, generation, mode and number of the stop it was rendered for.</summary>
public sealed record MoveJob(string Name, string? Tenant, int? Generation, string? Mode, int? Stop, bool Succeeded, MoveJobResult? Result);

/// <summary>
/// What the service learns of the cluster during a move. Every answer is read when it is asked for. A thing
/// that cannot be read is an exception or null, never "not there".
/// </summary>
public interface IMoveCluster
{
    Task<IReadOnlyList<MoveJob>> JobsAsync(string tenantId, CancellationToken ct);

    /// <summary>The digest of the product chart that the tenant's last sync applied; null when nobody can tell.</summary>
    Task<string?> BuildAsync(string tenantId, CancellationToken ct);

    /// <summary>Whether the copy that an arrival loaded is gone: true, false, or null when nobody can tell.</summary>
    Task<bool?> CopyDeletedAsync(string tenantId, int generation, CancellationToken ct);
}

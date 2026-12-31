using TenantManager.Api.Domain;

namespace TenantManager.Api.Moves;

public static class MoveJobModes
{
    /// <summary>At the target, of a prepared arrival: makes the key pair of this move, and says its public half.</summary>
    public const string Pair = "pair";

    /// <summary>At the source: sees that all is closed, then makes lists, dump and sealed fields. If something is open it fails, and there is no result.</summary>
    public const string Out = "out";

    /// <summary>At the target: opens the files that the signed hash names, encrypts the fields again and makes the same lists.</summary>
    public const string In = "in";

    /// <summary>At the target: sees that every erasure of the source, out of the files that the signed hash names, is on this hub's list.</summary>
    public const string Erasures = "erasures";

    /// <summary>The same as <see cref="Out"/> of one snapshot, while the tenant works. It never serves a departure or an acceptance.</summary>
    public const string Rehearsal = "rehearsal";

    /// <summary>The target's half of a rehearsal. It is only shown.</summary>
    public const string RehearsalIn = "rehearsal-in";

    /// <summary>At the target, after the acceptance: the provisioning Job that deletes the pair and takes the mark of the load away. If it refuses, the product does not start.</summary>
    public const string Accepted = "accepted";

    /// <summary>At the target, of a refused arrival: the provisioning Job that deletes the key pair and sees it gone.</summary>
    public const string EndMove = "end-move";

    /// <summary>The provisioning Job of a purge that leaves this hub's key of the tenant: it removes a copy, and sees database and credential gone.</summary>
    public const string RemoveCopy = "deprovision-keep-key";
}

/// <summary>
/// What the Job of a move said, in the termination message of its Pod. Each value belongs to some modes only and may
/// be missing. A missing one is no answer: <see cref="Domain.TenantRules"/> refuses it.
/// </summary>
/// <param name="Line">Out and rehearsal: the result line, as it is.</param>
/// <param name="Source">In and erasures: the hash of the source's result line whose files it opened.</param>
/// <param name="Lists">In: the hash of the lists that it made of the loaded data.</param>
/// <param name="FieldsOpen">In: whether every encrypted field, read back, opened with this hub's key.</param>
/// <param name="Erasures">In and erasures: the hash of the file with the source's erasures, which the one wrote and the other compared.</param>
/// <param name="ErasuresAdded">Erasures: whether every entry of the source's list of erasures, which came in the sealed file, is on this hub's list.</param>
/// <param name="PublicKey">Pair: the public half, base64 of its SubjectPublicKeyInfo.</param>
/// <param name="Refused">Of a run that failed, in every mode: the reason. Then nothing else that stands there counts.</param>
public sealed record MoveJobResult(string? Line = null, string? Source = null, string? Lists = null, bool? FieldsOpen = null, string? Erasures = null, bool? ErasuresAdded = null, string? PublicKey = null, string? Refused = null);

/// <summary>A Job of a move, from its labels. <paramref name="Number"/>: of the stop, or of the rehearsal, at the source.</summary>
public sealed record MoveJob(string Name, string? Tenant, int? Generation, string? Mode, int? Number, bool Succeeded, MoveJobResult? Result)
{
    /// <summary>It has succeeded, and says nothing against it.</summary>
    public bool Counts => Succeeded && Result?.Refused is null;
}

/// <summary>
/// What the service learns of the cluster during a move. Every answer is read when it is asked for. A thing
/// that cannot be read is an exception or null, never "not there".
/// </summary>
public interface IMoveCluster
{
    Task<IReadOnlyList<MoveJob>> JobsAsync(string tenantId, CancellationToken ct);

    /// <summary>The digest of the product chart that the tenant's last sync applied; null when nobody can tell.</summary>
    Task<string?> BuildAsync(string tenantId, CancellationToken ct);

    /// <summary>
    /// Whether the database and the credential that a departed tenant left here are gone. Not its key in OpenBao: that
    /// stays, and opens the backups of this hub. Null when nobody can tell.
    /// </summary>
    Task<bool?> OldCopyIsGoneAsync(Tenant tenant, CancellationToken ct);

    /// <summary>
    /// Whether nothing is left of an arrival that ended: neither its database, half or whole, nor the key pair of its
    /// generation. Null when nobody can tell.
    /// </summary>
    Task<bool?> ArrivalIsGoneAsync(Tenant tenant, CancellationToken ct);
}

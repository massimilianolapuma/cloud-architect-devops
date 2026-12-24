using System.Globalization;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;

namespace TenantManager.Api.Registry;

/// <summary>Who made the current suspension, from the events: it decides whether the ordinary resume may lift it.</summary>
public enum SuspensionOrigin
{
    /// <summary>Not suspended, or no event says who did it: then nobody could lift it.</summary>
    None,
    Operator,

    /// <summary>An offboarding that was approved, held or confirmed.</summary>
    Purge,
}

/// <summary>
/// A row as the comparison read it, with what belongs to it: the outbox entries that wait, the newest
/// event, and the earlier generations whose keys an incident found (<c>oldKeysOfGeneration</c> in the events).
/// </summary>
public sealed record RegistryRow(Tenant Tenant, SuspensionOrigin Suspension, IReadOnlyList<long> Waiting, long LastEvent, IReadOnlyList<(string Incident, int Generation)> OldKeys)
{
    /// <summary>
    /// A purge waits for a person or for its date: the mark, an approved offboarding, or a date. In one
    /// place, so that the row and the last known list made from it never say two things.
    /// </summary>
    public bool PurgeWaits => Tenant.HeldPurge is not null || Tenant.PurgeAfter is not null || Tenant.PurgeNotBefore is not null || Suspension == SuspensionOrigin.Purge;

    /// <summary>Two reads with the same fingerprint read the same row: every column, the waiting entries, the newest event.</summary>
    public string Fingerprint
    {
        get
        {
            static string? At(DateTimeOffset? t) => t?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var t = Tenant;
            return new JsonArray(t.Version, t.Id, t.DisplayName, t.Env, t.Tier, t.Class, t.Cluster, t.Ring, t.State, t.Generation, t.MovePhase,
                At(t.UpdatedAt), At(t.SuspensionAppliedAt), At(t.PurgeAfter), At(t.HeldSince), t.HeldReason,
                t.HeldPurge?.Generation, At(t.HeldPurge?.Since), t.HeldPurge?.Reason, At(t.PurgeNotBefore), t.PurgeWithdrawalBy,
                Suspension.ToString(), string.Join(',', Waiting), LastEvent).ToJsonString();
        }
    }
}

/// <summary>What a signed list writes for one tenant: the row, and the event that goes with it.</summary>
public sealed record RowChange(Tenant Wanted, string EventKind, JsonObject Detail);

/// <summary>The registry as the comparison after a disaster needs it.</summary>
public interface IRecoveryStore
{
    /// <summary>Every row, at one moment.</summary>
    Task<IReadOnlyList<RegistryRow>> SnapshotAsync(CancellationToken ct);

    /// <summary>
    /// Writes the row and its event, and closes the tenant's waiting outbox entries, in one transaction,
    /// only if the row is as it was read (<paramref name="asRead"/> null: there is none). False, and
    /// nothing written, when it is not.
    /// </summary>
    Task<bool> WriteAsync(RegistryRow? asRead, RowChange change, CancellationToken ct);
}

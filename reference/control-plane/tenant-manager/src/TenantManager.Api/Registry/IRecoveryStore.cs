using System.Globalization;
using System.Text.Json;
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
    /// <summary>What the events of this generation say of its data.</summary>
    public DataRecord Data { get; init; } = DataRecord.None;

    /// <summary>The purge of this generation saw the database absent, and no restore was recorded since.</summary>
    public bool DataDropped => Data.Dropped;

    /// <summary>What the registry itself says of the data: the mark, or the event of the purge.</summary>
    public string? DataGone => Tenant.DataGone ?? (DataDropped ? TenantData.Gone : null);

    /// <summary>The tenant itself is ordered offboarded in a move between hubs (ADR 0018). The date of a copy that is left here is another thing.</summary>
    private bool OrderedInAMove => TenantStates.IsOfMove(Tenant.State) && Tenant.HubMove?.Mark == ClosedMarks.Offboarding;

    /// <summary>The date of the tenant's purge, wherever the row has it; null when no date is known.</summary>
    public DateTimeOffset? PurgeDate => Tenant.PurgeAfter ?? Tenant.PurgeNotBefore ?? (OrderedInAMove && Tenant.HubMove is { Taken: false } move ? move.PurgeAfter : null);

    /// <summary>
    /// A purge waits for a person or for its date: the mark, an approved offboarding, or a date. In one
    /// place, so that the row and the last known list made from it never say two things.
    /// </summary>
    public bool PurgeWaits => OrderedInAMove || Tenant.HeldPurge is not null || Tenant.PurgeAfter is not null || Tenant.PurgeNotBefore is not null || Suspension == SuspensionOrigin.Purge;

    /// <summary>Two reads with the same fingerprint read the same row: every column, the waiting entries, the newest event.</summary>
    public string Fingerprint
    {
        get
        {
            static string? At(DateTimeOffset? t) => t?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var t = Tenant;
            return new JsonArray(t.Version, t.Id, t.DisplayName, t.Env, t.Tier, t.Class, t.Cluster, t.Ring, t.State, t.Generation, t.MovePhase,
                At(t.UpdatedAt), At(t.SuspensionAppliedAt), At(t.PurgeAfter), At(t.HeldSince), t.HeldReason,
                t.HeldPurge?.Generation, At(t.HeldPurge?.Since), t.HeldPurge?.Reason, At(t.PurgeNotBefore), t.PurgeWithdrawalBy, t.DataGone, DataDropped, t.ProductWaits, TenantRules.Json(t.Logins), TenantRules.Json(t.LoginsLeave), t.LoginsRequest,
                t.HubMove is null ? null : JsonSerializer.SerializeToNode(t.HubMove),
                Suspension.ToString(), string.Join(',', Waiting), LastEvent).ToJsonString();
        }
    }
}

/// <summary>
/// The history of a tenant's data in one generation. <paramref name="MarkedIn"/>: the incidents in which a
/// comparison marked it as gone or unknown. <paramref name="RestoredIn"/>: those that a recorded restore has
/// answered, because it came after their mark. A cluster of the same name lost again is another incident.
/// </summary>
public sealed record DataRecord(bool Dropped, IReadOnlySet<string> MarkedIn, IReadOnlySet<string> RestoredIn, DateTimeOffset? RestoredAt)
{
    /// <summary>The subjects who recorded a restore since the tenant was last active: they do not open it.</summary>
    public IReadOnlySet<string> RestoredBy { get; init; } = new HashSet<string>();

    public static readonly DataRecord None = new(false, new HashSet<string>(), new HashSet<string>(), null);

    /// <summary>From the events of one generation, oldest first. <c>Marks</c>: the event is of a comparison that wrote a mark.</summary>
    public static DataRecord Of(IEnumerable<(string Kind, string? Incident, bool Marks, DateTimeOffset At)> oldestFirst)
    {
        var (dropped, marked, restored) = (false, new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        DateTimeOffset? at = null;
        foreach (var e in oldestFirst)
        {
            switch (e.Kind)
            {
                case EventKinds.PurgeVerified:
                    dropped = true;
                    break;
                case EventKinds.DataRestored:
                    dropped = false;
                    restored.UnionWith(marked);
                    at = e.At;
                    break;
                default:
                    if (e.Marks && e.Incident is not null)
                    {
                        marked.Add(e.Incident);
                        restored.Remove(e.Incident);
                    }
                    break;
            }
        }
        return new DataRecord(dropped, marked, restored, at);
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

    /// <summary>The end of a recovery: this head, null for an empty repository, is the one that a normal instance goes on from.</summary>
    Task AcceptHeadAsync(string? head, CancellationToken ct);

    /// <summary>The ids that <see cref="ITenantRegistry.CloseIdAsync"/> wrote down.</summary>
    Task<IReadOnlySet<string>> ClosedIdsAsync(CancellationToken ct);

    /// <summary>The signed files of this hub's own records, by name.</summary>
    Task<IReadOnlyDictionary<string, string>> PapersAsync(CancellationToken ct);

    /// <summary>The head of the record store of the moves that this registry saw last; null when it saw none.</summary>
    Task<string?> RecordStoreHeadAsync(CancellationToken ct);

    /// <summary>The end of a recovery: the store that was read is the one that a normal instance goes on from.</summary>
    Task AcceptRecordStoreHeadAsync(string? head, CancellationToken ct);

    /// <summary>Null when an instance in normal mode, or another command, runs on this registry. Until it is disposed none starts to write.</summary>
    Task<IAsyncDisposable?> WithoutWritersAsync(CancellationToken ct);
}

using TenantManager.Api.Domain;

namespace TenantManager.Api.Moves;

/// <summary>
/// The records of a hub's own store as a witness beside the registry, the tenants repository and the last known list. Each
/// of them can come back older than the others. Whatever one of them knows of a move and the store does not have shows
/// that the store is not whole; a row that is behind the records shows that the registry is older. In both cases
/// nobody can tell what else is missing, so nothing is compared further and nothing is written.
/// </summary>
public static class MoveWitness
{
    /// <summary>How a record that is lost here comes back. It never opens anything: it only says again what was signed.</summary>
    public const string WayOut = "The other hub has every record that was handed over: GET /move-records/<id>/<generation>/<record> there gives the signed file, and `recovery add-record <file>` puts it into this store, if its signature is right. A record that this hub signed itself and never handed over is kept in its registry too, and a recovery puts it back from there";

    /// <summary>What this row knows to be in the store, and the store does not have; null when it has everything.</summary>
    public static string? Lacks(Tenant t, MovesRead moves)
    {
        if (LivesWithoutTaken(t.Id, t.Generation, TenantStates.IsOfMove(t.State) && t.State is TenantStates.Arriving or TenantStates.Refused, t.HubMove is { Build: not null } or { Copied: not null }, moves) is { } arrived)
        {
            return $"the row says {t.State}: {arrived}";
        }
        if (t.HubMove is not { } move)
        {
            return null;
        }
        if (move is { Copied: { } files, CopiedStop: { } stop } && !moves.Records.Any(r => r.Tenant == t.Id && r.Generation == t.Generation && r.Target == moves.Hub && r.MadeIn == MadeIn.Stop(stop) && r.Result == files))
        {
            return $"the row names the files of stop {stop}, and their `copied` is not there";
        }
        bool Has(int? generation, string kind) => generation is { } g && moves.Has(t.Id, g, kind);
        return t.State switch
        {
            TenantStates.Departing when !Has(move.ArrivalGeneration, RecordKinds.Arrival) => "the row says that it was stopped for a stored `arrival`",
            TenantStates.Departed when !move.Stored && !Has(move.HubGeneration, RecordKinds.Arrival) => "the row says that it departs to a stored `arrival`",
            TenantStates.Departed when move.Stored && !Has(move.HubGeneration, RecordKinds.Departure) => "the row says that its `departure` is stored",
            TenantStates.Departed when move.Taken && !Has(move.HubGeneration, RecordKinds.Taken) => "the row says that `taken` is stored",
            TenantStates.Arriving when (move.Stored || move.Accepted) && !Has(t.Generation, RecordKinds.Arrival) => "the row says that its `arrival` is stored",
            TenantStates.Refused when move.Stored && !Has(t.Generation, RecordKinds.Refused) => "the row says that its `refused` is stored",
            // What is being deleted is the copy of that very life; the row of a later arrival only remembers an earlier one.
            not TenantStates.Departed when move.HasDeparted && !HasLeft(t.Id, moves, t.State == TenantStates.Deleting ? t.Generation : null) => "the row says that the id has departed",
            _ => null,
        };
    }

    /// <summary>
    /// A tenant that lives here in the generation of an arrival was accepted, and an acceptance opens nothing before `taken`
    /// is stored. Without it the tenant would be taken for an arrival, and a refusal would delete the only data.
    /// </summary>
    /// <param name="arriving">The source says that this generation is arriving, or was refused: that is no life here.</param>
    /// <param name="came">The source itself says that this generation came from another hub.</param>
    public static string? LivesWithoutTaken(string id, int generation, bool arriving, bool came, MovesRead moves) =>
        arriving || moves.Has(id, generation, RecordKinds.Taken) || !(came || moves.Records.Any(r => r.Tenant == id && r.Generation == generation && r.Target == moves.Hub && r.Kind == RecordKinds.Arrival)) ? null
        : $"it lives here as generation {generation}, which came from another hub, and `taken` of this hub is not there";

    public static bool HasLeft(string id, MovesRead moves, int? asGeneration = null) =>
        moves.Records.Any(r => r.Tenant == id && r.Kind == RecordKinds.Departure && r.Source == moves.Hub && (asGeneration is null || r.Left == asGeneration));

    /// <summary>
    /// Why this row is older than the records, or null. Between a record and its row the service can be killed: a row that
    /// waits for exactly that record is not older.
    /// </summary>
    public static string? IsBehind(Tenant? row, MoveState? move)
    {
        if (move is null)
        {
            return null;
        }
        var here = move.Here;
        var there = $"{move.Said.Name} is in this hub's store ({Text(move)})";
        if (row is null)
        {
            return $"{there}, and there is no row";
        }
        var state = $"the row says {row.State}, generation {row.Generation}";
        if (row.Generation < here)
        {
            return $"{there}, and {state}";
        }
        var m = row.HubMove;
        var fits = row.Generation > here
            // After it left, only an arrival is above: one that is prepared, or was given up. A new life of an id that is here or came back is an ordinary one.
            ? move.To switch
            {
                MovedTo.Elsewhere or MovedTo.Taken => (row.State == TenantStates.Arriving && TenantRules.FileWord(row) == TenantRules.Prepared) || row.State == TenantStates.Refused || (row.State == TenantStates.Deleted && m is { HasDeparted: true }),
                MovedTo.Arriving => false,
                _ => true,
            }
            : move.To switch
            {
                MovedTo.Elsewhere or MovedTo.Taken => (row.State == TenantStates.Departed && m?.HubGeneration == move.Generation) || (row.State is TenantStates.Deleting or TenantStates.Deleted && m is { HasDeparted: true }),
                // The stop of that departure: a row from before it does not know the order that came back with the tenant.
                MovedTo.Back => row.State == TenantStates.Departed || (m?.Stop ?? 0) >= move.LastStop,
                MovedTo.Arriving => row.State is TenantStates.Arriving or TenantStates.Refused,
                // The refusal of two people is put into the store beside the service: the next call ends the arrival.
                MovedTo.Refused => row.State is TenantStates.Arriving or TenantStates.Refused,
                MovedTo.Here => row.State != TenantStates.Refused && (row.State != TenantStates.Arriving || m is { Accepted: true }),
                _ => false,
            };
        return fits ? null : $"{there}, and {state}";
    }

    private static string Text(MoveState move) => move.To switch
    {
        MovedTo.Elsewhere => $"it departed to {move.Hub}",
        MovedTo.Taken => $"it is at {move.Hub}",
        MovedTo.Back => $"{move.Hub} gave it back",
        MovedTo.Arriving => $"it was arriving from {move.Hub}",
        MovedTo.Refused => "its arrival here ended",
        _ => "this hub took it",
    };
}

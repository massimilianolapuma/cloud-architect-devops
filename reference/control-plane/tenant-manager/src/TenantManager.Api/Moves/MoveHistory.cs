using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Moves;

/// <summary>Where a tenant is, as the last move of the hub's own store says it.</summary>
public enum MovedTo
{
    /// <summary>It departed from here and no answer is known: the copy here may be the only one, or the tenant may be open there.</summary>
    Elsewhere,

    /// <summary>It departed from here, and the target took it.</summary>
    Taken,

    /// <summary>It departed from here, and was given back.</summary>
    Back,

    /// <summary>It was arriving here. The other hub may have it, and may have it open.</summary>
    Arriving,

    /// <summary>Its arrival here has ended.</summary>
    Refused,

    /// <summary>This hub took it.</summary>
    Here,
}

/// <summary>
/// The last move of one tenant. <paramref name="Generation"/> is the target's; <paramref name="Left"/> the one that
/// it had at the source. <paramref name="Said"/>: the record that decides. <paramref name="HasDeparted"/>: the id has
/// left this hub, now or before, and has not come back.
/// </summary>
public sealed record MoveState(MovedTo To, string Hub, int Generation, int? Left, MoveRecord Said, MoveRecord? Departure, int LastStop, bool HasDeparted)
{
    /// <summary>The generation of the tenant at this hub.</summary>
    public int Here => To is MovedTo.Elsewhere or MovedTo.Taken or MovedTo.Back ? Left!.Value : Generation;

    /// <summary>Whatever the row says: this hub does not onboard the id as new, and opens nothing of it by itself.</summary>
    public bool IsNotHere => To is MovedTo.Elsewhere or MovedTo.Taken or MovedTo.Arriving or MovedTo.Refused;
}

/// <summary>
/// Reads the records of one tenant in a hub's own store (platform recovery, annex H). They are the witness of a
/// move: a registry, a file in Git or a list may be older than it, or lost. A <c>copied</c> says nothing here.
/// </summary>
public static class MoveHistory
{
    /// <summary>
    /// Null when no move of the tenant concerns this hub, also when a target has only prepared one: then the tenant
    /// is still here. Records that contradict each other are refused: nobody could have stored them in good order.
    /// </summary>
    public static MoveState? Of(string tenant, IEnumerable<MoveRecord> records, string hub)
    {
        MoveState? last = null;
        var gone = false;
        foreach (var move in records.Where(r => r.Tenant == tenant).GroupBy(r => r.Generation).OrderBy(g => g.Key))
        {
            MoveRecord? One(string kind) => move.SingleOrDefault(r => r.Kind == kind);
            var (arrival, departure, taken, refused) = (One(RecordKinds.Arrival), One(RecordKinds.Departure), One(RecordKinds.Taken), One(RecordKinds.Refused));
            MoveRefusedException Refused(string why) => new($"the records of {tenant}/{move.Key}: {why}");
            if (move.Select(r => (r.Source, r.Target, r.Env)).Distinct().Count() > 1)
            {
                throw Refused("they are not of one move");
            }
            if (taken is not null && refused is not null)
            {
                throw Refused("`taken` and `refused` are both there. Ask at the other hub which one is true");
            }
            if ((taken is not null && (departure is null || taken.Departure != departure.Digest))
                || (refused is { Departure: not MoveRecord.NoDeparture } && departure is not null && refused.Departure != departure.Digest))
            {
                throw Refused("the answer is not one to the departure that is there");
            }
            var any = move.First();
            var stop = move.Where(r => r.MadeIn is { Rehearsal: false }).Select(r => r.MadeIn!.Number).DefaultIfEmpty(0).Max();
            if (any.Source == hub)
            {
                if (departure is null)
                {
                    continue; // the tenant has not left
                }
                gone = refused is null;
                last = new MoveState(taken is not null ? MovedTo.Taken : refused is not null ? MovedTo.Back : MovedTo.Elsewhere, any.Target, move.Key, departure.Left,
                    departure, departure, stop, gone);
            }
            else if (arrival is not null || refused is not null)
            {
                gone = gone && taken is null;
                last = new MoveState(taken is not null ? MovedTo.Here : refused is not null ? MovedTo.Refused : MovedTo.Arriving, any.Source, move.Key, departure?.Left ?? move.FirstOrDefault(r => r.Left is not null)?.Left,
                    taken ?? refused ?? arrival!, departure, 0, gone);
            }
            else
            {
                throw Refused("no `arrival` of this hub is there, and what came after it is");
            }
        }
        return last;
    }
}

/// <summary>
/// The whole store, believed or refused as one: every record signed by the key of the hub that may say it, under its
/// own name. <paramref name="Digest"/> is of every file, so that a list of the comparison names what was read.
/// </summary>
public sealed record MovesRead(string Hub, IReadOnlyList<MoveRecord> Records, string Digest, PlacementOptions Placement)
{
    public static async Task<MovesRead> ReadAsync(IRecordStore store, MoveBook book, PlacementOptions placement, CancellationToken ct)
    {
        var records = new List<MoveRecord>();
        var lines = new List<string>();
        foreach (var name in await store.ListAsync(ct))
        {
            try
            {
                var file = await store.ReadAsync(name, ct) ?? throw new MoveRefusedException("it is gone");
                lines.Add($"{name} {MoveText.Digest(file)}");
                if (name.StartsWith(IdList.Folder + "/", StringComparison.Ordinal))
                {
                    _ = (await book.OpenListAsync(file, ct)).List.Name == name ? name : throw new MoveRefusedException("it is another list");
                    continue;
                }
                var record = (await book.OpenAsync(file, ct)).Record;
                records.Add(record.Name == name ? record : throw new MoveRefusedException("it is another record"));
            }
            catch (MoveRefusedException e)
            {
                throw new RecordStoreException($"{name} in the store cannot be believed: {e.Message}");
            }
        }
        return new MovesRead(book.Hub, records, MoveText.Digest(string.Join('\n', lines)), placement);
    }

    public MoveState? Of(string tenant) => MoveHistory.Of(tenant, Records, Hub);

    public bool Has(string tenant, int generation, string kind) => Records.Any(r => r.Tenant == tenant && r.Generation == generation && r.Kind == kind);
}

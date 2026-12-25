using System.Collections.Concurrent;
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
/// Where the records leave one tenant. <paramref name="Generation"/> is the target's; <paramref name="Left"/> the one
/// that it had at the source. <paramref name="Said"/>: the record that decides. <paramref name="Closed"/>: the most
/// closed of the marks that the departure and its answer carry. <paramref name="HasDeparted"/>: the id has left this
/// hub, now or before, and has not come back.
/// </summary>
public sealed record MoveState(MovedTo To, string Hub, int Generation, int? Left, MoveRecord Said, MoveRecord? Departure, MoveRecord? Answer, string Closed, int LastStop, bool HasDeparted)
{
    /// <summary>The build that the target prepared for.</summary>
    public string? Build { get; init; }

    /// <summary>The stop whose files the departure names.</summary>
    public int? CopiedStop { get; init; }

    /// <summary>While arriving, or once that arrival was refused: the earlier departure from which the tenant had not come back.</summary>
    public MoveState? Before { get; init; }

    /// <summary>The generation of the tenant at this hub.</summary>
    public int Here => To is MovedTo.Elsewhere or MovedTo.Taken or MovedTo.Back ? Left!.Value : Generation;

    /// <summary>Whatever the row says: this hub does not onboard the id as new, and opens nothing of it by itself.</summary>
    public bool IsNotHere => To is MovedTo.Elsewhere or MovedTo.Taken or MovedTo.Arriving or MovedTo.Refused;
}

/// <summary>
/// Reads the records of one tenant in a hub's own store (platform recovery, annex H). They are the witness of a
/// move: a registry, a file in Git or a list may be older than it, or lost. A <c>copied</c> says nothing here.
/// <para>
/// <b>What is later is never taken from the numbers of other hubs.</b> Each target gives its generation for itself, so
/// a move that was refused may have a higher one than the move after it. The lives of a tenant at this hub are
/// numbered by this hub alone: it signs that number as <c>left</c> when the tenant departs and as the generation when it
/// arrives here. Within one life the order does not matter: a departure without a refusal means that the tenant left.
/// </para>
/// </summary>
public static class MoveHistory
{
    private sealed record Move(int Generation, string Source, string Target, MoveRecord? Arrival, MoveRecord? Departure, MoveRecord? Taken, MoveRecord? Refused, int LastStop, int? CopiedStop, int? Left)
    {
        public string Closed => new[] { Departure, Taken, Refused }.OfType<MoveRecord>().Select(r => r.Closed).Aggregate(ClosedMarks.None, ClosedMarks.Highest);
    }

    /// <summary>
    /// Null when no move of the tenant concerns this hub, also when a target has only prepared one: then the tenant
    /// is still here. Records that contradict each other, or whose order they do not show themselves, are refused.
    /// </summary>
    public static MoveState? Of(string tenant, IEnumerable<MoveRecord> records, string hub)
    {
        MoveRefusedException Refused(string what, string why) => new($"the records of {tenant}{what}: {why}");
        var moves = records.Where(r => r.Tenant == tenant).GroupBy(r => r.Generation).Select(g => Read(g, why => Refused($"/{g.Key}", why))).ToList();
        var left = moves.Where(m => m.Source == hub && m.Departure is not null).GroupBy(m => m.Departure!.Left!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var arrived = moves.Where(m => m.Target == hub).ToDictionary(m => m.Generation);
        if (arrived.Values.FirstOrDefault(m => m.Arrival is null && m.Refused is null) is { } without)
        {
            throw Refused($"/{without.Generation}", "no `arrival` of this hub is there, and what came after it is");
        }
        if (left.Count + arrived.Count == 0)
        {
            return null;
        }
        // One life after the other, by this hub's own numbers.
        Move? gone = null;
        MoveState? state = null;
        foreach (var life in left.Keys.Concat(arrived.Keys).Distinct().Order())
        {
            if (arrived.GetValueOrDefault(life) is { } arrival)
            {
                if (arrival.Taken is not null)
                {
                    // It came back only if it has been where it went: on its way a tenant's generation only grows.
                    if (gone is not null && !(arrival.Departure!.Left >= gone.Generation))
                    {
                        throw Refused("", $"it departed to {gone.Target} as {gone.Generation}, and came here as {life} from {arrival.Source}, where it was {arrival.Departure!.Left}: the records do not show which was later. Ask at {gone.Target}");
                    }
                    gone = null;
                }
                // A return that this hub refused changes nothing: the tenant is still where it had gone.
                state = gone is not null && arrival.Refused is not null ? state : Of(arrival, arrival.Taken is not null ? MovedTo.Here : arrival.Refused is not null ? MovedTo.Refused : MovedTo.Arriving, arrival.Source,
                    arrival.Taken ?? arrival.Refused ?? arrival.Arrival!, gone is not null) with { Before = gone is null ? null : state };
            }
            if (left.GetValueOrDefault(life) is not { } departures)
            {
                continue;
            }
            if (arrived.GetValueOrDefault(life) is { Taken: null })
            {
                throw Refused("", $"it departed from here as {life}, and its arrival here as {life} was never taken");
            }
            if (gone is not null)
            {
                throw Refused("", $"it departed to {gone.Target} as {gone.Generation}, and once more from here as {life}, and no record says that it came back");
            }
            var open = departures.Where(m => m.Refused is null).ToList();
            if (open.Count > 1)
            {
                throw Refused("", $"it departed from here as {life} to {string.Join(" and to ", open.Select(m => $"{m.Target} as {m.Generation}").Order(StringComparer.Ordinal))}, and neither gave it back. Ask at both");
            }
            // All of them were given back: the tenant is here, and every order that any of them carried counts.
            gone = open.SingleOrDefault();
            var closed = departures.Select(m => m.Closed).Aggregate(ClosedMarks.None, ClosedMarks.Highest);
            var one = gone ?? departures.OrderByDescending(m => ClosedMarks.Rank(m.Closed)).ThenBy(m => m.Generation).First();
            state = Of(one, gone is null ? MovedTo.Back : gone.Taken is not null ? MovedTo.Taken : MovedTo.Elsewhere, one.Target, one.Departure!, gone is not null) with
            {
                Closed = closed, LastStop = departures.Max(m => m.LastStop),
            };
        }
        return state;

        static MoveState Of(Move m, MovedTo to, string other, MoveRecord said, bool hasDeparted) =>
            new(to, other, m.Generation, m.Left, said, m.Departure, m.Taken ?? m.Refused, m.Closed, m.LastStop, hasDeparted) { Build = m.Arrival?.Build, CopiedStop = m.CopiedStop };
    }

    private static Move Read(IGrouping<int, MoveRecord> move, Func<string, MoveRefusedException> refused)
    {
        MoveRecord? One(string kind) => move.SingleOrDefault(r => r.Kind == kind);
        var (departure, taken, no) = (One(RecordKinds.Departure), One(RecordKinds.Taken), One(RecordKinds.Refused));
        if (move.Select(r => (r.Source, r.Target, r.Env)).Distinct().Count() > 1)
        {
            throw refused("they are not of one move");
        }
        if (taken is not null && no is not null)
        {
            throw refused("`taken` and `refused` are both there. Ask at the other hub which one is true");
        }
        if ((taken is not null && (departure is null || taken.Departure != departure.Digest))
            || (no is { Departure: not MoveRecord.NoDeparture } && departure is not null && no.Departure != departure.Digest))
        {
            throw refused("the answer is not one to the departure that is there");
        }
        return new Move(move.Key, move.First().Source, move.First().Target, One(RecordKinds.Arrival), departure, taken, no,
            move.Where(r => r.MadeIn is { Rehearsal: false }).Select(r => r.MadeIn!.Number).DefaultIfEmpty(0).Max(),
            departure is null ? null : move.FirstOrDefault(r => r.MadeIn is { Rehearsal: false } && r.Result == departure.Result)?.MadeIn!.Number,
            departure?.Left ?? move.Select(r => r.Left).FirstOrDefault(l => l is not null));
    }
}

/// <summary>A signed file of this hub that its registry kept and its store lacks: <paramref name="File"/>. <paramref name="PutBackAsync"/> writes it into the store; nobody calls that before two people have signed the list that names it.</summary>
public sealed record KeptRecord(MoveRecord Record, string File, Func<CancellationToken, Task> PutBackAsync);

/// <summary>
/// The whole store: every record signed by the key of the hub that may say it, under its own name. A file of one tenant that
/// cannot be believed is a doubt about that tenant (<see cref="Unbelieved"/>); anything else that cannot be read refuses the store.
/// <paramref name="Digest"/> is of every file, so that a list of the comparison names what was read.
/// </summary>
public sealed record MovesRead(string Hub, IReadOnlyList<MoveRecord> Records, string Digest, PlacementOptions Placement)
{
    private readonly ILookup<string, MoveRecord> _byTenant = Records.ToLookup(r => r.Tenant, StringComparer.Ordinal);

    /// <summary>The head of the store that was read, and every one that it had before.</summary>
    public string? Head { get; init; }

    public IReadOnlySet<string> Heads { get; init; } = new HashSet<string>();

    /// <summary>By tenant: which of its files cannot be believed, and why.</summary>
    public IReadOnlyDictionary<string, string> Unbelieved { get; init; } = new Dictionary<string, string>();

    /// <summary>What the registry kept and the store lacks. Never one whose opposite answer is in the store: two people answered in the place of this hub, and that counts.</summary>
    public IReadOnlyList<KeptRecord> Kept { get; init; } = [];

    /// <summary>Files that the registry kept, that the store lacks, and that cannot be believed. They count for nothing, and each is a doubt.</summary>
    public IReadOnlyList<(string Tenant, string Record, string Why)> BadPapers { get; init; } = [];

    /// <summary>Signs a record of this hub that is handed out and not put into the store.</summary>
    public Func<string, CancellationToken, Task<string>>? SignAsync { get; init; }

    /// <summary>Every tenant of which the store has something, or should have.</summary>
    public IEnumerable<string> Tenants => _byTenant.Select(g => g.Key).Concat(Unbelieved.Keys).Concat(BadPapers.Select(b => b.Tenant)).Concat(Kept.Select(k => k.Record.Tenant)).Distinct(StringComparer.Ordinal);

    /// <param name="believed">What was verified before, by name and digest: a signature that was good stays good, so only new files are looked at. Several readers may share it: the interface IDictionary would look and add in two steps.</param>
    /// <param name="papers">The files that the registry kept. They are only read.</param>
    public static async Task<MovesRead> ReadAsync(IRecordStore store, MoveBook book, PlacementOptions placement, CancellationToken ct, ConcurrentDictionary<string, MoveRecord?>? believed = null, IReadOnlyDictionary<string, string>? papers = null)
    {
        var all = await store.ReadAllAsync(ct);
        var records = new List<MoveRecord>();
        var lines = new List<string>();
        var unbelieved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, file) in all.Files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var line = $"{name} {MoveText.Digest(file)}";
            lines.Add(line);
            if (believed is null || !believed.TryGetValue(line, out var record))
            {
                try
                {
                    record = await BelieveAsync(name, file, book, ct);
                }
                catch (MoveRefusedException e)
                {
                    var why = $"{name} in the store cannot be believed: {e.Message}";
                    // A list is about every id, and a name without a tenant about nobody knows whom.
                    unbelieved[TenantOf(name) ?? throw new RecordStoreException(why)] = why;
                    continue;
                }
                believed?.TryAdd(line, record);
            }
            if (record is not null)
            {
                records.Add(record);
            }
        }
        var kept = new List<KeptRecord>();
        var bad = new List<(string, string, string)>();
        foreach (var (name, file) in (papers ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (all.Files.ContainsKey(name) || (RecordStoreRules.OppositeOf(name) is { } other && all.Files.ContainsKey(other)))
            {
                continue;
            }
            try
            {
                var record = await BelieveAsync(name, file, book, ct);
                kept.Add(record?.Signer == book.Hub ? new KeptRecord(record, file, c => store.PutAsync(name, file, c)) : throw new MoveRefusedException("it is not a record of this hub"));
            }
            catch (MoveRefusedException e)
            {
                bad.Add((TenantOf(name) ?? throw new RecordStoreException($"the registry keeps {name}, which is no record"), name, $"the registry keeps {name}, the store lacks it, and it cannot be believed: {e.Message}"));
            }
        }
        return new MovesRead(book.Hub, records, MoveText.Digest(string.Join('\n', lines)), placement) { Head = all.Head, Heads = all.Heads, Unbelieved = unbelieved, Kept = kept, BadPapers = bad, SignAsync = book.SignAsync };
    }

    private static string? TenantOf(string name) => name.Split('/') is [var id, _, _] && TenantIds.IsValid(id) ? id : null;

    /// <summary>The record, or null for a list of ids.</summary>
    private static async Task<MoveRecord?> BelieveAsync(string name, string file, MoveBook book, CancellationToken ct)
    {
        if (name.StartsWith(IdList.Folder + "/", StringComparison.Ordinal))
        {
            return (await book.OpenListAsync(file, ct)).List.Name == name ? null : throw new MoveRefusedException("it is another list");
        }
        var record = (await book.OpenAsync(file, ct)).Record;
        return record.Name == name ? record : throw new MoveRefusedException("it is another record");
    }

    /// <summary>What the store has of one tenant, with these besides, as it will be once they are put back.</summary>
    public MovesRead With(string tenant, IEnumerable<MoveRecord> more) => new(Hub, [.. Of(tenant), .. more], Digest, Placement) { Unbelieved = Unbelieved };

    public IEnumerable<MoveRecord> Of(string tenant) => _byTenant[tenant];

    /// <summary>Whether the store has anything of this id, also what cannot be believed.</summary>
    public bool Knows(string tenant) => _byTenant.Contains(tenant) || Unbelieved.ContainsKey(tenant);

    /// <summary>Where the records leave the tenant; or why they do not say it: they contradict each other, or one of them cannot be believed.</summary>
    public (MoveState? State, string? Contradiction) StateOf(string tenant)
    {
        if (Unbelieved.TryGetValue(tenant, out var why))
        {
            return (null, why);
        }
        try
        {
            return (MoveHistory.Of(tenant, Of(tenant), Hub), null);
        }
        catch (MoveRefusedException e)
        {
            return (null, e.Message);
        }
    }
}

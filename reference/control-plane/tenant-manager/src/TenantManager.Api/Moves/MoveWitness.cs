using TenantManager.Api.Domain;

namespace TenantManager.Api.Moves;

/// <summary>
/// A record that some witness knows of. <paramref name="Record"/> is its name; the generation is <c>*</c> where the witness does not
/// know it. <paramref name="Seen"/>: what the witness saw, one of the words of <see cref="Seen"/>, with a value after it where it has one.
/// </summary>
public sealed record Need(string Record, string Seen)
{
    /// <summary>Several, as a row keeps them.</summary>
    public static string? Render(IEnumerable<Need> needs) => needs.Distinct().Select(n => $"{n.Record} {n.Seen}").Order(StringComparer.Ordinal).ToList() is { Count: > 0 } all ? string.Join("; ", all) : null;

    public static IEnumerable<Need> Parse(string? text) => (text ?? "").Split("; ", StringSplitOptions.RemoveEmptyEntries).Select(n => new Need(n[..n.IndexOf(' ')], n[(n.IndexOf(' ') + 1)..]));

    /// <summary>The records of an id did not say where it is. That ends once they do, and only a comparison sees it.</summary>
    public static Need OfContradiction(string id) => new($"{id}/*/records", MoveWitness.Contradicted);

    public string Text => Seen is MoveWitness.Contradicted or MoveWitness.Barred ? MoveWitness.Saw(Seen) : $"{Record} is not in the store, and {MoveWitness.Saw(Seen)}";
}

/// <summary>
/// The records of a hub's own store as a witness beside the registry, the tenants repository and the last known list. Each
/// of them can come back older than the others. What one of them knows of a move and the store does not have is a doubt about
/// **that tenant**, and so is a row that is behind the records. A tenant in doubt is closed, and nothing of it is opened, changed or
/// deleted, until the record is there or two people name what is true. Nobody else waits for it.
/// </summary>
public static class MoveWitness
{
    public const string Lived = "lived", Arriving = "arriving", Left = "left", Stopped = "stopped", Said = "said", Files = "files", Found = "found", Kept = "kept", Contradicted = "contradicted", Barred = "barred";

    private const string ByRecord = "Ask the other hub: GET /move-records/<id>/<generation>/<record> there gives the signed file, and `recovery add-record <file>` puts it into this store, if its signature is right. ";

    /// <summary>How a doubt ends. No way opens anything: a record only says again what was signed.</summary>
    public const string WayOut = ByRecord
        + "If the other hub does not have it and no file is on its way with a person, two people say so, each with the order `no-move` for this tenant and generation in the incident file. "
        + "For a `departure` the other hub refuses that arrival first, and its `refused` is brought here: then it turns away a file that comes late. For a `taken` the comparison then signs one, which counts only once the other hub has taken it. Then the comparison";

    /// <summary>The same, where nothing that people say is enough: only records end a contradiction, and nothing ends a bar.</summary>
    internal static string WayOutOf(string? contradiction, bool barred) => barred ? "That does not end"
        : contradiction is not null ? ByRecord + "No order by name ends this: the records have to say one thing, or the store is made again with those of the other hub, and two people say that it is whole. Then the comparison"
        : WayOut;

    public static bool IsBarred(IEnumerable<Need> needs) => needs.Any(n => n.Seen == Barred);

    internal static string Saw(string seen) => seen.Split(' ')[0] switch
    {
        Lived => "the tenant was seen to live here in that generation, which came from another hub",
        Arriving => "that generation was seen arriving here",
        Left => "it was seen that the id had left",
        Stopped => "the tenant was seen stopped for it, or departing to it",
        Said => "it was seen as stored",
        Files => "its files were seen in use",
        Kept => "the registry kept a file of that name that cannot be believed",
        Contradicted => "the records of this id contradicted each other, or one of them could not be believed",
        Barred => "two people said that this id was never used here: it is barred for ever",
        Found => "that generation is here: nobody can tell whether it came from another hub. `no-move` says besides that the other hub has never used or seen this id (GET /tenants/<id>/move/highest-generation answers 404 there). If it has, and has no `arrival` of it, two people order `never-here`",
        _ => $"it was seen ({seen})",
    };

    private static Need Of(string id, int? generation, string kind, string seen) => new(generation is { } g ? MoveRecord.NameOf(id, g, kind) : $"{id}/*/{kind}", seen);

    /// <summary>What this row knows to be in the store.</summary>
    public static IEnumerable<Need> Of(Tenant t)
    {
        foreach (var kept in Need.Parse(t.HubMove?.Doubt))
        {
            yield return kept;
        }
        if (t.HubMove is not { } move)
        {
            yield break;
        }
        if (move is { Copied: { } files, CopiedStop: { } stop })
        {
            yield return Of(t.Id, t.Generation, MadeIn.Stop(stop).Name, $"{Files} {files}");
        }
        if (LivesHere(t) && move is { Build: not null } or { Copied: not null })
        {
            yield return LivedAs(t.Id, t.Generation);
        }
        switch (t.State)
        {
            case TenantStates.Departing:
                yield return Of(t.Id, move.ArrivalGeneration, RecordKinds.Arrival, Stopped);
                break;
            case TenantStates.Departed:
                yield return Of(t.Id, move.HubGeneration, move.Stored ? RecordKinds.Departure : RecordKinds.Arrival, move.Stored ? $"{Left} {t.Generation}" : Stopped);
                if (move.Taken)
                {
                    yield return Of(t.Id, move.HubGeneration, RecordKinds.Taken, Said);
                }
                break;
            case TenantStates.Arriving when move.Stored || move.Accepted:
                yield return Of(t.Id, t.Generation, RecordKinds.Arrival, Arriving);
                break;
            case TenantStates.Refused when move.Stored:
                yield return Of(t.Id, t.Generation, RecordKinds.Refused, Said);
                break;
        }
        if (t.State != TenantStates.Departed && move.HasDeparted)
        {
            // What is being deleted is the copy of that very life; the row of a later arrival only remembers an earlier one.
            yield return Of(t.Id, null, RecordKinds.Departure, t.State == TenantStates.Deleting ? $"{Left} {t.Generation}" : Left);
        }
    }

    /// <summary>A row that a comparison closed in doubt says nothing itself of a life here: its doubt does.</summary>
    public static bool LivesHere(Tenant t) => t.State is not (TenantStates.Arriving or TenantStates.Refused) && t.HubMove?.Doubt is null;

    /// <summary>
    /// A tenant that lives here in the generation of an arrival was accepted, and an acceptance opens nothing before `taken`
    /// is stored. Without it the tenant would be taken for an arrival, and a refusal would delete the only data.
    /// </summary>
    public static Need LivedAs(string id, int generation) => Of(id, generation, RecordKinds.Taken, Lived);

    /// <summary>
    /// The arrival was refused, and the refusal may be at the other hub or on its way there. Whoever accepts it meanwhile opens the tenant at two
    /// hubs. Only a row that still waits to store it knows that nobody has it.
    /// </summary>
    public static Need RefusedAs(string id, int generation) => Of(id, generation, RecordKinds.Refused, Said);

    /// <summary>What a tenant file says of a move is written after the record is stored.</summary>
    public static IEnumerable<Need> Of(Recovery.TenantFile f)
    {
        var (id, g) = (f.Id, f.Voice.Generation);
        if (f.OfHubs == TenantStates.Departed || (f.OldCopy && !f.CameHere))
        {
            yield return Of(id, null, RecordKinds.Departure, f.OfHubs == TenantStates.Departed ? $"{Left} {g}" : Left);
        }
        if (f.OfHubs == TenantStates.Arriving || (f.OfHubs == TenantStates.Refused && f.CameHere))
        {
            yield return Of(id, g, RecordKinds.Arrival, Arriving);
        }
        if (f.OfHubs == TenantStates.Refused)
        {
            yield return RefusedAs(id, g);
        }
        if (f.CopiedStop is { } stop)
        {
            yield return Of(id, g, MadeIn.Stop(stop).Name, Files);
        }
        if (f.Arrival is { } arrival)
        {
            yield return Of(id, arrival, RecordKinds.Arrival, Stopped);
        }
        if (LivesHere(f) && f.CameHere)
        {
            yield return LivedAs(id, g);
        }
    }

    public static bool LivesHere(Recovery.TenantFile f) => f.OfHubs is not (TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared);

    public static IEnumerable<Need> Of(Recovery.KnownTenant k)
    {
        foreach (var kept in Need.Parse(k.Doubt))
        {
            yield return kept;
        }
        // A list says `departed: false` of a departure that was not stored yet: it was made between the row and the store.
        if (k.Departed == true || (k.State == TenantStates.Departed && k.Departed is null))
        {
            yield return Of(k.Id, null, RecordKinds.Departure, k.State == TenantStates.Departed || k.State == TenantStates.Deleting ? $"{Left} {k.Voice.Generation}" : Left);
        }
        if (k.State == TenantStates.Refused)
        {
            yield return RefusedAs(k.Id, k.Voice.Generation);
        }
        if (k.State == TenantStates.Departing)
        {
            yield return Of(k.Id, null, RecordKinds.Arrival, Stopped);
        }
    }

    public static bool LivesHere(Recovery.KnownTenant k) => k.State is not (TenantStates.Arriving or TenantStates.Refused) && k.Doubt is null;

    /// <summary>
    /// Whether it is good enough that two people say the other hub does not have it. That is about now, and a signed file may still be on its way
    /// with a person. So it is good only where a file that comes late does no harm:
    /// <list type="bullet">
    /// <item>`departure`: the other hub could accept it. Only when every arrival there to which it could belong has its `refused` here, so that it is turned away.</item>
    /// <item>`taken` of this hub: a `refused` that comes late there would open the tenant there. Never; the other hub takes a `taken` first.</item>
    /// <item>`arrival`: the source stops for it, and departs to nobody; it stays closed there until the emergency refusal. `copied` gives no right.
    /// `refused`: this hub refuses again, and never accepts.</item>
    /// </list>
    /// </summary>
    public static bool IsHarmlessLate(Need need, MovesRead moves)
    {
        var parts = need.Record.Split('/');
        if (parts[2] == RecordKinds.Departure)
        {
            bool Has(int g, string kind) => moves.Of(parts[0]).Any(r => r.Generation == g && r.Kind == kind);
            var waiting = moves.Of(parts[0]).Where(r => r.Kind == RecordKinds.Arrival && r.Source == moves.Hub && !Has(r.Generation, RecordKinds.Departure)).Select(r => r.Generation).ToList();
            return waiting.Count > 0 && waiting.All(g => Has(g, RecordKinds.Refused)) && (!int.TryParse(parts[1], out var named) || waiting.Contains(named));
        }
        // Named one by one, and nothing else: no word of people ends a bar or a contradiction, nor a need that this version does not know.
        return parts[2] is RecordKinds.Arrival or RecordKinds.Refused || parts[2].StartsWith(RecordKinds.Copied + "-", StringComparison.Ordinal)
            // A `taken` that this hub knows as stored after its own departure is of the other hub.
            || (parts[2] == RecordKinds.Taken && need.Seen == Said);
    }

    public static bool IsThere(Need need, MovesRead moves)
    {
        if (need.Seen == Barred)
        {
            return false;
        }
        if (need.Seen == Contradicted)
        {
            return moves.StateOf(need.Record.Split('/')[0]).Contradiction is null;
        }
        var (parts, seen) = (need.Record.Split('/'), need.Seen.Split(' '));
        return moves.Of(parts[0]).Any(r => (parts[1] == "*" || r.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) == parts[1])
            // One move has one answer: where the opposite one is, this one never comes.
            && ((r.MadeIn?.Name ?? r.Kind) == parts[2] || (parts[2] == RecordKinds.Taken && r.Kind == RecordKinds.Refused))
            && (seen[0] switch
            {
                Left => r.Source == moves.Hub && (seen.Length == 1 || r.Left?.ToString(System.Globalization.CultureInfo.InvariantCulture) == seen[1]),
                Stopped => r.Source == moves.Hub,
                Files => seen.Length == 1 || r.Result == seen[1],
                Lived or Arriving or Said or Found or Kept => true,
                _ => false,
            }));
    }

    /// <summary>Whether the store shows that this generation came from another hub.</summary>
    public static bool Came(string id, int generation, MovesRead moves) => moves.Of(id).Any(r => r.Generation == generation && r.Target == moves.Hub && r.Kind == RecordKinds.Arrival);

    /// <summary>
    /// Why the service leaves this tenant alone, for the row as it is; null when row and records fit. <paramref name="behind"/>: the row is
    /// older than the records, or there is none, so the registry came back from an older copy. That holds whatever else is wrong with them.
    /// </summary>
    public static string? Doubt(string id, Tenant? row, MovesRead moves, out bool behind)
    {
        var (state, contradiction) = moves.StateOf(id);
        var kept = row?.HubMove?.Doubt is not null;
        var old = kept ? null : IsBehind(row, state) ?? (row is null && moves.Knows(id) ? $"records of {id} are in this hub's store, and there is no row" : null);
        var needs = row is null ? [] : Of(row).Concat(LivesHere(row) && Came(id, row.Generation, moves) ? [LivedAs(id, row.Generation)] : []);
        var lacks = needs.Distinct().Where(n => !IsThere(n, moves)).Select(n => n.Text).ToList();
        // A row of now that knows more than its store does not fit it either: that store is the older one.
        behind = old is not null && (row is null || lacks.Count == 0 || row.Generation < state!.Here);
        var barred = row is not null && IsBarred(Of(row));
        var why = barred ? Saw(Barred) : contradiction ?? (lacks.Count > 0 ? string.Join("; ", lacks) : kept ? "its records are here now, and the comparison has not decided on them yet" : old);
        return why is null ? null : $"{why}. Nothing of it is written but what closes it, and the other tenants go on. {WayOutOf(contradiction, barred)}";
    }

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
                MovedTo.Back or MovedTo.Here or MovedTo.Refused => true,
                _ => false,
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

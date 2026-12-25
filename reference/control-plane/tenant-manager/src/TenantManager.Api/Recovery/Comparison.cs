using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Recovery;

/// <summary>
/// Everything the comparison read. A cluster without a snapshot is declared lost; <paramref name="Known"/> null: declared
/// missing. <paramref name="Moves"/> null: <paramref name="NoMovesBy"/> says that this hub has taken part in no move.
/// </summary>
public sealed record RecoverySources(
    IncidentFile Incident,
    IReadOnlyList<RegistryRow> Registry,
    RepositoryHead Head,
    IReadOnlyList<RemovedFile> Removals,
    KnownList? Known,
    IReadOnlyDictionary<string, ClusterSnapshot?> Clusters,
    RestoredTo Restored,
    MovesRead? Moves,
    string? NoMovesBy,
    IReadOnlyList<string> Signers,
    string? StoreBy = null);

/// <summary>What the signed list does to a tenant file; <paramref name="Content"/> null: removes it.</summary>
public sealed record FileChange(string TenantId, string? Before, string? Content)
{
    public string Path => $"tenants/{TenantId}.yaml";
}

/// <summary>
/// One tenant on the list. <paramref name="Row"/> and <paramref name="File"/> are null where nothing has to
/// be written. <paramref name="Undecided"/>: what a person has to decide before this list can be written.
/// </summary>
public sealed record Entry(
    string Id,
    Verdict Verdict,
    IReadOnlyList<string> Copies,
    RegistryRow? AsRead,
    RowChange? Row,
    FileChange? File,
    Tenant? Wanted,
    IReadOnlyList<int> OldKeys,
    IReadOnlyList<string> Notes,
    string? Undecided)
{
    /// <summary>What the list says of the data of a purge that is held, or of a tenant that waits for a restore.</summary>
    public string? Data { get; init; }
}

/// <summary>
/// The comparison after a disaster (platform recovery, revision 5): from the sources, and from nothing
/// else, to what has to be written and to the text that two people sign. The same sources and the same
/// hour give the same text, byte for byte: that is how the writing knows that nothing has moved.
/// </summary>
public sealed class Comparison
{
    private const string Heading = "COMPARISON OF THE TENANTS, incident ";
    private const string MadeAtHeading = "made at ";
    private const string HourFormat = "yyyy-MM-ddTHH:mm:ssZ";

    /// <summary>What one copy says of the settings, for the generation it speaks of.</summary>
    private sealed record Said(string Copy, string? OrderName, int Generation, TenantSettings Settings, bool Moving = false);

    private Comparison(string incident, DateTimeOffset madeAt, IReadOnlyList<(string Name, string State)> sources, IReadOnlyList<Entry> entries, bool oneMoment, IReadOnlyList<string> signers)
    {
        (Incident, Sources, Entries) = (incident, sources, entries);
        Text = Render(madeAt, oneMoment, signers);
    }

    public string Incident { get; }

    public IReadOnlyList<(string Name, string State)> Sources { get; }

    public IReadOnlyList<Entry> Entries { get; }

    /// <summary>The list.</summary>
    public string Text { get; }

    public static Comparison Of(RecoverySources sources, DateTimeOffset madeAt)
    {
        if (!sources.Head.SignedByService)
        {
            throw new RecoveryRefusedException($"the head of the tenants repository, {sources.Head.Sha}, is not signed by the service's key: "
                + "two people read the history and seal it first (ADR 0012)");
        }
        var oneMoment = sources.Restored.OneMoment(); // refuses two moments
        var rows = sources.Registry.ToDictionary(r => r.Tenant.Id, StringComparer.Ordinal);
        var files = sources.Head.Files.Select(f => TenantFile.Parse(f.Key, f.Value)).ToDictionary(f => f.Id, StringComparer.Ordinal);
        var offboards = sources.Removals.Where(r => r.Offboard)
            .Select(r => TenantFile.Parse($"tenants/{r.TenantId}.yaml", r.File))
            .GroupBy(f => f.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(f => f.Voice.Generation)!, StringComparer.Ordinal);
        var known = (sources.Known?.Tenants ?? []).ToDictionary(t => t.Id, StringComparer.Ordinal);

        var moves = MovesOf(sources, rows, files, offboards, known);
        var said = rows.Keys.Concat(files.Keys).Concat(offboards.Keys).Concat(known.Keys)
            .Concat(sources.Removals.Select(r => r.TenantId))
            .Concat(moves.Keys)
            .Concat(sources.Incident.Orders.Select(o => o.Tenant))
            .Concat(sources.Clusters.Values.OfType<ClusterSnapshot>().SelectMany(c => c.Tenants.Keys))
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => CopiesOf(rows.GetValueOrDefault(id), files.GetValueOrDefault(id), offboards.GetValueOrDefault(id), known.GetValueOrDefault(id), moves.GetValueOrDefault(id), sources.Moves), StringComparer.Ordinal);
        var unread = said.OrderBy(t => t.Key, StringComparer.Ordinal)
            .SelectMany(t => t.Value.Select(s => s.Settings.Cluster).OfType<string>().Distinct(StringComparer.Ordinal)
                .Where(c => !sources.Clusters.ContainsKey(c)).Select(c => $"{c} (of {t.Key})")).ToList();
        if (unread.Count > 0)
        {
            throw new RecoveryRefusedException($"clusters that nobody read and nobody declared lost: {string.Join(", ", unread)}");
        }
        var entries = said.OrderBy(t => t.Key, StringComparer.Ordinal)
            .Select(t => EntryOf(t.Key, sources, madeAt, rows.GetValueOrDefault(t.Key), files.GetValueOrDefault(t.Key),
                offboards.GetValueOrDefault(t.Key), known.GetValueOrDefault(t.Key), t.Value, moves.GetValueOrDefault(t.Key)))
            .ToList();
        return new Comparison(sources.Incident.Incident, madeAt, SourcesOf(sources), entries, oneMoment, sources.Signers);
    }

    /// <summary>
    /// The last move of each tenant, from the hub's own store. A copy that knows of a move which the store does not have
    /// shows that the store is not whole, or not this hub's: then nothing is compared, because the next tenant may be one
    /// of which no copy knows it.
    /// </summary>
    private static Dictionary<string, MoveState> MovesOf(RecoverySources sources, Dictionary<string, RegistryRow> rows, Dictionary<string, TenantFile> files, Dictionary<string, TenantFile> offboards, Dictionary<string, KnownTenant> known)
    {
        var witnesses = rows.Values.Where(r => r.Tenant.HubMove is not null || TenantStates.IsOfMove(r.Tenant.State)).Select(r => $"the row of {r.Tenant.Id}")
            .Concat(files.Values.Where(f => f.OfHubs is not null).Select(f => $"the file of {f.Id}"))
            .Concat(known.Values.Where(k => k.Departed == true || TenantStates.IsOfMove(k.State)).Select(k => $"the last known list, of {k.Id}")).Order(StringComparer.Ordinal).ToList();
        if (sources.Moves is not { } moves)
        {
            return witnesses.Count == 0 ? []
                : throw new RecoveryRefusedException($"{sources.NoMovesBy} says that this hub has taken part in no move, and {string.Join(", ", witnesses)} say that it has: its record store is read");
        }
        // Whichever copy shows that a generation was arriving here, every other one that shows it alive was made after `taken`.
        var arrivals = rows.Values.Where(r => r.Tenant.State is TenantStates.Arriving or TenantStates.Refused).Select(r => (r.Tenant.Id, r.Tenant.Generation))
            .Concat(files.Values.Where(f => f.OfHubs is TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared).Select(f => (f.Id, f.Voice.Generation)))
            .Concat(known.Values.Where(k => k.State is TenantStates.Arriving or TenantStates.Refused).Select(k => (k.Id, k.Voice.Generation))).ToHashSet();
        var alive = rows.Values.Where(r => r.Tenant.State is not (TenantStates.Arriving or TenantStates.Refused or TenantStates.Deleted)).Select(r => (r.Tenant.Id, r.Tenant.Generation, Copy: "the row"))
            .Concat(files.Values.Where(f => f.OfHubs is not (TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared)).Select(f => (f.Id, f.Voice.Generation, Copy: "its file")))
            .Concat(known.Values.Where(k => k.State is not (TenantStates.Arriving or TenantStates.Refused or TenantStates.Deleted)).Select(k => (k.Id, k.Voice.Generation, Copy: "the last known list")));
        var missing = alive.Where(a => arrivals.Contains((a.Id, a.Generation))).Select(a => (a.Id, a.Copy, Why: MoveWitness.LivesWithoutTaken(a.Id, a.Generation, false, true, moves))).Where(m => m.Why is not null).Select(m => $"{m.Id}: {m.Copy}: {m.Why}")
            .Concat(rows.Values.Select(r => (r.Tenant.Id, Why: MoveWitness.Lacks(r.Tenant, moves))).Where(m => m.Why is not null).Select(m => $"{m.Id}: {m.Why}"))
            .Concat(files.Values.Select(f => (f.Id, Why: Missing(f, moves))).Where(m => m.Why is not null).Select(m => $"{m.Id}: {m.Why}"))
            .Concat(known.Values.Select(k => (k.Id, Why: Missing(k, moves))).Where(m => m.Why is not null).Select(m => $"{m.Id}: the last known list says {m.Why}"))
            .Concat(sources.Removals.Where(r => r.Offboard).Select(r => TenantFile.Parse($"tenants/{r.TenantId}.yaml", r.File))
                .Select(f => (f.Id, Why: MoveWitness.LivesWithoutTaken(f.Id, f.Voice.Generation, false, f.CameHere, moves))).Where(m => m.Why is not null).Select(m => $"{m.Id}: its offboarding commit: {m.Why}"))
            .Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            throw new RecoveryRefusedException($"the record store of {moves.Hub} is not whole, or not this hub's. It lacks what others know: {string.Join("; ", missing)}. {MoveWitness.WayOut}");
        }
        Dictionary<string, MoveState> states;
        try
        {
            states = moves.Records.Select(r => r.Tenant).Distinct(StringComparer.Ordinal).Select(id => (Id: id, State: moves.Of(id))).Where(m => m.State is not null)
                .ToDictionary(m => m.Id, m => m.State!, StringComparer.Ordinal);
        }
        catch (MoveRefusedException e)
        {
            throw new RecoveryRefusedException(e.Message);
        }
        // An id that left lives here again only as an arrival. A copy that knows a later life shows that its records are lost,
        // and nobody can tell then where that life went.
        foreach (var (id, state) in states.Where(s => s.Value.To is MovedTo.Elsewhere or MovedTo.Taken).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var lives = new (string Copy, int? Generation)[]
            {
                ("registry", rows.GetValueOrDefault(id)?.Tenant is { State: not (TenantStates.Arriving or TenantStates.Refused) } t ? t.Generation : null),
                ("file", files.GetValueOrDefault(id) is { OfHubs: not (TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared) } f ? f.Voice.Generation : null),
                ("offboarding commit", offboards.GetValueOrDefault(id)?.Voice.Generation),
                ("last known list", known.GetValueOrDefault(id) is { State: not (TenantStates.Arriving or TenantStates.Refused) } k ? k.Voice.Generation : null),
                ("cluster", sources.Clusters.Values.OfType<ClusterSnapshot>().Select(c => c.Tenants.GetValueOrDefault(id)?.Voice.Generation).Max()),
            };
            if (lives.Where(l => l.Generation > state.Here && !moves.Has(id, l.Generation.Value, RecordKinds.Arrival)).Select(l => $"{l.Copy} {l.Generation}").ToList() is { Count: > 0 } later)
            {
                throw new RecoveryRefusedException($"the record store of {moves.Hub} is not whole: {id} departed from here as generation {state.Here}, a later one is known ({string.Join(", ", later)}), and no `arrival` of it is there. {MoveWitness.WayOut}");
            }
        }
        return states;
    }

    /// <summary>
    /// What a tenant file says of a move is written after the record is stored: `departed` after the departure, `arriving` after
    /// the arrival, a file without a word but with a chart after `taken`.
    /// </summary>
    private static string? Missing(TenantFile f, MovesRead moves) => f.OfHubs switch
    {
        TenantStates.Departed when !MoveWitness.HasLeft(f.Id, moves, f.Voice.Generation) => "its file says `departed`, which is written after the `departure` is stored",
        TenantStates.Arriving when !moves.Has(f.Id, f.Voice.Generation, RecordKinds.Arrival) => "its file says `arriving`, which is written after the `arrival` is stored",
        TenantStates.Arriving when f.CopiedStop is { } stop && !moves.Records.Any(r => r.Tenant == f.Id && r.Generation == f.Voice.Generation && r.MadeIn == MadeIn.Stop(stop)) => $"its file names the files of stop {stop}, and their `copied` is not there",
        TenantStates.Refused when f.CameHere && !moves.Has(f.Id, f.Voice.Generation, RecordKinds.Arrival) => "its file says `refused` with a chart, which only an arrival has whose `arrival` was stored",
        _ when f.OldCopy && !f.CameHere && !MoveWitness.HasLeft(f.Id, moves) => "its file says that an old copy is here, and no `departure` of it is there",
        _ when f.Arrival is { } arrival && !moves.Has(f.Id, arrival, RecordKinds.Arrival) => $"its file names the `arrival` for generation {arrival}",
        _ => MoveWitness.LivesWithoutTaken(f.Id, f.Voice.Generation, f.OfHubs is TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared, f.CameHere, moves) is { } lives ? $"its file: {lives}" : null,
    };

    private static string? Missing(KnownTenant k, MovesRead moves) =>
        (k.Departed == true || k.State == TenantStates.Departed) && !MoveWitness.HasLeft(k.Id, moves, k.State is TenantStates.Departed || (k.State == TenantStates.Deleting && k.Departed == true) ? k.Voice.Generation : null) ? $"that it has departed, {k.State}/{k.Voice.Generation}"
        : k.State == TenantStates.Departing && !moves.Records.Any(r => r.Tenant == k.Id && r.Kind == RecordKinds.Arrival && r.Source == moves.Hub) ? "that it was stopped for an `arrival`"
        : MoveWitness.LivesWithoutTaken(k.Id, k.Voice.Generation, k.State is TenantStates.Arriving or TenantStates.Refused, false, moves) is { } lives ? $"{k.State}: {lives}" : null;

    /// <summary>
    /// A state of a move that the row has and no record says yet, because the service was killed before it stored it:
    /// the row stays as it is, closed, and the same call takes it up again.
    /// </summary>
    private static Tenant? Unsaid(Tenant? row, MoveState? move) => row?.HubMove is { Stored: false } m && row.State switch
    {
        TenantStates.Departed => move is null || move.Generation < m.HubGeneration,
        TenantStates.Arriving when !m.Accepted => move is null || move.Generation < row.Generation,
        // Accepted, and killed before `taken` was stored: it never opened. The acceptance goes on, and no refusal deletes the copy.
        TenantStates.Arriving => move is { To: MovedTo.Arriving, Departure: not null } && move.Generation == row.Generation,
        TenantStates.Refused => move is null || move.Generation < row.Generation || (move.Generation == row.Generation && move.To == MovedTo.Arriving),
        _ => false,
    } ? row : null;

    /// <summary>The generation of an arrival that was only prepared, when the registry does not have it: Git or the last known list still shows it.</summary>
    private static int? NeverMade(string id, RegistryRow? row, TenantFile? file, KnownTenant? known, MovesRead? moves, IReadOnlyDictionary<string, ClusterSnapshot?> clusters)
    {
        var shown = new[]
        {
            file?.OfHubs is TenantRules.Prepared or TenantStates.Refused ? file.Voice.Generation : 0,
            known?.State is TenantStates.Arriving or TenantStates.Refused ? known.Voice.Generation : 0,
        }.Max();
        // Something of that generation is on a cluster: then an `arrival` was signed, and more than a key pair was made.
        var made = clusters.Values.OfType<ClusterSnapshot>().Any(c => c.Tenants.GetValueOrDefault(id) is { } there && (there.Voice.Generation is null || there.Voice.Generation == shown));
        return !made && shown > (row?.Tenant.Generation ?? 0) && moves is not null && !moves.Records.Any(r => r.Tenant == id && r.Generation == shown) ? shown : null;
    }

    /// <summary>Annex H of the platform recovery: what the records decide before the table does.</summary>
    private static Verdict OfMoves(Verdict verdict, Tenant? unsaid, MoveState? move, IReadOnlySet<int> ended)
    {
        Verdict Is(VerdictKind kind, int generation, string why) => new(kind, generation, [.. verdict.Reasons, why]);
        if (unsaid is not null)
        {
            return Is(unsaid.State switch { TenantStates.Departed => VerdictKind.Departed, TenantStates.Refused => VerdictKind.Refused, _ => VerdictKind.Arriving }, unsaid.Generation,
                $"the row is {unsaid.State} and its record is not stored yet: it stays so, closed, and the same call goes on");
        }
        // The copies may still speak of a return that this hub refused: that is no later life. Another higher one stays, and closes.
        var left = move is null || ended.Contains(verdict.Generation) ? move?.Here ?? 0 : Math.Max(verdict.Generation, move.Here);
        var there = move is null ? "" : $"{move.Said.Name} in this hub's store";
        return move?.To switch
        {
            // A purge that ended here is known from the offboarding commit. The id has left all the same.
            MovedTo.Elsewhere or MovedTo.Taken when verdict.Kind == VerdictKind.Deleted => Is(VerdictKind.Deleted, verdict.Generation, $"{there}: the id has departed to {move.Hub}, and is never onboarded here as new"),
            MovedTo.Taken => Is(VerdictKind.Departed, left, $"{there}, and `taken` of {move.Hub}: closed for ever, whatever a later generation says; its copy may be purged when two people ask for it"),
            MovedTo.Elsewhere => Is(VerdictKind.Departed, left, $"{there}, and no answer: the tenant is or may be at {move.Hub}, and the copy here may be the only one"),
            MovedTo.Arriving => Is(VerdictKind.Arriving, move.Generation, $"{there}: it was arriving from {move.Hub}, which may have it open. The move is taken up from the records, or ended with a refusal"),
            MovedTo.Refused => Is(VerdictKind.Refused, move.Generation, $"{there}: that arrival has ended; its copy is deleted, and it is neither accepted nor opened"),
            MovedTo.Back or MovedTo.Here when move.Closed != ClosedMarks.None && verdict.Kind is VerdictKind.Suspended or VerdictKind.Held && verdict.Generation == move.Here =>
                Is(verdict.Kind, verdict.Generation, $"{(move.To == MovedTo.Back ? $"it came back from {move.Hub}" : $"it came from {move.Hub}")}, and {Marks(move)}"),
            MovedTo.Back when verdict.Kind == VerdictKind.Suspended && verdict.Generation == move.Here => Is(verdict.Kind, verdict.Generation, $"it came back from {move.Hub} with a refusal: suspended until a person resumes it"),
            _ => verdict,
        };
    }

    /// <summary>Which records carry an order to close, for the people who sign the list.</summary>
    private static string Marks(MoveState move) => string.Join(" and ", new[] { move.Departure, move.Answer }.OfType<MoveRecord>().Where(r => r.Closed != ClosedMarks.None)
        .Select(r => $"its `{r.Kind}` says `closed: {r.Closed}`").DefaultIfEmpty($"another move of the same generation carried `closed: {move.Closed}`"))
        + (move.Closed == ClosedMarks.Offboarding ? ": the offboarding waits for a person" : ": suspended until a person opens it");

    /// <summary>
    /// What the row holds of moves after the recovery. Every tenant that is in one is marked closed, so that a later
    /// record carries that. Whether the id has departed comes from the records; a row of any generation adds to it, and never takes it away.
    /// </summary>
    private static HubMove? HubMoveOf(Verdict verdict, Tenant? unsaid, MoveState? move, Tenant? row)
    {
        string Mark(string said) => ClosedMarks.Highest(ClosedMarks.Highest(ClosedMarks.Highest(row?.HubMove?.Mark ?? ClosedMarks.None, said), move?.Closed ?? ClosedMarks.None), ClosedMarks.Suspended);
        if (unsaid is not null)
        {
            var waits = unsaid.HubMove! with { Mark = Mark(ClosedMarks.None) };
            // Nothing that was seen gone counts: the shared server and OpenBao may be from before it went. So it is removed, and seen
            // gone, again, before `refused` or `arrival` is signed. An `arrival` in the store says that a database was made for it.
            var made = move is { To: MovedTo.Arriving } && move.Generation == unsaid.Generation ? move.Build : null;
            return unsaid.State switch
            {
                TenantStates.Refused => waits with { Build = made ?? waits.Build, OldCopy = made is not null || waits.OldCopy || waits.Build is not null || waits.Before is not null, ArrivalGone = false },
                // Its `arrival` is not stored: it is said again once the copy of the life before is seen gone.
                TenantStates.Arriving when waits is { Accepted: false, Before: not null } => waits with { OldCopy = true, Paper = null },
                _ => waits,
            };
        }
        // The numbers and the build of a generation belong to that one. That the id has departed does not.
        var sameLife = row?.Generation == verdict.Generation;
        var rest = (sameLife ? row!.HubMove?.Rest() : null) ?? new HubMove { HasDeparted = row?.HubMove?.HasDeparted ?? false };
        rest = rest with { HasDeparted = move?.To is not (MovedTo.Here or MovedTo.Back) && (rest.HasDeparted || move?.HasDeparted == true) };
        // The number of the stop from which it came back: a row that lacks it is older than that.
        if (move?.To == MovedTo.Back && move.Here == verdict.Generation)
        {
            rest = rest with { Stop = Math.Max(rest.Stop, move.LastStop) };
        }
        // The build and the files with which it came stay in its file, for the first release here and for an acceptance that has not run.
        HubMove Came(HubMove m) => move?.To == MovedTo.Here && move.Here == verdict.Generation ? m with { Build = m.Build ?? move.Departure!.Build, Copied = move.Departure!.Result, CopiedStop = move.CopiedStop, Left = move.Left,
            // Whether the Job of its acceptance has succeeded, only a row of this life can say. If it has, another one touches nothing.
            Accepting = !sameLife || TenantStates.IsOfMove(row!.State) || m.Accepting } : m;
        switch (verdict.Kind)
        {
            case VerdictKind.Departed:
                return rest with
                {
                    Stop = Math.Max(1, Math.Max(rest.Stop, move!.LastStop)), Mark = Mark(move.Said.Closed), Hub = move.Hub, HubGeneration = move.Generation, Paper = move.Said.Render(),
                    Stored = true, Taken = move.To == MovedTo.Taken, HasDeparted = true,
                    // What two people and the cluster settled about this very copy.
                    // A row of a return, which ended, has it in what it says of the life before.
                    PurgeAfter = row?.HubMove is not { } left ? null
                        : row.State == TenantStates.Departed && left.HubGeneration == move.Generation ? left.PurgeAfter
                        : left.Before is { } before && before.HubGeneration == move.Generation ? before.PurgeAfter : null,
                    CopyGone = row is { State: TenantStates.Departed, HubMove: { CopyGone: true } gone } && gone.HubGeneration == move.Generation,
                };
            case VerdictKind.Refused:
                return rest with { Hub = move!.Hub, HubGeneration = move.Left, Build = move.Build, Paper = move.Said.Render(), Stored = true, Mark = Mark(move.Said.Closed),
                    // The shared server may be from before its removal, so it is removed again.
                    OldCopy = move.Build is not null };
            case VerdictKind.Arriving:
                // A row of this arrival knows more than its record: the files that it uses. Whether it was accepted does not count without `taken`.
                var arriving = row is { State: TenantStates.Arriving } && row.Generation == move!.Generation ? row.HubMove! : rest with { Hub = move!.Hub, HubGeneration = move.Left, Build = move.Said.Build };
                if (arriving.Before is null && move.Before is { } earlier)
                {
                    // It had departed from here, and is departed again if this arrival is refused. The date of the purge is not in the records.
                    arriving = arriving with { Before = new DepartedBefore(earlier.Here, earlier.Hub, earlier.Generation, earlier.Said.Render(), Math.Max(1, earlier.LastStop), Mark(earlier.Said.Closed), null) };
                }
                return arriving with { Paper = move.Said.Render(), Stored = true, Accepted = false, Mark = Mark(move.Departure?.Closed ?? ClosedMarks.None), HasDeparted = rest.HasDeparted };
            case VerdictKind.Suspended or VerdictKind.Held:
                // Who resumes it sees that somebody ordered it closed, and how.
                rest = rest with { Mark = ClosedMarks.Highest(row?.Generation == verdict.Generation ? row.HubMove?.Mark ?? ClosedMarks.None : ClosedMarks.None, move is { IsNotHere: false } && move.Here == verdict.Generation ? move.Closed : ClosedMarks.None) };
                rest = Came(rest);
                return rest == new HubMove() ? null : rest;
            default:
                rest = Came(rest);
                return rest == new HubMove() ? null : rest;
        }
    }

    /// <summary>What a row says. A suspension with a purge that waits says "purge", as the last known list made from this row does.</summary>
    internal static Voice VoiceOf(RegistryRow row)
    {
        var says = Read.Of(row.Tenant.State) ?? throw new RecoveryRefusedException($"registry, {row.Tenant.Id}: unknown state");
        return new Voice(Copies.Registry, row.Tenant.Generation, row.PurgeWaits && says < Closedness.Purge ? Closedness.Purge
            : row.DataGone is not null && says < Closedness.Suspended ? Closedness.Suspended : says);
    }

    private static List<Said> CopiesOf(RegistryRow? row, TenantFile? file, TenantFile? offboard, KnownTenant? known, MoveState? move, MovesRead? records)
    {
        var said = new List<Said>();
        if (row?.Tenant is { } t)
        {
            said.Add(new Said(Copies.Registry, "registry", t.Generation, new TenantSettings(t.Env, t.Tier, t.Class, t.Cluster, t.Ring, t.MovePhase), t.State == TenantStates.Migrating));
        }
        if (file is not null)
        {
            said.Add(new Said(Copies.File, "file", file.Voice.Generation, file.Settings));
        }
        if (offboard is not null)
        {
            said.Add(new Said(Copies.Offboard, null, offboard.Voice.Generation, offboard.Settings));
        }
        if (known is not null)
        {
            said.Add(new Said(Copies.List, "list", known.Voice.Generation, known.Settings, known.Migrating));
        }
        // Where only the records know this generation. A cluster is on none of them: it is the one of the tenant's last life here,
        // or where the settings place such a tenant now.
        if (move is not null && said.All(s => s.Generation != move.Here))
        {
            var tier = move.Departure?.Tier ?? Tiers.Standard;
            said.Add(new Said(Copies.Records, null, move.Here, new TenantSettings(move.Said.Env, tier, move.Departure?.Class ?? TenantClasses.Customer,
                said.OrderByDescending(s => s.Generation).Select(s => s.Settings.Cluster).FirstOrDefault(c => c is not null) ?? records!.Placement.ClusterFor(tier, move.Said.Tenant), move.Departure?.Ring)));
        }
        return said;
    }

    private static Entry EntryOf(string id, RecoverySources sources, DateTimeOffset madeAt, RegistryRow? row, TenantFile? file, TenantFile? offboard,
        KnownTenant? known, List<Said> said, MoveState? move)
    {
        var incident = sources.Incident;
        var notes = new List<string>();
        var opening = incident.OpeningOf(id);
        var voices = new List<Voice>();
        if (row is not null)
        {
            voices.Add(VoiceOf(row));
        }
        if (file is not null)
        {
            voices.Add(file.Voice);
        }
        var unsaid = Unsaid(row?.Tenant, move);
        int? givenUp = null;
        if (unsaid is null && NeverMade(id, row, file, known, sources.Moves, sources.Clusters) is { } never)
        {
            givenUp = never;
            // Only a key pair was ever made for it. Taken for a suspended tenant, a resume would open an empty one.
            voices.RemoveAll(v => v.Source == Copies.File);
            if (move is null)
            {
                voices.Add(new Voice(Copies.File, never, Closedness.Deleted));
            }
            notes.Add($"generation {never} was only prepared here, and no `arrival` of it is in the store: nothing of the tenant was made, and it is given up");
        }
        if (offboard is not null)
        {
            voices.Add(new Voice(Copies.Offboard, offboard.Voice.Generation, Closedness.Deleted));
        }
        if (known is not null && known.Voice.Generation != givenUp)
        {
            voices.Add(known.Voice);
        }
        var gone = file is not null ? null : sources.Removals.Where(r => r.TenantId == id && !r.Offboard)
            .Select(r => (r.Commit, TenantFile.Parse($"tenants/{id}.yaml", r.File).Voice))
            .OrderByDescending(r => r.Voice.Generation).ThenByDescending(r => r.Voice.Says).Cast<(string Commit, Voice Voice)?>().FirstOrDefault();
        if (gone is { Voice: var last })
        {
            // The removal says nothing; what the file said before it still closes. An active one of a later
            // generation than the offboarded one was not offboarded: a person looks before it counts as deleted.
            notes.Add($"its file was removed by commit {gone.Value.Commit}, which is not an offboarding; before that it said {Judgement.Text(last.Says)}/{last.Generation}");
            if (last.Says > Closedness.Active || last.Generation > offboard?.Voice.Generation)
            {
                voices.Add(last with { Source = Copies.Removed, Says = last.Says > Closedness.Active ? last.Says : Closedness.Suspended });
            }
        }
        var place = OnClusters(id, sources.Clusters, said, incident.SettingsOrder(id));
        var (lost, onCluster) = (place.Lost, place.Voice);
        notes.AddRange(place.Notes);
        if (place.Found is not null)
        {
            said = [.. said, place.Found];
        }
        // What the records say, before the table: a closing of the generation that they name. After `taken` by this hub
        // the table decides, unless nobody but the record knows the generation.
        // An order that any record of the move carries closes in every case: an offboarding waits for a person, as after
        // any recovery, and is never left as a suspension that one person could lift.
        if (move is not null && (move.To != MovedTo.Here || move.Closed != ClosedMarks.None || (voices.All(v => v.Generation != move.Here) && onCluster?.Generation != move.Here)))
        {
            voices.Add(new Voice(Copies.Records, move.Here, move.Closed == ClosedMarks.Offboarding ? Closedness.Purge : Closedness.Suspended));
        }
        var generations = voices.Select(v => v.Generation).Concat(onCluster?.Generation is { } onIt ? [onIt] : []).ToHashSet();
        var closings = incident.Closings(id, generations);
        // Who recorded the restore of a tenant does not open it. The incident file is written by hand and cannot
        // say who wrote an order, so after a restore none opens: only the resume of a person who signs in.
        string? afterRestore = null;
        if (opening is not null && row?.Tenant.Generation == opening.Generation && row.Data.RestoredBy.Count > 0)
        {
            afterRestore = $"the opening by {opening.By} does not count: {string.Join(" and ", row.Data.RestoredBy.Order(StringComparer.Ordinal))} recorded the restore, and only the resume of another person opens the tenant";
            opening = null;
        }
        string? opensNothing = null;
        if (opening is not null && (unsaid is not null || (move is not null && (move.IsNotHere || (move.To == MovedTo.Back && opening.Generation == move.Here)))))
        {
            opensNothing = $"the opening by {opening.By} does not count: {(move?.To == MovedTo.Back ? "the tenant came back from another hub, and only the resume of a person who signs in opens it" : "the tenant may be open at another hub")}";
            opening = null;
        }
        var verdict = Judgement.Of(new TenantVoices([.. voices, .. closings], lost, onCluster, opening));
        verdict = OfMoves(verdict, unsaid, move, sources.Moves?.Records.Where(r => r.Tenant == id && r.Kind == RecordKinds.Refused && r.Target == sources.Moves.Hub).Select(r => r.Generation).ToHashSet() ?? []);
        if (opensNothing is not null)
        {
            verdict = verdict with { Reasons = [.. verdict.Reasons, opensNothing] };
        }
        if (afterRestore is not null)
        {
            verdict = verdict with { Reasons = [.. verdict.Reasons, afterRestore] };
        }
        var generation = verdict.Generation;
        var copies = new[] { Copies.Registry, Copies.File, Copies.Removed, Copies.Offboard, Copies.List, Copies.Records }
            .Select(name => (Name: name, Voice: voices.FirstOrDefault(v => v.Source == name)))
            .Where(c => c.Name is not (Copies.Offboard or Copies.Removed or Copies.Records) || c.Voice is not null)
            .Select(c => c.Voice is { } v ? Judgement.Text(v) : $"{c.Name} none")
            .Append(lost ? "cluster lost" : onCluster is null ? "cluster absent"
                : onCluster.Generation is { } g ? Judgement.Text(new Voice(Copies.Cluster, g, onCluster.Says!.Value)) : "cluster has something of it that does not say its generation")
            .Concat(closings.Select(Judgement.Text))
            .ToList();
        var oldKeys = OldKeys(row, verdict, incident.Incident);
        if (verdict.Kind == VerdictKind.Deleted && oldKeys.Count == 0 && !sources.Restored.OneMoment())
        {
            notes.Add($"its keys are not listed: if OpenBao is older than the registry they may be back, under the name tenant-{id}");
        }

        Entry Unwritten(string? undecided) => new(id, verdict, copies, row, null, null, null, oldKeys, notes, undecided);
        if (verdict.Kind == VerdictKind.Unknown)
        {
            return Unwritten(null);
        }
        if (generations.Count > 0 && incident.Unfitting(id, generation, generations) is { } unfitting)
        {
            return Unwritten($"the {unfitting.Order} by {unfitting.By} names generation {unfitting.Generation}, "
                + (generations.Contains(unfitting.Generation) ? $"and generation {generation} is the one that counts" : "which no copy and no cluster knows")
                + ": name the right generation in the incident file, with suspend, purge or open");
        }
        var settings = SettingsOf(verdict, said, incident.SettingsFrom(id, generation), notes, out var unsettled);
        unsettled ??= place.Elsewhere;
        // An arrival is never generation 1. A later one that no copy but the cluster has may be a refused or half arrival, and a
        // person who resumes it would open what is alive at the other hub.
        // Before `arrival` is stored nothing is made on a cluster but a key pair, whichever copy says so.
        HashSet<string> arriving = [.. new[] { row?.Tenant is { State: TenantStates.Arriving or TenantStates.Refused } ? Copies.Registry : null, file?.OfHubs is TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared ? Copies.File : null, known?.State is TenantStates.Arriving or TenantStates.Refused ? Copies.List : null }.OfType<string>()];
        if (sources.Moves is { } read && generation > 1 && onCluster?.Generation == generation && verdict.Kind is VerdictKind.Open or VerdictKind.Suspended or VerdictKind.Held or VerdictKind.Arriving or VerdictKind.Refused && voices.Where(v => v.Generation == generation).All(v => arriving.Contains(v.Source))
            && !read.Records.Any(r => r.Tenant == id && r.Generation == generation && r.Target == read.Hub))
        {
            if (voices.FirstOrDefault(v => v.Generation == generation) is { } coming)
            {
                // Its namespace is made after the `arrival` is stored. It may have been accepted since, and live here.
                unsettled ??= $"the {coming.Source} says that generation {generation} was arriving, its cluster has it, and no record of it is here: it may live here since. Ask the other hub for {id}/{generation}/arrival and every later one, and bring them into this store";
            }
            else if (incident.KnowsOfNoMove(id, generation) is { } asked)
            {
                notes.Add($"only its cluster knows generation {generation}, and {asked} says that it came by no move");
            }
            else
            {
                unsettled ??= $"only its cluster knows generation {generation}, and nobody can tell whether it came from another hub. Ask there: if there is an `arrival` {id}/{generation}, bring it into this store; if not, a person says so by name, order `{IncidentOrder.NoMove}` in the incident file";
            }
        }
        if (unsettled is not null)
        {
            return Unwritten(unsettled);
        }

        var same = row?.Tenant.Generation == generation ? row : null;
        var listed = known?.Voice.Generation == generation ? known : null;
        DateTimeOffset? date = null;
        if (verdict.Kind == VerdictKind.Held)
        {
            // The dates that any copy has for the purge of this generation. The latest: a confirmation never brings a purge forward.
            date = new[] { same?.PurgeDate, same?.Tenant.PurgeNotBefore, listed?.PurgeNotBefore }.Max();
            notes.Add("its keys stay until the purge is confirmed");
            if (same?.Tenant.PurgeWithdrawalBy is { } asked)
            {
                notes.Add($"{asked} asked to withdraw the purge: it is not confirmed before a second person answers that");
            }
        }
        // A lost cluster took the databases with it, whatever the tenant's state. A restore that was recorded
        // after this incident marked the tenant answers this loss, and no other.
        // An arrival has no data of its own yet: it ends, and is prepared again.
        var ofNoData = verdict.Kind is VerdictKind.Deleted or VerdictKind.Arriving or VerdictKind.Refused;
        var lostWith = place.OnNoLivingCluster && sources.Clusters[settings.Cluster!] is null && !ofNoData ? settings.Cluster : null;
        var answered = same?.Data.RestoredIn.Contains(incident.Incident) == true;
        var mark = MarkOf(id, generation, row, known, sources.Known?.MadeAt, incident);
        var onOwn = OwnOn(id, sources.Clusters, settings);
        var (data, evidence) = ofNoData ? (null, null)
            : lostWith is not null && !answered ? (TenantData.Gone, $"its cluster {lostWith} is declared lost")
            : mark.Data is not null ? mark
            : answered && !(onOwn?.Database == TenantData.Gone && settings.Tier == Tiers.Standard) ? (null, "its restore was recorded in this incident")
            : verdict.Kind == VerdictKind.Held || onOwn is not { HasNamespace: true } ? DataOf(id, generation, incident, settings, onOwn)
            : LivingDataOf(id, generation, incident, settings, onOwn, notes);
        if (verdict.Kind == VerdictKind.Open && data is not null)
        {
            verdict = new Verdict(VerdictKind.Suspended, generation, [.. verdict.Reasons, "closed: without its data a tenant is opened only after the restore of ADR 0016 is recorded"]);
        }
        var displayName = same?.Tenant.DisplayName ?? listed?.DisplayName;
        if (displayName is null)
        {
            displayName = id;
            notes.Add("display name unknown: the id stands for it");
        }

        // What the row says was applied is as old as its backup. A suspension is still applied only where the file
        // that it was applied from stays, and the living cluster says it too; an open tenant only where its file stays.
        var before = sources.Head.Files.GetValueOrDefault($"tenants/{id}.yaml");
        bool Stays(Tenant t) => before == GitCliWriter.Render(OutboxProcessor.SpecOf(t));
        bool applied(Tenant t) => verdict.Kind == VerdictKind.Open ? t.State is not (TenantStates.Ready or TenantStates.Failed) || Stays(t)
            : t.SuspensionAppliedAt is null || (Stays(t) && onCluster is { Says: Closedness.Suspended } && onCluster.Generation == generation);
        var knewOfThePurge = voices.Concat(closings).Where(v => v.Generation == generation && v.Says >= Closedness.Purge).Select(Judgement.Text)
            .DefaultIfEmpty(Judgement.Text(new Voice(Copies.Cluster, generation, Closedness.Purge)));
        var wanted = Wanted(id, displayName, verdict, settings, same, applied, date, data, madeAt, $"{incident.Incident}: {string.Join(", ", knewOfThePurge)}", HubMoveOf(verdict, unsaid, move, row?.Tenant));
        // The loss is recorded also where the row has the mark already: a restore is the answer to a recorded loss.
        var kind = EventOf(verdict, same, wanted)
            ?? (lostWith is not null && !answered && !same!.Data.MarkedIn.Contains(incident.Incident) ? EventKinds.DataLost : null)
            ?? (row!.Waiting.Count > 0 ? EventKinds.OutboxClosed : null);
        var detail = new JsonObject { ["incident"] = incident.Incident, ["reason"] = string.Join("; ", verdict.Reasons) };
        if (row is not null)
        {
            detail["from"] = $"{row.Tenant.State}/{row.Tenant.Generation}";
        }
        if (wanted.PurgeNotBefore is { } notBefore)
        {
            detail["purgeNotBefore"] = notBefore.ToString("O", CultureInfo.InvariantCulture);
        }
        if (wanted.DataGone is not null && verdict.Kind != VerdictKind.Deleted)
        {
            detail["data"] = $"{wanted.DataGone}: {evidence}";
        }
        if (NewOldKeys(row, verdict) is { } keys)
        {
            detail["oldKeysOfGeneration"] = keys;
        }

        var content = verdict.Kind == VerdictKind.Deleted ? null : GitCliWriter.Render(OutboxProcessor.SpecOf(wanted));
        return new Entry(id, verdict, copies, row, kind is null ? null : new RowChange(wanted, kind, detail),
            before == content ? null : new FileChange(id, before, content), wanted, oldKeys, notes, null)
        {
            Data = verdict.Kind == VerdictKind.Held || data is not null ? DataText(data, evidence!) : null,
        };
    }

    private static string DataText(string? data, string evidence) => data switch
    {
        TenantData.Gone => $"gone, only the restore of ADR 0016 brings it back ({evidence}); a database that is there now may be an empty one",
        TenantData.Unknown => $"not known ({evidence}): it counts as gone until a person has looked at the database and says so by name, order `data-there` in the incident file",
        _ => $"there ({evidence})",
    };

    /// <summary>
    /// What the registry and the last known list say of the data of one generation; the worse of the two. A
    /// person who looked answers a doubt, and not a mark that says gone: that takes a recorded restore.
    /// </summary>
    private static (string? Data, string? Evidence) MarkOf(string id, int generation, RegistryRow? row, KnownTenant? known, DateTimeOffset? listMadeAt, IncidentFile incident)
    {
        var marks = new[]
        {
            (Data: row?.Tenant.Generation == generation ? row.DataGone : null, Evidence: "the registry says so"),
            // A list from before a restore that the registry has does not know of it.
            (Data: known?.Voice.Generation == generation && !(row?.Tenant.Generation == generation && row.Data.RestoredAt > listMadeAt) ? known.DataGone : null, Evidence: "the last known list says so"),
        };
        if (marks.FirstOrDefault(m => m.Data == TenantData.Gone) is { Data: not null } gone)
        {
            return gone;
        }
        return marks.FirstOrDefault(m => m.Data is not null) is { Data: not null } doubt && incident.SawTheData(id, generation) is null ? doubt : (null, null);
    }

    /// <summary>
    /// What a living cluster shows of the database of a purge that is held, or of a tenant that is not there:
    /// purged after the last copy, or never applied. In doubt, gone.
    /// </summary>
    private static (string? Data, string? Evidence) DataOf(string id, int generation, IncidentFile incident, TenantSettings settings, ClusterTenant? cluster)
    {
        var saw = incident.SawTheData(id, generation);
        if (cluster?.Database == TenantData.Gone && settings.Tier == Tiers.Standard)
        {
            return (TenantData.Gone, "the cluster's Database object says that it was dropped");
        }
        if (saw is not null)
        {
            return (null, $"{saw} looked at it");
        }
        return settings.Tier == Tiers.Premium
            ? cluster?.OwnCluster == true ? (null, "its own database cluster is there") : (TenantData.Unknown, "its own database cluster was not found")
            : cluster?.Database == ClusterTenant.DataThere ? (null, "the cluster's Database object is applied")
            : (TenantData.Unknown, cluster is null ? "its cluster does not have it" : "the cluster's Database object is missing, or not applied yet");
    }

    /// <summary>
    /// For a tenant that no copy says is purged, and whose namespace is on its living cluster. A purge after the
    /// last copy leaves its trace here first: the database dropped, or no longer declared. One that is declared
    /// and not reported yet closes nobody, because an operator that lags would close every tenant.
    /// </summary>
    private static (string? Data, string? Evidence) LivingDataOf(string id, int generation, IncidentFile incident, TenantSettings settings, ClusterTenant cluster, List<string> notes)
    {
        // A tier change has the data in the source until its last phase: either of the two answers for them.
        if (settings.Move is not null && (cluster.OwnCluster || cluster is { DatabaseDeclared: true, Database: not TenantData.Gone }))
        {
            return (null, null);
        }
        if (settings.Tier != Tiers.Premium && cluster is { DatabaseDeclared: true, Database: null })
        {
            notes.Add("the cluster's Database object is there and not reported as applied: look at it");
            return (null, null);
        }
        var (data, evidence) = DataOf(id, generation, incident, settings, cluster);
        return data is null ? (null, null) : (data, evidence);
    }

    /// <summary>What the tenant's own cluster has of it.</summary>
    private static ClusterTenant? OwnOn(string id, IReadOnlyDictionary<string, ClusterSnapshot?> clusters, TenantSettings settings) =>
        settings.Cluster is { } name ? clusters.GetValueOrDefault(name)?.Tenants.GetValueOrDefault(id) : null;

    /// <summary>
    /// The tenant on the clusters. <paramref name="Lost"/>: every cluster that counts for it is declared lost,
    /// and none that lives has it. <paramref name="Elsewhere"/>: a living cluster has it that none of its
    /// copies names, or two have it, and nobody has said yet which copy counts.
    /// </summary>
    private sealed record Place(bool Lost, bool OnNoLivingCluster, ClusterVoice? Voice, Said? Found, string? Elsewhere, IReadOnlyList<string> Notes);

    private static Place OnClusters(string id, IReadOnlyDictionary<string, ClusterSnapshot?> clusters, List<Said> said, IncidentOrder? order)
    {
        var found = clusters.Values.OfType<ClusterSnapshot>().Where(c => c.Tenants.ContainsKey(id)).Select(c => (c.Name, Tenant: c.Tenants[id])).ToList();
        var notes = found.Any(f => f.Tenant.Ending) ? new[] { "something of it is being deleted on its cluster" } : [];
        // The copies of the newest generation say where it is; or the one copy that a person named.
        var newest = said.Count == 0 ? 0 : said.Max(s => s.Generation);
        var named = order is null ? null
            : order.From == "cluster" ? (found.Count == 1 ? found[0].Name : null)
            : said.FirstOrDefault(s => s.OrderName == order.From && s.Generation == order.Generation)?.Settings.Cluster;
        List<string> own = named is not null ? [named]
            : [.. said.Where(s => s.Generation == newest).Select(s => s.Settings.Cluster).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (found.Count == 0)
        {
            return new Place(own.Count > 0 && own.All(c => clusters[c] is null), true, null, null, null, notes);
        }
        var (name, tenant) = found[0];
        var says = found.Count == 1 && tenant.Voice.Generation is { } g
            ? new Said(Copies.Cluster, "cluster", g, new TenantSettings(tenant.Env, tenant.Tier, null, name, null))
            : null;
        return found.Count == 1 && (own.Count == 0 || own.Contains(name))
            ? new Place(false, false, tenant.Voice, says, null, notes)
            : new Place(false, false, new ClusterVoice(null, null), says,
                $"found on cluster {string.Join(" and ", found.Select(f => f.Name))}, and its copies name {(own.Count == 0 ? "no cluster" : string.Join(", ", own))}. A person names the copy that counts: order `settings` in the incident file", notes);
    }

    /// <summary>
    /// Tier, move and place of the winning generation: the registry's, else the file's, the list's, the
    /// cluster's. When the copies differ, or a tier change was under way, a person names the copy that
    /// counts, with the order <c>settings</c>; until then nothing is written.
    /// </summary>
    private static TenantSettings SettingsOf(Verdict verdict, List<Said> said, string? from, List<string> notes, out string? undecided)
    {
        undecided = null;
        var speaking = said.Where(s => s.Generation == verdict.Generation).ToList();
        if (speaking.Count == 0 && said.Count > 0)
        {
            var newest = said.Max(s => s.Generation);
            speaking = said.Where(s => s.Generation == newest).ToList();
            notes.Add($"no copy has the settings of generation {verdict.Generation}: those of generation {newest} are used");
        }
        string? Differ(string what, Func<TenantSettings, string?> field)
        {
            var values = speaking.Where(s => field(s.Settings) is not null).Select(s => (s.Copy, Value: field(s.Settings)!)).ToList();
            return values.Select(v => v.Value).Distinct(StringComparer.Ordinal).Count() < 2 ? null
                : $"the copies differ in {what}: {string.Join(", ", values.Select(v => $"{v.Copy} {v.Value}"))}";
        }
        if (from is not null)
        {
            var chosen = speaking.FirstOrDefault(s => s.OrderName == from);
            if (chosen is null)
            {
                undecided = $"the incident file takes the settings from the {from}, which has none for generation {verdict.Generation}";
                return new TenantSettings(null, null, null, null, null);
            }
            speaking.Remove(chosen);
            speaking.Insert(0, chosen);
            notes.Add($"settings of the {chosen.Copy}, by name in the incident file");
        }
        else if (verdict.Kind != VerdictKind.Deleted)
        {
            undecided = Differ("tier", s => s.Tier) ?? Differ("cluster", s => s.Cluster) ?? Differ("environment", s => s.Env) ?? Differ("class", s => s.Class)
                ?? (speaking.Any(s => s.Moving || s.Settings.Move is not null) ? "a tier change is under way" : null);
            if (undecided is not null)
            {
                undecided += ". A person names the copy that counts: order `settings` in the incident file";
            }
            if (Differ("ring", s => s.Ring) is { } ring)
            {
                notes.Add($"{ring}; the first one is kept");
            }
        }
        string? First(Func<TenantSettings, string?> field) => speaking.Select(s => field(s.Settings)).FirstOrDefault(v => v is not null);
        var (env, tier, cluster) = (First(s => s.Env), First(s => s.Tier), First(s => s.Cluster));
        if (env is null || tier is null || cluster is null)
        {
            undecided ??= "no copy says its environment, tier and cluster: is the name in the incident file right?";
            return new TenantSettings(null, null, null, null, null);
        }
        var tenantClass = First(s => s.Class);
        if (tenantClass is null)
        {
            tenantClass = TenantClasses.Customer;
            notes.Add("class unknown: customer is taken");
        }
        // The move is of the copy that counts, never of another one.
        return new TenantSettings(env, tier, tenantClass, cluster, First(s => s.Ring) ?? Rings.Default(tenantClass, tier),
            verdict.Kind == VerdictKind.Deleted ? null : speaking[0].Settings.Move);
    }

    /// <summary>The row as it has to be; the one that was read, the same object, if that is as wanted already.</summary>
    private static Tenant Wanted(string id, string displayName, Verdict verdict, TenantSettings s, RegistryRow? same, Func<Tenant, bool> applied, DateTimeOffset? purgeNotBefore, string? data, DateTimeOffset madeAt, string purgeReason, HubMove? hubMove)
    {
        var held = verdict.Kind == VerdictKind.Held;
        var state = verdict.Kind switch
        {
            VerdictKind.Suspended or VerdictKind.Held => TenantStates.Suspended,
            VerdictKind.Deleted => TenantStates.Deleted,
            VerdictKind.Departed => TenantStates.Departed,
            VerdictKind.Arriving => TenantStates.Arriving,
            VerdictKind.Refused => TenantStates.Refused,
            _ => s.Move is null ? TenantStates.Provisioning : TenantStates.Migrating,
        };
        var wanted = new Tenant(id, displayName, s.Env!, s.Tier!, s.Cluster!, state, verdict.Generation, madeAt, s.Move)
        {
            Class = s.Class!,
            Ring = s.Ring!,
            HeldPurge = held ? same?.Tenant.HeldPurge ?? new HeldPurge(verdict.Generation, madeAt, purgeReason) : null,
            PurgeNotBefore = purgeNotBefore,
            PurgeWithdrawalBy = held ? same?.Tenant.PurgeWithdrawalBy : null,
            DataGone = data,
            HubMove = hubMove,
        };
        if (same?.Tenant is not { } now)
        {
            return wanted;
        }
        // A state of a move is that very state. In every other the row keeps what a move left, and it has to say the same of the id.
        var sameMove = TenantStates.IsOfMove(state) || TenantStates.IsOfMove(now.State) ? now.State == state && now.HubMove == wanted.HubMove
            : Lasting(now.HubMove) == Lasting(wanted.HubMove);
        var asWanted = sameMove && Read.Of(now.State) == Read.Of(state) && (verdict.Kind == VerdictKind.Deleted || applied(now)) && now.PurgeAfter is null && now.HeldPurge == wanted.HeldPurge
            && now.PurgeNotBefore == wanted.PurgeNotBefore && now.PurgeWithdrawalBy == wanted.PurgeWithdrawalBy
            && (verdict.Kind == VerdictKind.Deleted
                || (now.DataGone == wanted.DataGone && (now.Env, now.Tier, now.Class, now.Cluster, now.Ring, now.MovePhase) == (wanted.Env, wanted.Tier, wanted.Class, wanted.Cluster, wanted.Ring, wanted.MovePhase)));
        return asWanted ? now : wanted;
    }

    private static (bool, string, string?, string?, int?, bool) Lasting(HubMove? move) =>
        (move?.HasDeparted ?? false, move?.Mark ?? ClosedMarks.None, move?.Build, move?.Copied, move?.CopiedStop, move?.Accepting ?? false);

    /// <summary>The event that goes with the row; null when the row, and who suspended it, are already as wanted.</summary>
    private static string? EventOf(Verdict verdict, RegistryRow? same, Tenant wanted)
    {
        // A held row refuses the ordinary resume by its mark; an ordinary suspension needs the event that lets it be lifted.
        var liftable = verdict.Kind != VerdictKind.Suspended || same?.Suspension == SuspensionOrigin.Operator;
        if (same is not null && ReferenceEquals(same.Tenant, wanted) && liftable)
        {
            return null;
        }
        return verdict.Kind switch
        {
            VerdictKind.Held => EventKinds.PurgeHeld,
            VerdictKind.Suspended => EventKinds.Suspended,
            VerdictKind.Deleted => EventKinds.Deleted,
            VerdictKind.Departed => EventKinds.Departed,
            VerdictKind.Arriving => EventKinds.ArrivalPrepared,
            VerdictKind.Refused => EventKinds.ArrivalRefused,
            _ => same?.Tenant.State == TenantStates.Suspended ? EventKinds.Resumed : EventKinds.Restored,
        };
    }

    /// <summary>
    /// The generation whose keys came back with the backup and belong to nobody: the row is of an earlier
    /// generation than the winner, or of a tenant that is deleted. A held purge keeps its keys.
    /// </summary>
    private static int? NewOldKeys(RegistryRow? row, Verdict verdict) =>
        row is not null && (row.Tenant.Generation < verdict.Generation || (verdict.Kind == VerdictKind.Deleted && row.Tenant.State != TenantStates.Deleted))
            ? row.Tenant.Generation
            : null;

    /// <summary>With those that an earlier run of the same incident found: once the row is written, only its event remembers them.</summary>
    private static List<int> OldKeys(RegistryRow? row, Verdict verdict, string incident) =>
        (row?.OldKeys ?? []).Where(k => k.Incident == incident).Select(k => k.Generation)
            .Concat(NewOldKeys(row, verdict) is { } now ? [now] : []).Distinct().Order().ToList();

    private static List<(string, string)> SourcesOf(RecoverySources s)
    {
        var list = new List<(string, string)>
        {
            ("registry", $"{s.Registry.Count} rows, {Read.Digest(string.Join('\n', s.Registry.Select(r => r.Fingerprint)))}"),
            ("tenants repository", s.Head.Sha is null ? "EMPTY, and a person said that it counts" : $"commit {s.Head.Sha}, {s.Head.Files.Count} files"),
            ("last known list", s.Known is null ? "MISSING, and a person said that it counts" : $"made at {Hour(s.Known.MadeAt)}, {s.Known.Tenants.Count} tenants, {s.Known.Digest}"),
        };
        list.AddRange(s.Clusters.OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => ($"cluster {c.Key}", c.Value is null ? "LOST, and a person said so" : $"{c.Value.Tenants.Count} tenants ({c.Value.Counts}), {c.Value.Digest}")));
        list.Add((Copies.Records, s.Moves is null ? $"NONE, and {s.NoMovesBy} says that this hub has taken part in no move" : $"{s.Moves.Records.Count} of {s.Moves.Hub}, {s.Moves.Digest}{(s.StoreBy is null ? "" : $"; OLDER than others knew it, and {s.StoreBy} say that what it lacked was brought back")}"
            + (s.Known?.Tenants.Any(t => t.Departed is null) == true ? "; the last known list does not say which ids have left, which is not a no" : "")));
        list.Add(("restored to", s.Restored.Text));
        list.Add(("incident file", $"{s.Incident.Orders.Count} orders, {s.Incident.Digest}"));
        return list;
    }

    private static string Hour(DateTimeOffset at) => at.ToUniversalTime().ToString(HourFormat, CultureInfo.InvariantCulture);

    /// <summary>The hour in a list, to make the same list again; null when the text is not one.</summary>
    public static DateTimeOffset? MadeAtOf(string text)
    {
        var lines = text.Split('\n');
        return lines.Length > 2 && lines[0].StartsWith(Heading, StringComparison.Ordinal) && lines[1].StartsWith(MadeAtHeading, StringComparison.Ordinal)
            && DateTimeOffset.TryParseExact(lines[1][MadeAtHeading.Length..], HourFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
    }

    private static string SourceLine((string Name, string State) source) => Read.Printable($"  {source.Name}: {source.State}");

    /// <summary>The sources of this comparison whose state is not the one written on a list.</summary>
    public IReadOnlyList<string> MovedSince(string list)
    {
        var lines = list.Split('\n').ToHashSet(StringComparer.Ordinal);
        return Sources.Where(s => !lines.Contains(SourceLine(s))).Select(s => s.Name).ToList();
    }

    private string Render(DateTimeOffset madeAt, bool oneMoment, IReadOnlyList<string> signers)
    {
        var sb = new StringBuilder();
        void Line(string text) => sb.Append(Read.Printable(text)).Append('\n');
        void Field(string name, string text) => Line($"  {name,-6}  {text}");
        int Count(Func<Entry, bool> which) => Entries.Count(which);
        string Names(Func<Entry, bool> which) => string.Join(", ", Entries.Where(which).Select(e => e.Id));

        Line(Heading + Incident);
        Line(MadeAtHeading + Hour(madeAt));
        sb.Append('\n');
        Line("Made from");
        foreach (var source in Sources)
        {
            Line(SourceLine(source));
        }
        sb.Append('\n');
        Line($"To sign: {Count(e => e.Row is not null)} rows to write, {Count(e => e.File is { Content: not null })} files to write, {Count(e => e.File is { Content: null })} files to remove, "
            + $"{Count(e => e.Verdict.Kind == VerdictKind.Held)} purges held, {Count(e => e.Wanted is { DataGone: not null } && e.Verdict.Kind != VerdictKind.Deleted)} without their data, {Entries.Sum(e => e.OldKeys.Count)} old keys");
        Line($"Open after this: {(Names(e => e.Verdict.Kind == VerdictKind.Open) is { Length: > 0 } open ? open : "nobody")}");
        if (Names(e => e.Undecided is not null) is { Length: > 0 } undecided)
        {
            Line($"CANNOT BE WRITTEN: a person decides first on {undecided}");
        }
        if (!oneMoment)
        {
            Line("CONDITION: nobody said that the registry and OpenBao are of one moment (step 8). If OpenBao is older, keys of deleted tenants are back and are not counted here: see their notes.");
        }
        Line($"May sign, two different people: {(signers.Count == 0 ? "nobody is set" : string.Join(", ", signers))}");
        Line("Before signing, ask the people who gave orders after the oldest of these sources: an answer goes into the incident file, and the comparison runs again.");
        Line("Releases, Keycloak and database passwords are not in this list.");

        foreach (var e in Entries)
        {
            sb.Append('\n');
            Line(e.Verdict.Kind == VerdictKind.Unknown ? $"{e.Id}  UNKNOWN" : $"{e.Id}  generation {e.Verdict.Generation}  {e.Verdict.Kind.ToString().ToUpperInvariant()}");
            if (e.Undecided is not null)
            {
                Field("DECIDE", e.Undecided);
            }
            foreach (var reason in e.Verdict.Reasons)
            {
                Field("why", reason);
            }
            Field("copies", string.Join(" | ", e.Copies));
            if (e.Row is { } row)
            {
                Field("row", $"{(e.AsRead is null ? "none" : StateOf(e.AsRead.Tenant))} -> {StateOf(row.Wanted)}, event {row.EventKind}"
                    + (e.AsRead?.Waiting.Count > 0 ? $", {e.AsRead.Waiting.Count} waiting outbox entries closed" : ""));
            }
            if (e.File is { } file)
            {
                Field("file", $"{FileOf(file.Path, file.Before)} -> {FileOf(file.Path, file.Content)}");
            }
            if (e.Row is not null || e.File is not null)
            {
                var w = e.Wanted!;
                Field("with", $"name {w.DisplayName}, env {w.Env}, tier {w.Tier}, class {w.Class}, cluster {w.Cluster}, ring {w.Ring}, move {w.MovePhase ?? "none"}");
            }
            if (e.Verdict.Kind == VerdictKind.Held && e.Wanted is { } waits)
            {
                Field("date", waits.PurgeNotBefore is { } date
                    ? $"the purge may not run before {Hour(date)}, also when it is confirmed earlier"
                    : "of the purge not known: a whole grace period counts from the confirmation");
            }
            if (e.Data is { } said)
            {
                Field("data", said);
            }
            foreach (var g in e.OldKeys)
            {
                Field("keys", $"those of generation {g} may be back in OpenBao under the name tenant-{e.Id}: compare their versions, then delete them by name before provisioning");
            }
            foreach (var note in e.Notes)
            {
                Field("note", note);
            }
            if (e.Undecided is null && e.Row is null && e.File is null)
            {
                Field("write", "nothing");
            }
        }
        return sb.ToString();
    }

    private static string StateOf(Tenant t) => $"{t.State}/{t.Generation}{(t.HeldPurge is { } held ? $" with the purge of generation {held.Generation} held" : "")}";

    private static string FileOf(string path, string? text)
    {
        if (text is null)
        {
            return "none";
        }
        var voice = TenantFile.Parse(path, text).Voice;
        return $"{Judgement.Text(voice.Says)}/{voice.Generation}";
    }
}

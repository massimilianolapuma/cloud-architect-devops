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
    string? StoreBy = null)
{
    /// <summary>The ids without a row that somebody ordered closed while the hub, or that id, was in doubt.</summary>
    public IReadOnlySet<string> ClosedIds { get; init; } = new HashSet<string>();

    /// <summary>The product of a tenant has an Application of its own (<see cref="ProductLayout"/>).</summary>
    public bool ProductApart { get; init; }

    /// <summary>The names of the keys in OpenBao's Transit; null when they were not read.</summary>
    public TransitKeys? Keys { get; init; }
}

/// <summary>What the signed list does to a tenant file; <paramref name="Content"/> null: removes it.</summary>
public sealed record FileChange(string TenantId, string? Before, string? Content)
{
    public string Path => $"tenants/{TenantId}.yaml";
}

/// <summary>A signed record that the writing of a list gives to the people who signed it. It is in no store of this hub.</summary>
public sealed record HandedOut(string Name, Func<CancellationToken, Task<string>> FileAsync);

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

    /// <summary>Why nobody can tell where this tenant is. It is written as closed, nothing of it is deleted, and the list goes on.</summary>
    public string? Doubt { get; init; }

    /// <summary>The records that only the registry kept, and that the writing of this list puts back into the store.</summary>
    public IReadOnlyList<KeptRecord> PutBack { get; init; } = [];

    public HandedOut? HandOut { get; init; }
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
    private const string KeysName = "keys in OpenBao";
    private const string HourFormat = "yyyy-MM-ddTHH:mm:ssZ";

    /// <summary>What one copy says of the settings, for the generation it speaks of.</summary>
    private sealed record Said(string Copy, string? OrderName, int Generation, TenantSettings Settings, bool Moving = false);

    private Comparison(string incident, DateTimeOffset madeAt, IReadOnlyList<(string Name, string State)> sources, IReadOnlyList<Entry> entries, bool oneMoment, IReadOnlyList<string> signers)
    {
        (Incident, Sources, Entries) = (incident, sources, entries);
        _text = new Lazy<string>(() => Render(madeAt, oneMoment, signers));
    }

    public string Incident { get; }

    public IReadOnlyList<(string Name, string State)> Sources { get; }

    public IReadOnlyList<Entry> Entries { get; }

    /// <summary>What the keys in OpenBao are beside this list; null when their names were not read.</summary>
    public KeyFindings? Keys { get; private init; }

    private readonly Lazy<string> _text;

    /// <summary>The list.</summary>
    public string Text => _text.Value;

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

        RefuseUnread(sources, rows, files, known);
        var moves = (sources.Moves?.Tenants ?? []).Concat(rows.Keys).Concat(files.Keys).Concat(offboards.Keys).Concat(known.Keys).Concat(sources.Clusters.Values.OfType<ClusterSnapshot>().SelectMany(c => c.Tenants.Keys))
            .Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => StandingOf(id, sources, rows.GetValueOrDefault(id), files.GetValueOrDefault(id), offboards.GetValueOrDefault(id), known.GetValueOrDefault(id)), StringComparer.Ordinal);
        var said = rows.Keys.Concat(files.Keys).Concat(offboards.Keys).Concat(known.Keys)
            .Concat(sources.Removals.Select(r => r.TenantId))
            .Concat(moves.Keys)
            .Concat(sources.Incident.Orders.Select(o => o.Tenant))
            .Concat(sources.ClosedIds)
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
                offboards.GetValueOrDefault(t.Key), known.GetValueOrDefault(t.Key), t.Value, moves.GetValueOrDefault(t.Key) ?? Standing.None))
            .ToList();
        return new Comparison(sources.Incident.Incident, madeAt, SourcesOf(sources), entries, oneMoment, sources.Signers) { Keys = sources.Keys?.Beside(entries) };
    }

    /// <summary>
    /// What the records say of one tenant, and what others know of records that are not there. <paramref name="Lacks"/>: those, whether or not
    /// somebody settled it. <paramref name="Doubt"/>: why the records do not decide; null once they do, or once two people did.
    /// <paramref name="Generation"/>: the highest that any source knows, which people name.
    /// </summary>
    private sealed record Standing(MoveState? State, IReadOnlyList<Need> Lacks, string? Doubt, string? SettledBy, int Generation, IReadOnlyList<KeptRecord> PutBack, IReadOnlyList<string> Notes)
    {
        public static readonly Standing None = new(null, [], null, null, 0, [], []);

        /// <summary>A record that shows that the tenant was here, when nothing says in which generation it is; then <c>Generation</c> is the highest that it can have.</summary>
        public MoveRecord? OnlyTrace { get; init; }


        /// <summary>Two people say that this id was never used here, and nothing but a file that cannot be believed speaks of it.</summary>
        public bool Barred { get; init; }

        /// <summary>The same of a generation that only a cluster has.</summary>
        public bool NeverHere { get; init; }

        /// <summary>The `taken` that the writing of the list hands out, for the other hub to take.</summary>
        public HandedOut? HandOut { get; init; }

        private bool Lack(string kind, string seen, int generation) => Lacks.Any(n => n.Seen == seen && n.Record.EndsWith($"/{generation}/{kind}", StringComparison.Ordinal));

        /// <summary>Two people say that the other hub does not have the refusal that was seen here: this hub refuses again, and accepts nothing.</summary>
        public bool RefusedAgain { get; init; }

        /// <summary>They say so of an arrival that no other hub knows: it never had anything of the tenant.</summary>
        public int? GivenUp => (SettledBy is not null && !RefusedAgain && (Lack(RecordKinds.Arrival, MoveWitness.Arriving, Generation) || Lack(RecordKinds.Refused, MoveWitness.Said, Generation))) || NeverHere ? Generation : null;
    }

    /// <summary>A person says that this hub has taken part in no move, and a copy says that it has. That is about the whole hub.</summary>
    private static void RefuseUnread(RecoverySources sources, Dictionary<string, RegistryRow> rows, Dictionary<string, TenantFile> files, Dictionary<string, KnownTenant> known)
    {
        var witnesses = rows.Values.Where(r => r.Tenant.HubMove is not null || TenantStates.IsOfMove(r.Tenant.State)).Select(r => $"the row of {r.Tenant.Id}")
            .Concat(files.Values.Where(f => f.OfHubs is not null).Select(f => $"the file of {f.Id}"))
            .Concat(known.Values.Where(k => k.Departed == true || TenantStates.IsOfMove(k.State)).Select(k => $"the last known list, of {k.Id}")).Order(StringComparer.Ordinal).ToList();
        if (sources.Moves is null && witnesses.Count > 0)
        {
            throw new RecoveryRefusedException($"{sources.NoMovesBy} says that this hub has taken part in no move, and {string.Join(", ", witnesses)} say that it has: its record store is read");
        }
    }

    private static Standing StandingOf(string id, RecoverySources sources, RegistryRow? row, TenantFile? file, TenantFile? offboard, KnownTenant? known)
    {
        if (sources.Moves is not { } store)
        {
            return Standing.None;
        }
        var kept = store.Kept.Where(k => k.Record.Tenant == id).ToList();
        var moves = store.With(id, kept.Where(k => k.Record.Kind != RecordKinds.Taken).Select(k => k.Record));
        var (state, _) = moves.StateOf(id);
        var onClusters = sources.Clusters.Values.OfType<ClusterSnapshot>().Select(c => c.Tenants.GetValueOrDefault(id)).OfType<ClusterTenant>().Select(t => t.Voice.Generation).ToList();
        int copies = new[] { row?.Tenant.Generation, file?.Voice.Generation, offboard?.Voice.Generation, known?.Voice.Generation }.Max() ?? 0;
        var generation = Math.Max(Math.Max(copies, onClusters.Max() ?? 0), state?.Here ?? 0);
        // Every copy is lost, and the records still know the id: it gets a row, closed. Without one no list of ids of this hub would be whole.
        int HereAs(MoveRecord r) => r.Target == moves.Hub ? r.Generation : r.Left ?? Math.Max(1, r.Generation - 1);
        var trace = generation == 0 ? moves.Of(id).MaxBy(HereAs) : null;
        generation = trace is null ? Math.Max(1, generation) : HereAs(trace);

        // Whichever copy shows that a generation was arriving here, every other one that shows it alive was made after `taken`. And after
        // a departure the id lives here again only as an arrival. A row or a file says itself that its life came from another hub: it has the build.
        var arriving = new[]
        {
            row?.Tenant is { State: TenantStates.Arriving or TenantStates.Refused } r ? r.Generation : 0,
            file?.OfHubs is TenantStates.Arriving or TenantStates.Refused or TenantRules.Prepared ? file.Voice.Generation : 0,
            known?.State is TenantStates.Arriving or TenantStates.Refused ? known.Voice.Generation : 0,
        };
        var left = state?.To is MovedTo.Elsewhere or MovedTo.Taken ? state.Here : int.MaxValue;
        bool CameAs(int g, bool noArrival = false) => MoveWitness.Came(id, g, moves) || g > left || (!noArrival && arriving.Contains(g));
        // A file of the generation that a comparison closed in doubt says nothing new: what it said then is in that doubt, or the comparison wrote it.
        var writtenInDoubt = row?.Tenant.HubMove?.Doubt is not null && file?.Voice.Generation == row.Tenant.Generation;
        var alive = new[]
        {
            row?.Tenant is { } t && MoveWitness.LivesHere(t) && CameAs(t.Generation, noArrival: true) ? t.Generation : 0,
            file is not null && !writtenInDoubt && file.CameHere && MoveWitness.LivesHere(file) ? file.Voice.Generation : 0,
            offboard is not null && (offboard.CameHere || CameAs(offboard.Voice.Generation, noArrival: true)) ? offboard.Voice.Generation : 0,
            known is not null && MoveWitness.LivesHere(known) && CameAs(known.Voice.Generation, known.State == TenantStates.Deleted) ? known.Voice.Generation : 0,
        }.Where(g => g > 0).Select(g => MoveWitness.LivedAs(id, g));
        var needs = (row is null ? [] : MoveWitness.Of(row.Tenant)).Concat(file is null || writtenInDoubt ? [] : MoveWitness.Of(file)).Concat(known is null ? [] : MoveWitness.Of(known)).Concat(alive).ToList();
        // The row still waits to store its refusal: nobody has it.
        needs.RemoveAll(n => row?.Tenant is { State: TenantStates.Refused, HubMove.Stored: false } waits && n == MoveWitness.RefusedAs(id, waits.Generation));
        // A file without a chart is not of a life that came from another hub. After a departure it is of nobody knows what.
        if (file is not null && !writtenInDoubt && !file.CameHere && MoveWitness.LivesHere(file) && file.Voice.Generation > left)
        {
            needs.Add(new Need(MoveRecord.NameOf(id, file.Voice.Generation, RecordKinds.Arrival), MoveWitness.Found));
        }
        // On a cluster nothing is made of an arrival before its record is stored, and an arrival is never generation 1.
        if (generation > 1 && moves.Of(id).All(m => m.Generation != generation || m.Target != moves.Hub) && (onClusters.Contains(generation) || (arriving.Contains(generation) && MadeOf(onClusters, generation, state))))
        {
            if (arriving.Contains(generation) || copies < generation)
            {
                needs.Add(new Need(MoveRecord.NameOf(id, generation, RecordKinds.Arrival), arriving.Contains(generation) ? MoveWitness.Arriving : MoveWitness.Found));
            }
        }

        var asked = sources.Incident.AskedTheOtherHub(id, generation);
        var settled = asked.Count > 1 ? string.Join(" and ", asked) : null;
        var never = sources.Incident.AskedTheOtherHub(id, generation, IncidentOrder.NeverHere) is { Count: > 1 } two ? string.Join(" and ", two) : null;
        // A `taken` never: there may be a `refused` for it, and only the store of the other hub can tell for good.
        var back = kept.Where(k => k.Record.Kind != RecordKinds.Taken).ToList();
        moves = store.With(id, back.Select(k => k.Record));
        (state, var contradiction) = moves.StateOf(id);
        var bad = store.BadPapers.Where(b => b.Tenant == id).ToList();
        var lacks = needs.Concat(bad.Select(b => new Need(b.Record, MoveWitness.Kept))).Append(Need.OfContradiction(id)).Distinct().Where(n => !MoveWitness.IsThere(n, moves)).ToList();
        lacks.RemoveAll(n => lacks.Any(more => more.Record == n.Record && more.Seen.StartsWith(n.Seen + " ", StringComparison.Ordinal)));
        var notes = new List<string>();
        if (back.Count > 0)
        {
            notes.Add($"only the registry kept {string.Join(", ", back.Select(k => k.Record.Name))}: the writing of this list puts that back into the record store");
        }
        var barred = never is not null && generation == 1 && copies == 0 && onClusters.Count == 0 && !moves.Of(id).Any() && store.Unbelieved.ContainsKey(id);
        if (barred)
        {
            lacks.Add(new Need($"{id}/*/records", MoveWitness.Barred));
        }
        barred = MoveWitness.IsBarred(lacks);
        var neverHere = never is not null && lacks.Any(n => n.Seen == MoveWitness.Found);
        if (never is not null)
        {
            notes.Add(barred || neverHere ? $"{never} say that this {(barred ? "id" : "generation")} was never used here" : $"the order `{IncidentOrder.NeverHere}` by {never} does not count: more is known of this tenant");
        }
        // Only the other hub can say for good that no `refused` is on its way: it takes the `taken`, or turns it away.
        HandedOut? handOut = null;
        if (state is { To: MovedTo.Arriving, Departure: { } departure } came && lacks.Any(n => n.Record == MoveRecord.NameOf(id, came.Generation, RecordKinds.Taken)))
        {
            var name = MoveRecord.NameOf(id, came.Generation, RecordKinds.Taken);
            var there = kept.FirstOrDefault(k => k.Record.Name == name);
            var again = new MoveRecord(RecordKinds.Taken, departure.Source, departure.Target, departure.Env, id, departure.Generation, ClosedMarks.Highest(departure.Closed, row?.Tenant.HubMove?.Mark ?? ClosedMarks.None)) { Departure = departure.Digest };
            handOut = settled is null ? null : new HandedOut(name, c => there is not null ? Task.FromResult(there.File) : store.SignAsync!(again.Render(), c));
            notes.Add($"{(there is null ? "" : $"only the registry kept {name}, and it is not put back by itself. ")}{(settled is null ? $"Two people ask the other hub whether a `refused` for it exists, and order `{IncidentOrder.NoMove}`: then the writing of the list hands {name} out"
                : $"the writing of this list hands {name} out, signed, beside the list")}. It is brought to the other hub. If that takes it, the file comes back from there with `recovery add-record`, and the doubt ends. If it turns it away, it has a `refused`: that is brought here, and the arrival ends");
        }
        var open = lacks.Where(n => n.Seen != MoveWitness.Contradicted && !(settled is not null && MoveWitness.IsHarmlessLate(n, moves)) && !(neverHere && n.Seen == MoveWitness.Found)).ToList();
        var said = open.Where(n => bad.All(b => b.Record != n.Record || n.Seen != MoveWitness.Kept)).Select(n => n.Text).Concat(bad.Where(b => open.Any(n => n.Record == b.Record)).Select(b => b.Why)).ToList();
        var doubt = barred ? MoveWitness.Saw(MoveWitness.Barred) : contradiction ?? (said.Count > 0 ? string.Join("; ", said) : null);
        if (settled is not null)
        {
            notes.Add($"{settled} say that they asked the other hub, that it has no record of this tenant that is missing here, and that none is on its way");
        }
        string BarWay() => copies == 0 && onClusters.Count == 0 && !moves.Of(id).Any() ? $". Nothing else speaks of this id: if it was never used here, two people order `{IncidentOrder.NeverHere}` for generation {generation}, which bars it for ever" : "";
        return new Standing(state, lacks, doubt is null || barred ? doubt
            : contradiction is not null ? $"{doubt}. {MoveWitness.WayOutOf(contradiction, false)}{BarWay()}"
            : $"{doubt}. {MoveWitness.WayOut}. The generation to name is {generation}{(asked.Count == 1 ? $"; {asked[0]} said so, and a second person has to" : "")}"
                + BarWay(), settled, generation, back, notes)
        {
            RefusedAgain = settled is not null && (state is { To: MovedTo.Arriving } ? state.Generation : row?.Tenant is { State: TenantStates.Arriving } prepared && state?.Generation != prepared.Generation ? prepared.Generation : 0) is > 0 and var ended
                && lacks.Contains(MoveWitness.RefusedAs(id, ended)),
            OnlyTrace = trace, Barred = barred, NeverHere = neverHere, HandOut = handOut,
        };
    }

    /// <summary>
    /// Whether something of that generation may be on a cluster: then an `arrival` was signed, and more than a key pair was made. What does not say its
    /// generation is the old copy, if the records say that one was left here.
    /// </summary>
    private static bool MadeOf(IEnumerable<int?> onClusters, int generation, MoveState? move) => onClusters.Any(g => g == generation || (g is null && move?.To is not (MovedTo.Elsewhere or MovedTo.Taken)));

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
    private static int? NeverMade(string id, RegistryRow? row, TenantFile? file, KnownTenant? known, MovesRead? moves, MoveState? move, IReadOnlyDictionary<string, ClusterSnapshot?> clusters)
    {
        var shown = new[]
        {
            file?.OfHubs is TenantRules.Prepared or TenantStates.Refused ? file.Voice.Generation : 0,
            known?.State is TenantStates.Arriving or TenantStates.Refused ? known.Voice.Generation : 0,
        }.Max();
        var made = MadeOf(clusters.Values.OfType<ClusterSnapshot>().Select(c => c.Tenants.GetValueOrDefault(id)).OfType<ClusterTenant>().Select(t => t.Voice.Generation), shown, move);
        return !made && shown > (row?.Tenant.Generation ?? 0) && moves is not null && !moves.Of(id).Any(r => r.Generation == shown) ? shown : null;
    }

    /// <summary>Annex H of the platform recovery: what the records decide before the table does.</summary>
    private static Verdict OfMoves(Verdict verdict, Tenant? unsaid, Standing standing)
    {
        Verdict Is(VerdictKind kind, int generation, string why) => new(kind, generation, [.. verdict.Reasons, why]);
        if (unsaid is not null)
        {
            return Is(unsaid.State switch { TenantStates.Departed => VerdictKind.Departed, TenantStates.Refused => VerdictKind.Refused, _ => VerdictKind.Arriving }, unsaid.Generation,
                $"the row is {unsaid.State} and its record is not stored yet: it stays so, closed, and the same call goes on");
        }
        var move = standing.State;
        var there = move is null ? "" : $"{move.Said.Name} in this hub's store";
        return move?.To switch
        {
            // A purge that ended here is known from the offboarding commit. The id has left all the same.
            MovedTo.Elsewhere or MovedTo.Taken when verdict.Kind == VerdictKind.Deleted => Is(VerdictKind.Deleted, verdict.Generation, $"{there}: the id has departed to {move.Hub}, and is never onboarded here as new"),
            MovedTo.Taken => Is(VerdictKind.Departed, move.Here, $"{there}, and `taken` of {move.Hub}: closed for ever, whatever a later generation says; its copy may be purged when two people ask for it"),
            MovedTo.Elsewhere => Is(VerdictKind.Departed, move.Here, $"{there}, and no answer: the tenant is or may be at {move.Hub}, and the copy here may be the only one"),
            _ when standing.RefusedAgain => Is(VerdictKind.Refused, move is { To: MovedTo.Arriving } ? move.Generation : verdict.Generation, $"it was refused here, and that record is lost: this hub refuses it once more, and never accepts it"),
            MovedTo.Arriving => Is(VerdictKind.Arriving, move.Generation, $"{there}: it was arriving from {move.Hub}, which may have it open. The move is taken up from the records, or ended with a refusal"),
            MovedTo.Refused => Is(VerdictKind.Refused, move.Generation, $"{there}: that arrival has ended; its copy is deleted, with everything that was written here if it was accepted, and it is neither accepted nor opened"),
            MovedTo.Back or MovedTo.Here when move.Closed != ClosedMarks.None && verdict.Kind is VerdictKind.Suspended or VerdictKind.Held && verdict.Generation == move.Here =>
                Is(verdict.Kind, verdict.Generation, $"{(move.To == MovedTo.Back ? $"it came back from {move.Hub}" : $"it came from {move.Hub}")}, and {Marks(move)}"),
            MovedTo.Back when verdict.Kind == VerdictKind.Suspended && verdict.Generation == move.Here => Is(verdict.Kind, verdict.Generation, $"it came back from {move.Hub} with a refusal: suspended until a person resumes it"),
            null or MovedTo.Here or MovedTo.Back => verdict,
            _ => throw new InvalidOperationException($"unknown end of a move: {move.To}"),
        };
    }

    /// <summary>Nobody can tell where the tenant is: closed, and nothing of it is deleted, whatever a copy says.</summary>
    private static Verdict InDoubt(Verdict verdict, bool nothingLeft) => verdict.Kind switch
    {
        VerdictKind.Suspended or VerdictKind.Held or VerdictKind.Deleted or VerdictKind.Unknown when verdict.Kind != VerdictKind.Deleted || nothingLeft => verdict,
        VerdictKind.Open => verdict with { Kind = VerdictKind.Suspended, Reasons = [.. verdict.Reasons, "in doubt: closed until that ends, and then until a person resumes it"] },
        VerdictKind.Deleted => verdict with { Kind = VerdictKind.Held, Reasons = [.. verdict.Reasons, "in doubt: nothing of it is deleted"] },
        _ => throw new InvalidOperationException($"unknown verdict {verdict.Kind}"),
    };

    /// <summary>The row of a tenant in doubt keeps what it knew of its moves, and which records are missing.</summary>
    private static HubMove? InDoubt(Tenant? row, int generation, IReadOnlyList<Need> lacks)
    {
        var known = row?.Generation != generation ? new HubMove { HasDeparted = row is { HubMove: { HasDeparted: true } left } && (row.State != TenantStates.Departed || left.Stored), LivedHere = row?.HubMove?.LivedHere ?? false, Unknown = row?.HubMove?.Unknown }
            : TenantStates.IsOfMove(row.State) ? row.HubMove! with { Mark = ClosedMarks.Highest(row.HubMove.Mark, ClosedMarks.Suspended) } : row.HubMove?.Rest() ?? new HubMove();
        var doubt = known with { Doubt = Need.Render(lacks) };
        return doubt == new HubMove() ? null : doubt;
    }

    /// <summary>Which records carry an order to close, for the people who sign the list.</summary>
    private static string Marks(MoveState move) => string.Join(" and ", new[] { move.Departure, move.Answer }.OfType<MoveRecord>().Where(r => r.Closed != ClosedMarks.None)
        .Select(r => $"its `{r.Kind}` says `closed: {r.Closed}`").DefaultIfEmpty($"another move of the same generation carried `closed: {move.Closed}`"))
        + (move.Closed == ClosedMarks.Offboarding ? ": the offboarding waits for a person" : ": suspended until a person opens it");

    /// <summary>
    /// What the row holds of moves after the recovery. Every tenant that is in one is marked closed, so that a later
    /// record carries that. Whether the id has departed comes from the records; a row of any generation adds to it, and never takes it away.
    /// </summary>
    private static HubMove? HubMoveOf(Verdict verdict, Tenant? unsaid, Standing standing, Tenant? row, string? hub)
    {
        var move = standing.State;
        string Mark(string said) => ClosedMarks.Highest(ClosedMarks.Highest(ClosedMarks.Highest(row?.HubMove?.Mark ?? ClosedMarks.None, said), move?.Closed ?? ClosedMarks.None), ClosedMarks.Suspended);
        if (unsaid is not null)
        {
            var waits = unsaid.HubMove! with { Mark = Mark(ClosedMarks.None), Doubt = null };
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
        DepartedBefore Earlier(MoveState e) => new(e.Here, e.Hub, e.Generation, e.Said.Render(), Math.Max(1, e.LastStop), Mark(e.Said.Closed), null);
        // The numbers and the build of a generation belong to that one. That the id has departed does not.
        var sameLife = row?.Generation == verdict.Generation;
        var rest = (sameLife ? row!.HubMove?.Rest() : null) ?? new HubMove { HasDeparted = row?.HubMove?.HasDeparted ?? false };
        if (standing.SettledBy is not null)
        {
            // What the row says of records that are not there is no more: two people named what is true.
            rest = new HubMove { Stop = rest.Stop, Rehearsal = rest.Rehearsal, Accepting = rest.Accepting, LivedHere = rest.LivedHere, Unknown = rest.Unknown };
        }
        rest = rest with { HasDeparted = move?.To is not (MovedTo.Here or MovedTo.Back) && (rest.HasDeparted || move?.HasDeparted == true) };
        // The number of the stop from which it came back: a row that lacks it is older than that.
        if (move?.To == MovedTo.Back && move.Here == verdict.Generation)
        {
            rest = rest with { Stop = Math.Max(rest.Stop, move.LastStop) };
        }
        // The build and the files with which it came stay in its file, for the first release here and for an acceptance that has not run.
        HubMove Came(HubMove m) => move?.To == MovedTo.Here && move.Here == verdict.Generation ? m with { Build = m.Build ?? move.Departure!.Build, Copied = move.Departure!.Result, CopiedStop = move.CopiedStop, Left = move.Left,
            // Whether the Job of its acceptance has succeeded, only a row of this life can say. If it has, another one touches nothing.
            Accepting = !sameLife || TenantStates.IsOfMove(row!.State) || row.HubMove?.Doubt is not null || m.Accepting } : m;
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
                if (standing.RefusedAgain)
                {
                    // Without a record of it only the row knows the arrival, and nothing but a key pair was made.
                    var (arrival, mine) = (move is { To: MovedTo.Arriving } ? move : null, row?.HubMove);
                    var closed = Mark(arrival?.Departure?.Closed ?? ClosedMarks.None);
                    var formerly = mine?.Before ?? (arrival?.Before is { } life ? Earlier(life) : null);
                    var from = arrival?.Hub ?? mine!.Hub!;
                    return rest with
                    {
                        Hub = from, HubGeneration = arrival?.Left ?? mine?.HubGeneration, Build = arrival?.Build, OldCopy = arrival?.Build is not null || formerly is not null, Mark = closed, Before = formerly,
                        Paper = new MoveRecord(RecordKinds.Refused, from, hub!, arrival?.Said.Env ?? row!.Env, arrival?.Said.Tenant ?? row!.Id, verdict.Generation, closed) { Departure = arrival?.Departure?.Digest ?? MoveRecord.NoDeparture }.Render(),
                    };
                }
                return rest with { Hub = move!.Hub, HubGeneration = move.Left, Build = move.Build, Paper = move.Said.Render(), Stored = true, Mark = Mark(move.Said.Closed),
                    // The shared server may be from before its removal, so it is removed again.
                    OldCopy = move.Build is not null };
            case VerdictKind.Arriving:
                // A row of this arrival knows more than its record: the files that it uses. Whether it was accepted does not count without `taken`.
                var arriving = row is { State: TenantStates.Arriving } && row.Generation == move!.Generation ? row.HubMove! : rest with { Hub = move!.Hub, HubGeneration = move.Left, Build = move.Said.Build };
                if (arriving.Before is null && move.Before is { } earlier)
                {
                    // It had departed from here, and is departed again if this arrival is refused. The date of the purge is not in the records.
                    arriving = arriving with { Before = Earlier(earlier) };
                }
                return arriving with { Doubt = null, Paper = move.Said.Render(), Stored = true, Accepted = false, Mark = Mark(move.Departure?.Closed ?? ClosedMarks.None), HasDeparted = rest.HasDeparted };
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

    private static List<Said> CopiesOf(RegistryRow? row, TenantFile? file, TenantFile? offboard, KnownTenant? known, Standing? standing, MovesRead? records)
    {
        var move = standing?.State;
        var said = new List<Said>();
        if (row?.Tenant is { } t)
        {
            // In the first phase of a tier change nothing was begun: an ordinary tenant whose product waits. A recovery there calls the change off.
            var close = t.MovePhase == MovePhases.Close;
            said.Add(new Said(Copies.Registry, "registry", t.Generation, new TenantSettings(t.Env, t.Tier, t.Class, t.Cluster, t.Ring, close ? null : t.MovePhase), t.State == TenantStates.Migrating && !close));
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
        if (said.Count == 0 && standing is { Barred: true })
        {
            said.Add(new Said(Copies.Records, null, standing.Generation, new TenantSettings(TenantEnvironments.Prod, Tiers.Standard, TenantClasses.Customer, records!.Placement.StandardCluster, null)));
        }
        if (said.Count == 0 && standing?.OnlyTrace is { } trace)
        {
            said.Add(new Said(Copies.Records, null, standing.Generation, new TenantSettings(trace.Env, Tiers.Standard, TenantClasses.Customer, records!.Placement.ClusterFor(Tiers.Standard, trace.Tenant), null)));
        }
        return said;
    }

    private static Entry EntryOf(string id, RecoverySources sources, DateTimeOffset madeAt, RegistryRow? row, TenantFile? file, TenantFile? offboard,
        KnownTenant? known, List<Said> said, Standing standing)
    {
        var move = standing.State;
        var doubt = standing.Doubt;
        var incident = sources.Incident;
        var notes = standing.Notes.ToList();
        var voices = new List<Voice>();
        if (row is not null)
        {
            voices.Add(VoiceOf(row));
        }
        if (file is not null)
        {
            voices.Add(file.Voice);
        }
        var unsaid = standing.RefusedAgain ? null : Unsaid(row?.Tenant, move);
        int? givenUp = null;
        if (unsaid is null && doubt is null && (standing.GivenUp ?? NeverMade(id, row, file, known, sources.Moves, move, sources.Clusters)) is { } never)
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
        if (voices.Count == 0 && standing.Barred)
        {
            voices.Add(new Voice(Copies.Records, standing.Generation, Closedness.Deleted));
        }
        if (voices.Count == 0 && standing.OnlyTrace is { } trace)
        {
            voices.Add(new Voice(Copies.Records, standing.Generation, Closedness.Suspended));
            notes.Add($"only {trace.Name} shows that this tenant was here: its generation is at most {standing.Generation}, and everything else of it is lost");
        }
        var generations = voices.Select(v => v.Generation).Concat(onCluster?.Generation is { } onIt ? [onIt] : []).ToHashSet();
        // An order for an id that had no row, whether or not it ever moved: it closes whatever is found.
        if (row is null && sources.ClosedIds.Contains(id))
        {
            if (generations.Count > 0)
            {
                voices.Add(new Voice("registry, an order for the id", generations.Max(), Closedness.Suspended));
            }
            notes.Add($"somebody ordered this id closed while it had no row{(generations.Count > 0 ? "" : ", and no source knows a generation of it: is the id right? If it runs somewhere, it is closed by hand")}");
        }
        if (generations.Count > 0 && (move ?? (object?)doubt) is not null)
        {
            // The lives of a tenant that moves are one tenant. An order that a restored registry took for an earlier one closes the one that counts.
            incident = incident.ForTheId(id, generations.Max(), doubt is not null);
            if (row is { Tenant: { } old } && old.Generation < generations.Max() && (old.State == TenantStates.Suspended || (old.HubMove?.Mark ?? ClosedMarks.None) != ClosedMarks.None))
            {
                voices.Add(new Voice("registry, an order for the id", generations.Max(), Closedness.Suspended));
            }
        }
        var opening = incident.OpeningOf(id);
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
        if (opening is not null && (doubt ?? standing.SettledBy) is not null)
        {
            opensNothing = $"the opening by {opening.By} does not count: it was in doubt where the tenant is, and only the resume of a person who signs in opens it";
            opening = null;
        }
        if (opening is not null && (unsaid is not null || (move is not null && (move.IsNotHere || (move.To == MovedTo.Back && opening.Generation == move.Here)))))
        {
            opensNothing = $"the opening by {opening.By} does not count: {(move?.To == MovedTo.Back ? "the tenant came back from another hub, and only the resume of a person who signs in opens it" : "the tenant may be open at another hub")}";
            opening = null;
        }
        var verdict = Judgement.Of(new TenantVoices([.. voices, .. closings], lost, onCluster, opening));
        verdict = doubt is null ? OfMoves(verdict, unsaid, standing) : InDoubt(verdict, nothingLeft: file is null && row?.Tenant.State is null or TenantStates.Deleted);
        if (standing.SettledBy is not null && verdict.Kind == VerdictKind.Open)
        {
            verdict = verdict with { Kind = VerdictKind.Suspended, Reasons = [.. verdict.Reasons, $"it was in doubt where the tenant is, and {standing.SettledBy} settled it: closed until a person resumes it"] };
        }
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

        Entry Unwritten(string? undecided) => new(id, verdict, copies, row, null, null, null, oldKeys, notes, undecided) { Doubt = doubt };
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
        if (doubt is not null && settings.Env is not null)
        {
            unsettled = null; // which copy has the right settings is asked once the doubt is over: a closing needs no answer
        }
        unsettled ??= place.Elsewhere;
        if (verdict.Kind == VerdictKind.Arriving && unsaid is null && onCluster?.Generation == generation)
        {
            notes.Add($"its cluster has generation {generation} already: look whether it was accepted here before anybody refuses this arrival");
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
        var ofNoData = verdict.Kind is VerdictKind.Deleted or VerdictKind.Arriving or VerdictKind.Refused || (doubt is not null && same?.Tenant.State is TenantStates.Arriving or TenantStates.Refused);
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
        // Whether the product waits is what the file says, which is what Argo CD has: a product that runs is not stopped, and one that
        // waits is not let go. A phase of a tier change holds it by itself, whoever made the row (OutboxProcessor.SpecOf).
        var waits = verdict.Kind == VerdictKind.Open && settings.Move is null && (file?.Voice.Generation == generation ? file.ProductWaits : same?.Tenant.ProductWaits == true);
        if (waits && !sources.ProductApart)
        {
            waits = false;
            notes.Add("its product waited; with one Application for each tenant nobody would let it go, so it starts with this list");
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
        // A login that lives on the cluster and that no field names would stay open in every state, and hold its Application OutOfSync for ever.
        Tenant WithLogins(Tenant t)
        {
            var (named, more) = NamingLogins(t, verdict, row?.Tenant, file, onOwn, settings, incident.Incident);
            notes.AddRange(more.Where(m => !notes.Contains(m)));
            return named;
        }
        var wanted = Wanted(id, displayName, verdict, settings, waits, WithLogins, same, applied, date, data, madeAt, $"{incident.Incident}: {string.Join(", ", knewOfThePurge)}", doubt is null ? HubMoveOf(verdict, unsaid, standing, row?.Tenant, sources.Moves?.Hub) : InDoubt(row?.Tenant, generation, standing.Lacks));
        // The loss is recorded also where the row has the mark already: a restore is the answer to a recorded loss.
        if (doubt is not null && same?.Tenant is { } closed && (TenantStates.IsOfMove(closed.State) || (closed.State, verdict.Kind) is (TenantStates.Suspended, VerdictKind.Suspended) or (TenantStates.Deleted, _)))
        {
            // It is closed as it is. What it says of its move stays: the next comparison reads it again.
            var kept = closed with { HubMove = InDoubt(closed, generation, standing.Lacks), DataGone = data ?? closed.DataGone };
            var named = WithLogins(kept);
            wanted = SameLogins(named, closed) ? kept == closed ? closed : kept : named;
        }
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

        // In doubt the file that is there is closed, and changes in nothing else. Where there is none, one is written only if it starts no removal.
        var content = verdict.Kind == VerdictKind.Deleted && (doubt is null || before is null) || (doubt is not null && before is null && (wanted.State is TenantStates.Refused or TenantStates.Deleted || wanted.HubMove is { OldCopy: true })) ? null
            : doubt is not null ? InDoubt(before, id, wanted, onOwn, incident.Incident)
            : Rendered(OutboxProcessor.SpecOf(wanted), before);
        return new Entry(id, verdict, copies, row, kind is null ? null : new RowChange(wanted, kind, detail),
            before == content ? null : new FileChange(id, before, content), wanted, oldKeys, notes, null)
        {
            Doubt = doubt, PutBack = standing.PutBack, HandOut = standing.HandOut,
            Data = verdict.Kind == VerdictKind.Held || data is not null ? DataText(data, evidence!) : null,
        };
    }

    /// <summary>The file as the row has it, but a removal is not begun by a list: only the service does that, once it is back to normal. One that is there already stays.</summary>
    private static string Rendered(TenantSpec spec, string? before)
    {
        var whole = GitCliWriter.Render(spec);
        if (whole == before || spec.OfHubs is not { OldCopy: true })
        {
            return whole;
        }
        var kept = spec with { OfHubs = spec.OfHubs with { OldCopy = false, Stop = null } };
        // Without that and without a chart the file has nothing of the tenant, so no login either.
        return GitCliWriter.Render(spec.OfHubs.ArrivalChart is null ? kept with { Logins = null, LoginsLeave = null, LoginsRequest = null } : kept);
    }

    /// <summary>
    /// The logins of a row that this list writes. The file has the say, as for a product that waits; without one the row that was there.
    /// Then what the cluster shows and neither field names: it is closed with the others, and leaves. A file can be older than the
    /// cluster. <c>owner</c> is never added to a list. The row waits, also when nothing leaves: a list that only adds has no word in the file for that.
    /// Every list gets the value of this incident, also where file and row agree: the cluster may have seen a later request that no copy knows, and the
    /// completed Job of this one may still be there.
    /// </summary>
    private static (Tenant Row, IReadOnlyList<string> Notes) NamingLogins(Tenant t, Verdict verdict, Tenant? row, TenantFile? file, ClusterTenant? cluster, TenantSettings settings, string incident)
    {
        if (verdict.Kind == VerdictKind.Deleted || settings.Tier == Tiers.Premium)
        {
            return (t, []);
        }
        var notes = new List<string>();
        var ofIt = file?.Voice.Generation == t.Generation ? file : null;
        var before = row?.HubMove?.Before is { } b && b.Generation == t.Generation ? b : null;
        var (logins, leave) = ofIt is { NamesTheLifeBefore: false } ? (ofIt.Logins, ofIt.LoginsLeave)
            : row?.Generation == t.Generation ? (row.Logins, row.LoginsLeave)
            : (before?.Logins, before?.LoginsLeave);
        if (t.HubMove is { Before: { } life } move)
        {
            life = ofIt is { NamesTheLifeBefore: true, Logins: not null } ? life with { Logins = ofIt.Logins, LoginsLeave = ofIt.LoginsLeave }
                : life.Logins is not null ? life
                // Made anew from the records, which know no login: what a copy of that life says of them, the file first.
                : file is { NamesTheLifeBefore: false, Logins: not null } && file.Voice.Generation == life.Generation ? life with { Logins = file.Logins, LoginsLeave = file.LoginsLeave }
                : row?.Generation == life.Generation ? life with { Logins = row.Logins, LoginsLeave = row.LoginsLeave } : life;
            t = t with { HubMove = move with { Before = life with { LoginsRequest = Request(life.Logins, life.LoginsLeave) } } };
        }
        if (!TenantRules.IsOfNobodyHere(t))
        {
            (logins, leave) = Living(logins, leave);
            t = t with { Logins = logins, LoginsLeave = logins is null ? null : leave ?? [], LoginsRequest = Request(logins, leave) };
        }
        else
        {
            t = t with { Logins = logins, LoginsLeave = logins is null ? null : leave ?? [], LoginsRequest = Request(logins, leave) };
            if (t.HubMove is { OldCopy: true, Before: { } gone } removes)
            {
                (logins, leave) = Living(gone.Logins, gone.LoginsLeave);
                t = t with { HubMove = removes with { Before = gone with { Logins = logins, LoginsLeave = leave, LoginsRequest = Request(logins, leave) } } };
            }
            else if (cluster?.Logins.Count > 0)
            {
                notes.Add($"its cluster has the logins of {LoginList.Of([.. cluster.Logins])}, and nothing of the tenant is to be here: a person looks, and removes them by hand");
            }
        }
        return (t, notes);

        string? Request(LoginList? named, LoginList? going) => named is null ? null : LoginsRequests.OfIncident(incident, t.Id, named, going);

        (LoginList?, LoginList?) Living(LoginList? named, LoginList? going)
        {
            if (cluster?.OwnerSecret is { } secret && $"tenant-{t.Id}{(named is null || named.Contains(LoginList.Owner) ? "" : "--owner")}-db" is var expected && secret != expected)
            {
                notes.Add($"on its cluster the owner of the database takes its password from {secret}, and the logins of this list lead to {expected}: a person looks which is right. `owner` is never added to a list, and only an operator takes it out");
            }
            if (cluster is null || LoginList.Of([.. cluster.Logins]).Without((named ?? []).Concat(going ?? [])) is not { Count: > 0 } unnamed)
            {
                return (named, going);
            }
            notes.Add($"its cluster has the logins of {unnamed}, which neither its file nor its row names: they are closed with the tenant and leave (`loginsLeave`). If one of them is in use, an operator asks for a list that has it");
            var all = (going ?? []).With(unnamed);
            if (all.Count > LoginList.MostThatLeave)
            {
                notes.Add($"the file has room for eight that leave: {LoginList.Of([.. all.Skip(LoginList.MostThatLeave)])} stay unnamed, and a person closes them by hand");
                all = [.. all.Take(LoginList.MostThatLeave)];
            }
            return (named ?? LoginList.OwnerAlone, all);
        }
    }

    /// <summary>Whether the logins of the row that is there need no writing: it has the lists and the value of this
    /// incident already. One that was settled since stays settled only if nothing left with it: the value counts what leaves, so after a second file, or
    /// an ordinary request, it is another one, and row and file are written again. That costs one more Job, which changes nothing.</summary>
    private static bool SameLogins(Tenant wanted, Tenant now) => wanted.Logins == now.Logins && wanted.LoginsRequest == now.LoginsRequest
        && (wanted.LoginsLeave == now.LoginsLeave || (now.LoginsLeave is null && wanted.LoginsLeave is null or { Count: 0 }));

    /// <summary>In doubt the file that is there is only closed. But a suspension closes no login that it does not name, so those that live are named.</summary>
    private static string? InDoubt(string? before, string id, Tenant wanted, ClusterTenant? cluster, string incident)
    {
        var closed = GitCliWriter.Closed((before ?? GitCliWriter.Render(OutboxProcessor.SpecOf(wanted))).Replace("lifecycle: \"purge\"\n", "lifecycle: \"suspended\"\n", StringComparison.Ordinal), kept: true);
        return before is null || closed is null ? closed : NamingLiving(closed, id, cluster, incident);
    }

    private static string NamingLiving(string file, string id, ClusterTenant? cluster, string incident)
    {
        var read = TenantFile.Parse($"tenants/{id}.yaml", file);
        var unnamed = cluster is null || read.Settings.Tier == Tiers.Premium ? [] : LoginList.Of([.. cluster.Logins]).Without((read.Logins ?? []).Concat(read.LoginsLeave ?? []));
        if (read.Logins is null && unnamed.Count == 0)
        {
            return file;
        }
        LoginList logins = read.Logins ?? LoginList.OwnerAlone, leave = [.. (read.LoginsLeave ?? []).With(unnamed).Take(LoginList.MostThatLeave)];
        return GitCliWriter.Naming(file, logins, leave.Count > 0 ? leave : null, LoginsRequests.OfIncident(incident, id, logins, leave));
    }

    private static string DataText(string? data, string evidence) => data switch
    {
        TenantData.Gone => $"gone, only the restore of ADR 0016 brings it back ({evidence}); a database that is there now may be an empty one",
        TenantData.Unknown => $"not known ({evidence}): it counts as gone until a person has looked at the database and says so by name, order `data-there` in the incident file",
        null => $"there ({evidence})",
        _ => throw new InvalidOperationException($"unknown mark {data} of the data"),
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
    private static Tenant Wanted(string id, string displayName, Verdict verdict, TenantSettings s, bool productWaits, Func<Tenant, Tenant> withLogins, RegistryRow? same, Func<Tenant, bool> applied, DateTimeOffset? purgeNotBefore, string? data, DateTimeOffset madeAt, string purgeReason, HubMove? hubMove)
    {
        var held = verdict.Kind == VerdictKind.Held;
        var state = verdict.Kind switch
        {
            VerdictKind.Suspended or VerdictKind.Held => TenantStates.Suspended,
            VerdictKind.Deleted => TenantStates.Deleted,
            VerdictKind.Departed => TenantStates.Departed,
            VerdictKind.Arriving => TenantStates.Arriving,
            VerdictKind.Refused => TenantStates.Refused,
            VerdictKind.Open => s.Move is null ? TenantStates.Provisioning : TenantStates.Migrating,
            _ => throw new InvalidOperationException($"no row for the verdict {verdict.Kind}"),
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
            ProductWaits = productWaits,
        };
        wanted = withLogins(wanted);
        if (same?.Tenant is not { } now)
        {
            return wanted;
        }
        // A state of a move is that very state. In every other the row keeps what a move left, and it has to say the same of the id.
        var sameMove = TenantStates.IsOfMove(state) || TenantStates.IsOfMove(now.State) ? now.State == state && now.HubMove == wanted.HubMove
            : Lasting(now.HubMove) == Lasting(wanted.HubMove);
        var asWanted = sameMove && now.ProductWaits == wanted.ProductWaits && Read.Of(now.State) == Read.Of(state) && (verdict.Kind == VerdictKind.Deleted || applied(now)) && now.PurgeAfter is null && now.HeldPurge == wanted.HeldPurge
            && now.PurgeNotBefore == wanted.PurgeNotBefore && now.PurgeWithdrawalBy == wanted.PurgeWithdrawalBy
            && (verdict.Kind == VerdictKind.Deleted
                || (SameLogins(wanted, now) && now.DataGone == wanted.DataGone && (now.Env, now.Tier, now.Class, now.Cluster, now.Ring, now.MovePhase) == (wanted.Env, wanted.Tier, wanted.Class, wanted.Cluster, wanted.Ring, wanted.MovePhase)));
        return asWanted ? now : wanted;
    }

    private static (int, string?, bool, string, string?, string?, int?, bool) Lasting(HubMove? move) =>
        (move?.Stop ?? 0, move?.Doubt, move?.HasDeparted ?? false, move?.Mark ?? ClosedMarks.None, move?.Build, move?.Copied, move?.CopiedStop, move?.Accepting ?? false);

    /// <summary>The event that goes with the row; null when the row, and who suspended it, are already as wanted.</summary>
    private static string? EventOf(Verdict verdict, RegistryRow? same, Tenant wanted)
    {
        // A held row refuses the ordinary resume by its mark; an ordinary suspension needs the event that lets it be lifted.
        var liftable = verdict.Kind != VerdictKind.Suspended || same?.Suspension == SuspensionOrigin.Operator || same?.Tenant.State != TenantStates.Suspended;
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
        list.Add((KeysName, s.Keys is null ? "NOT READ" : $"{s.Keys.Names.Count} names, {s.Keys.Digest}"));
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
        if (Names(e => e.Doubt is not null) is { Length: > 0 } inDoubt)
        {
            Line($"IN DOUBT, written as closed, and closed until their records are here or two people settle it: {inDoubt}");
        }
        Line(Keys is null ? "KEYS NOT READ: nobody looked in OpenBao, and this list does not say which keys there belong to nobody (read-transit-keys.sh, --transit-keys)."
            : Keys.Without.Count > 0 ? $"KEYS IN OPENBAO: NOT THE WHOLE LIST, or not of this hub's OpenBao: {Keys.Without.Count} tenants that live here have no key in it. See the end of this list."
            : Keys.Nobodys.Count > 0 ? $"KEYS OF NOBODY in OpenBao: {Keys.Nobodys.Count}, at the end of this list. The writing of this list deletes none: a person does, by name."
            : Keys.Unclear.Count > 0 ? $"Keys in OpenBao: {Keys.Unclear.Count} cannot be told yet, because their tenants are not decided. See the end of this list."
            : "Keys in OpenBao: none belongs to nobody.");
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
            if (e.Doubt is not null)
            {
                Field("DOUBT", e.Doubt);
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
                Field("with", $"name {w.DisplayName}, env {w.Env}, tier {w.Tier}, class {w.Class}, cluster {w.Cluster}, ring {w.Ring}, move {w.MovePhase ?? "none"}{(w.ProductWaits ? ", its product waits for the platform's part" : "")}{(TenantRules.LoginsInFile(w) is ({ } l, var v, var q) ? $", logins {l}{(v is { Count: > 0 } ? $"; {v} leave" : "")}, loginsRequest {q}" : "")}");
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
        if (Keys is not null)
        {
            sb.Append('\n');
            Line("KEYS IN OPENBAO, by their names in Transit; nobody read a key");
            foreach (var (key, why) in Keys.Nobodys)
            {
                Field("nobody", $"{key}: {why}. A person looks once more, then deletes it by name");
            }
            foreach (var (key, why) in Keys.Unclear)
            {
                Field("open", $"{key}: {why}");
            }
            foreach (var id in Keys.Without)
            {
                Field("lacks", $"no key tenant-{id}, and that tenant lives here");
            }
            if (Keys.Others.Count > 0)
            {
                Field("other", $"not of a tenant: {string.Join(", ", Keys.Others)}");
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

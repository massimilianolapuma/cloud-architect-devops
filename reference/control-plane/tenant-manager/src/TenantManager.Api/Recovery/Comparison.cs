using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Recovery;

/// <summary>Everything the comparison read. A cluster without a snapshot is declared lost; <paramref name="Known"/> null: declared missing.</summary>
public sealed record RecoverySources(
    IncidentFile Incident,
    IReadOnlyList<RegistryRow> Registry,
    RepositoryHead Head,
    IReadOnlyList<RemovedFile> Removals,
    KnownList? Known,
    IReadOnlyDictionary<string, ClusterSnapshot?> Clusters);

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
    string? Undecided);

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

    private Comparison(string incident, DateTimeOffset madeAt, IReadOnlyList<(string Name, string State)> sources, IReadOnlyList<Entry> entries)
    {
        (Incident, Sources, Entries) = (incident, sources, entries);
        Text = Render(madeAt);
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
        var rows = sources.Registry.ToDictionary(r => r.Tenant.Id, StringComparer.Ordinal);
        var files = sources.Head.Files.Select(f => TenantFile.Parse(f.Key, f.Value)).ToDictionary(f => f.Id, StringComparer.Ordinal);
        var offboards = sources.Removals.Where(r => r.Offboard)
            .Select(r => TenantFile.Parse($"tenants/{r.TenantId}.yaml", r.File))
            .GroupBy(f => f.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(f => f.Voice.Generation)!, StringComparer.Ordinal);
        var known = (sources.Known?.Tenants ?? []).ToDictionary(t => t.Id, StringComparer.Ordinal);

        var said = rows.Keys.Concat(files.Keys).Concat(offboards.Keys).Concat(known.Keys)
            .Concat(sources.Removals.Select(r => r.TenantId))
            .Concat(sources.Incident.Orders.Select(o => o.Tenant))
            .Concat(sources.Clusters.Values.OfType<ClusterSnapshot>().SelectMany(c => c.Tenants.Keys))
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => CopiesOf(rows.GetValueOrDefault(id), files.GetValueOrDefault(id), offboards.GetValueOrDefault(id), known.GetValueOrDefault(id)), StringComparer.Ordinal);
        var unread = said.OrderBy(t => t.Key, StringComparer.Ordinal)
            .SelectMany(t => t.Value.Select(s => s.Settings.Cluster).OfType<string>().Distinct(StringComparer.Ordinal)
                .Where(c => !sources.Clusters.ContainsKey(c)).Select(c => $"{c} (of {t.Key})")).ToList();
        if (unread.Count > 0)
        {
            throw new RecoveryRefusedException($"clusters that nobody read and nobody declared lost: {string.Join(", ", unread)}");
        }
        var entries = said.OrderBy(t => t.Key, StringComparer.Ordinal)
            .Select(t => EntryOf(t.Key, sources, madeAt, rows.GetValueOrDefault(t.Key), files.GetValueOrDefault(t.Key),
                offboards.GetValueOrDefault(t.Key), known.GetValueOrDefault(t.Key), t.Value))
            .ToList();
        return new Comparison(sources.Incident.Incident, madeAt, SourcesOf(sources), entries);
    }

    private static List<Said> CopiesOf(RegistryRow? row, TenantFile? file, TenantFile? offboard, KnownTenant? known)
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
        return said;
    }

    private static Entry EntryOf(string id, RecoverySources sources, DateTimeOffset madeAt, RegistryRow? row, TenantFile? file, TenantFile? offboard,
        KnownTenant? known, List<Said> said)
    {
        var incident = sources.Incident;
        var notes = new List<string>();
        var closings = incident.Closings(id);
        var opening = incident.OpeningOf(id);
        var voices = new List<Voice>();
        if (row is not null)
        {
            // A suspension with a purge that waits says "purge", as the last known list made from this row does.
            var says = Read.Of(row.Tenant.State) ?? throw new RecoveryRefusedException($"registry, {id}: unknown state");
            voices.Add(new Voice(Copies.Registry, row.Tenant.Generation, row.PurgeWaits && says < Closedness.Purge ? Closedness.Purge : says));
        }
        if (file is not null)
        {
            voices.Add(file.Voice);
        }
        if (offboard is not null)
        {
            voices.Add(new Voice(Copies.Offboard, offboard.Voice.Generation, Closedness.Deleted));
        }
        if (known is not null)
        {
            voices.Add(known.Voice);
        }
        if (file is null && sources.Removals.FirstOrDefault(r => r.TenantId == id) is { Offboard: false } gone)
        {
            // The removal says nothing; what the file said before it still closes.
            var last = TenantFile.Parse($"tenants/{id}.yaml", gone.File).Voice;
            notes.Add($"its file was removed by commit {gone.Commit}, which is not an offboarding; before that it said {Judgement.Text(last.Says)}/{last.Generation}");
            if (last.Says > Closedness.Active)
            {
                voices.Add(last with { Source = Copies.Removed });
            }
        }
        var (lost, onCluster, found) = OnClusters(id, sources.Clusters, said, notes);
        if (found is not null)
        {
            said = [.. said, new Said(Copies.Cluster, "cluster", onCluster!.Generation!.Value, found)];
        }
        var verdict = Judgement.Of(new TenantVoices([.. voices, .. closings], lost, onCluster, opening));
        var generation = verdict.Generation;

        var copies = new[] { Copies.Registry, Copies.File, Copies.Removed, Copies.Offboard, Copies.List }
            .Select(name => (Name: name, Voice: voices.FirstOrDefault(v => v.Source == name)))
            .Where(c => c.Name is not (Copies.Offboard or Copies.Removed) || c.Voice is not null)
            .Select(c => c.Voice is { } v ? Judgement.Text(v) : $"{c.Name} none")
            .Append(lost ? "cluster lost" : onCluster is null ? "cluster absent"
                : onCluster.Generation is { } g ? Judgement.Text(new Voice(Copies.Cluster, g, onCluster.Says!.Value)) : "cluster has something of it that does not say its generation")
            .Concat(closings.Select(Judgement.Text))
            .ToList();
        var oldKeys = OldKeys(row, verdict, incident.Incident);

        Entry Unwritten(string? undecided) => new(id, verdict, copies, row, null, null, null, oldKeys, notes, undecided);
        if (verdict.Kind == VerdictKind.Unknown)
        {
            return Unwritten(null);
        }
        if (verdict.Kind == VerdictKind.Open && opening?.Generation != generation
            && closings.FirstOrDefault(c => c.Generation != generation && c.Says == Closedness.Suspended) is { } misnamed)
        {
            return Unwritten($"the {misnamed.Source} suspends generation {misnamed.Generation}, and generation {generation} is open: name the right generation, with suspend or open");
        }
        var settings = SettingsOf(verdict, said, incident.SettingsFrom(id, generation), notes, out var unsettled);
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
            date = new[] { same?.Tenant.PurgeAfter, same?.Tenant.PurgeNotBefore, listed?.PurgeNotBefore }.Max();
            notes.Add("its keys stay until the purge is confirmed");
            if (same?.Tenant.PurgeWithdrawalBy is { } asked)
            {
                notes.Add($"{asked} asked to withdraw the purge: it is not confirmed before a second person answers that");
            }
        }
        var displayName = same?.Tenant.DisplayName ?? listed?.DisplayName;
        if (displayName is null)
        {
            displayName = id;
            notes.Add("display name unknown: the id stands for it");
        }

        var knewOfThePurge = voices.Concat(closings).Where(v => v.Generation == generation && v.Says >= Closedness.Purge).Select(Judgement.Text)
            .DefaultIfEmpty(Judgement.Text(new Voice(Copies.Cluster, generation, Closedness.Purge)));
        var wanted = Wanted(id, displayName, verdict, settings, same, date, madeAt, $"{incident.Incident}: {string.Join(", ", knewOfThePurge)}");
        var kind = EventOf(verdict, same, wanted) ?? (row!.Waiting.Count > 0 ? EventKinds.OutboxClosed : null);
        var detail = new JsonObject { ["incident"] = incident.Incident, ["reason"] = string.Join("; ", verdict.Reasons) };
        if (row is not null)
        {
            detail["from"] = $"{row.Tenant.State}/{row.Tenant.Generation}";
        }
        if (wanted.PurgeNotBefore is { } notBefore)
        {
            detail["purgeNotBefore"] = notBefore.ToString("O", CultureInfo.InvariantCulture);
        }
        if (NewOldKeys(row, verdict) is { } keys)
        {
            detail["oldKeysOfGeneration"] = keys;
        }

        var before = sources.Head.Files.GetValueOrDefault($"tenants/{id}.yaml");
        var content = verdict.Kind == VerdictKind.Deleted ? null : GitCliWriter.Render(OutboxProcessor.SpecOf(wanted));
        return new Entry(id, verdict, copies, row, kind is null ? null : new RowChange(wanted, kind, detail),
            before == content ? null : new FileChange(id, before, content), wanted, oldKeys, notes, null);
    }

    /// <summary>
    /// The tenant on the clusters. Lost: every cluster that its copies of the newest generation name is
    /// declared lost, and none that lives has it. Found on another cluster than its own, or on two:
    /// something of it exists, and that says no more.
    /// </summary>
    private static (bool Lost, ClusterVoice? Voice, TenantSettings? Found) OnClusters(string id, IReadOnlyDictionary<string, ClusterSnapshot?> clusters, List<Said> said, List<string> notes)
    {
        var newest = said.Count == 0 ? 0 : said.Max(s => s.Generation);
        var own = said.Where(s => s.Generation == newest).Select(s => s.Settings.Cluster).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var found = clusters.Values.OfType<ClusterSnapshot>().Where(c => c.Tenants.ContainsKey(id)).Select(c => (c.Name, Tenant: c.Tenants[id])).ToList();
        if (found.Count == 0)
        {
            return (own.Count > 0 && own.All(c => clusters[c] is null), null, null);
        }
        if (found.Any(f => f.Tenant.Ending))
        {
            notes.Add("something of it is being deleted on its cluster");
        }
        if (found.Count > 1 || (own.Count > 0 && !own.Contains(found[0].Name)))
        {
            notes.Add($"found on {string.Join(", ", found.Select(f => f.Name))}; its copies name {(own.Count == 0 ? "no cluster" : string.Join(", ", own))}");
            return (false, new ClusterVoice(null, null), null);
        }
        var (name, tenant) = found[0];
        return (false, tenant.Voice, tenant.Voice.Generation is null ? null : new TenantSettings(tenant.Env, tenant.Tier, null, name, null));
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
    private static Tenant Wanted(string id, string displayName, Verdict verdict, TenantSettings s, RegistryRow? same, DateTimeOffset? purgeNotBefore, DateTimeOffset madeAt, string purgeReason)
    {
        var held = verdict.Kind == VerdictKind.Held;
        var state = verdict.Kind switch
        {
            VerdictKind.Suspended or VerdictKind.Held => TenantStates.Suspended,
            VerdictKind.Deleted => TenantStates.Deleted,
            _ => s.Move is null ? TenantStates.Provisioning : TenantStates.Migrating,
        };
        var wanted = new Tenant(id, displayName, s.Env!, s.Tier!, s.Cluster!, state, verdict.Generation, madeAt, s.Move)
        {
            Class = s.Class!,
            Ring = s.Ring!,
            HeldPurge = held ? same?.Tenant.HeldPurge ?? new HeldPurge(verdict.Generation, madeAt, purgeReason) : null,
            PurgeNotBefore = purgeNotBefore,
            PurgeWithdrawalBy = held ? same?.Tenant.PurgeWithdrawalBy : null,
        };
        if (same?.Tenant is not { } now)
        {
            return wanted;
        }
        var asWanted = Read.Of(now.State) == Read.Of(state) && now.PurgeAfter is null && now.HeldPurge == wanted.HeldPurge
            && now.PurgeNotBefore == wanted.PurgeNotBefore && now.PurgeWithdrawalBy == wanted.PurgeWithdrawalBy
            && (verdict.Kind == VerdictKind.Deleted
                || (now.Env, now.Tier, now.Class, now.Cluster, now.Ring, now.MovePhase) == (wanted.Env, wanted.Tier, wanted.Class, wanted.Cluster, wanted.Ring, wanted.MovePhase));
        return asWanted ? now : wanted;
    }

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
            .Select(c => ($"cluster {c.Key}", c.Value is null ? "LOST, and a person said so" : $"{c.Value.Tenants.Count} tenants, {c.Value.Digest}")));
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

    private string Render(DateTimeOffset madeAt)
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
            + $"{Count(e => e.Verdict.Kind == VerdictKind.Held)} purges held, {Entries.Sum(e => e.OldKeys.Count)} old keys");
        Line($"Open after this: {(Names(e => e.Verdict.Kind == VerdictKind.Open) is { Length: > 0 } open ? open : "nobody")}");
        if (Names(e => e.Undecided is not null) is { Length: > 0 } undecided)
        {
            Line($"CANNOT BE WRITTEN: a person decides first on {undecided}");
        }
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

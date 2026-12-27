using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Recovery;

/// <summary>The comparison, or the writing of its list, stops: nothing more is written, and a person looks.</summary>
public sealed class RecoveryRefusedException(string message) : Exception(message);

/// <summary>The moment that a database was brought back to, as a person says it: a moment, <c>living</c> or <c>unknown</c>.</summary>
public sealed record RestoredTo(string Registry, string OpenBao)
{
    public const string Living = "living";
    public const string Unknown = "unknown";

    /// <summary>
    /// Step 8 of the runbook brings both back to one moment. If OpenBao is older, the keys of tenants that the
    /// registry already calls deleted are back, and nothing in the registry tells. True when both are known to
    /// be of one moment, false when a person does not know; two moments that differ are refused.
    /// </summary>
    public bool OneMoment()
    {
        var (registry, openBao) = (Moment(Registry, "registry"), Moment(OpenBao, "OpenBao"));
        if (registry == Unknown || openBao == Unknown)
        {
            return false;
        }
        return registry == openBao ? true
            : throw new RecoveryRefusedException($"the registry is of {registry} and OpenBao of {openBao}, not of one moment: keys of deleted tenants may be back, or keys in use may be missing (step 8)");
    }

    public string Text => $"registry {Moment(Registry, "registry")}, OpenBao {Moment(OpenBao, "OpenBao")}";

    private static string Moment(string said, string what) => said is Living or Unknown ? said
        : Read.Moment(said, $"moment of the {what}").ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture);
}

/// <summary>What a copy says of a tenant besides its state; null where it says nothing. <paramref name="Move"/> is a phase of <see cref="MovePhases"/>.</summary>
public sealed record TenantSettings(string? Env, string? Tier, string? Class, string? Cluster, string? Ring, string? Move = null);

/// <summary>Names of the copies, as the list prints them and as an order <c>settings</c> names them.</summary>
public static class Copies
{
    public const string Registry = "registry";
    public const string File = "tenant file";
    public const string Offboard = "offboard commit";

    /// <summary>The last content of a file that a commit removed without offboarding the tenant.</summary>
    public const string Removed = "removed file";
    public const string List = "last known list";
    public const string Incident = "incident file";
    public const string Cluster = "cluster";

    /// <summary>The hub's own store of the signed records of its moves (ADR 0018).</summary>
    public const string Records = "records of moves";
}

/// <summary>Strict reading of the JSON sources: what is missing or unclear refuses the file, it is never taken as silence.</summary>
internal static class Read
{
    public static JsonElement Root(string json, string what)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone()
                : throw new RecoveryRefusedException($"{what}: not a JSON object");
        }
        catch (JsonException ex)
        {
            throw new RecoveryRefusedException($"{what}: {ex.Message}");
        }
    }

    public static JsonElement? Optional(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static string? OptionalText(JsonElement e, string name) =>
        Optional(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static string Text(JsonElement e, string name, string what) =>
        OptionalText(e, name) is { } s && !string.IsNullOrWhiteSpace(s) && s.Length <= 200 && s == Printable(s) ? s
            : throw new RecoveryRefusedException($"{what}: {name} is missing, empty, too long or not printable");

    public static int Generation(JsonElement e, string what) =>
        Optional(e, "generation") is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var g) && g > 0 ? g
            : throw new RecoveryRefusedException($"{what}: generation must be a positive number");

    public static string TenantId(JsonElement e, string name, string what) =>
        OptionalText(e, name) is { } id && TenantIds.IsValid(id) ? id : throw new RecoveryRefusedException($"{what}: {name} is not a tenant id");

    /// <summary>A moment with its offset: without one it is another moment for every reader.</summary>
    public static DateTimeOffset Moment(string? text, string what) =>
        text is not null && HasOffset.IsMatch(text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.ToUniversalTime()
            : throw new RecoveryRefusedException($"{what}: not a date and hour with its offset, like 2026-12-24T10:00:00Z");

    private static readonly Regex HasOffset = new(@"T.*(Z|[+-]\d\d:\d\d)\z", RegexOptions.CultureInvariant);

    public static JsonElement[] Array(JsonElement e, string name, string what) =>
        Optional(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToArray() : throw new RecoveryRefusedException($"{what}: no list `{name}`");

    /// <summary>Text of others on the list that people sign: no character that hides, breaks or turns a line.</summary>
    public static string Printable(string text) => string.Concat(text.EnumerateRunes().Select(r =>
        Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
            || r == Rune.ReplacementChar ? "?" : r.ToString()));

    public static string Digest(string text) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>What a state of the registry says; null for a state that is not one.</summary>
    public static Closedness? Of(string? state) => state switch
    {
        TenantStates.Provisioning or TenantStates.Ready or TenantStates.Migrating or TenantStates.Failed => Closedness.Active,
        TenantStates.Suspended => Closedness.Suspended,
        // Closed here, whichever it is. What the records of the move say comes on top (Moves/MoveHistory.cs).
        TenantStates.Departing or TenantStates.Departed or TenantStates.Arriving or TenantStates.Refused => Closedness.Suspended,
        TenantStates.Deleting => Closedness.Purge,
        TenantStates.Deleted => Closedness.Deleted,
        _ => null,
    };
}

/// <summary>A file of the tenants repository. The chart and the service know more fields than an old file has.</summary>
public sealed partial record TenantFile(string Id, Voice Voice, TenantSettings Settings)
{
    private static readonly string[] MoveFields = ["oldCopy", "stop", "arrival", "arrivalChart", "copied", "accepting", "rehearsal", "encryptedColumns"];
    private static readonly string[] Fields = ["id", "env", "generation", "tier", "class", "cluster", "ring", "lifecycle", "move", "productWaits", "logins", "loginsLeave", "loginsRequest", .. MoveFields];

    /// <summary>The word of a move between hubs, or <c>rehearsal</c>; null for a file that shows none.</summary>
    public string? OfHubs { get; init; }

    /// <summary>The product of an open tenant waits (<see cref="Tenant.ProductIsHeldBack"/>).</summary>
    public bool ProductWaits { get; init; }

    /// <summary>The lists of the logins (ADR 0014); null where the file does not have one. <c>loginsLeave</c> alone goes with the owner's list, which is then said here.</summary>
    public LoginList? Logins { get; init; }

    public LoginList? LoginsLeave { get; init; }

    /// <summary>Of which request the lists are (<see cref="LoginsRequests"/>); null without a list, and for one from before this field.</summary>
    public string? LoginsRequest { get; init; }

    /// <summary>What it names are the logins of an earlier life, whose copy is removed here (<see cref="TenantRules.LoginsInFile"/>).</summary>
    public bool NamesTheLifeBefore => OfHubs == TenantRules.Prepared || (OfHubs == TenantStates.Refused && !CameHere);

    /// <summary>The generation of the `arrival` that a file of the source names.</summary>
    public int? Arrival { get; init; }

    public int? CopiedStop { get; init; }

    /// <summary>It names a chart or files of another hub: this generation came here, or was to.</summary>
    public bool CameHere { get; init; }

    /// <summary>It says that an old copy is removed here; or a closing order took that out, and the stop of that copy still shows it.</summary>
    public bool OldCopy { get; init; }

    public static TenantFile Parse(string path, string text)
    {
        RecoveryRefusedException Refused(string why) => new($"{path}: {why}");
        if (PathPattern().Match(path) is not { Success: true } match || !TenantIds.IsValid(match.Groups[1].Value))
        {
            throw Refused("not the file of a tenant");
        }
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (LinePattern().Match(line) is not { Success: true } m || !fields.TryAdd(m.Groups[1].Value, m.Groups[2].Value + m.Groups[3].Value))
            {
                throw Refused("a line is not one that the service writes");
            }
        }
        if (fields.Keys.FirstOrDefault(k => !Fields.Contains(k)) is { } unknown)
        {
            throw Refused($"field {unknown} is not known to this version");
        }
        if (fields.TryGetValue("productWaits", out var waits) && waits != "true")
        {
            throw Refused("productWaits is only ever true");
        }
        if (fields.GetValueOrDefault("id") != match.Groups[1].Value)
        {
            throw Refused("its id is not the one of its name");
        }
        if (!int.TryParse(fields.GetValueOrDefault("generation"), NumberStyles.None, CultureInfo.InvariantCulture, out var generation) || generation < 1)
        {
            throw Refused("no generation");
        }
        Closedness says = fields.GetValueOrDefault("lifecycle") switch
        {
            "active" => Closedness.Active,
            "suspended" => Closedness.Suspended,
            "purge" => Closedness.Purge,
            _ => throw Refused("no known lifecycle"),
        };
        var move = fields.GetValueOrDefault("move") switch
        {
            null => null,
            "standard-to-premium" => MovePhases.Copy,
            "standard-to-premium-retire" => MovePhases.Retire,
            var word when TenantRules.IsFileWord(word) => null,
            _ => throw Refused("unknown move"),
        };
        // Every word of a move closes the tenant, whatever its lifecycle says besides.
        if (TenantRules.IsFileWord(fields.GetValueOrDefault("move")) && says < Closedness.Suspended)
        {
            says = Closedness.Suspended;
        }
        int? InMap(string field, string name)
        {
            if (!fields.TryGetValue(field, out var map))
            {
                return null;
            }
            try
            {
                using var json = JsonDocument.Parse(map);
                return json.RootElement.TryGetProperty(name, out var number) && number.TryGetInt32(out var n) && n > 0 ? n : throw Refused($"{field} has no {name}");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                throw Refused($"{field} cannot be read");
            }
        }
        LoginList? ListIn(string field, int most)
        {
            if (!fields.TryGetValue(field, out var text))
            {
                return null;
            }
            try
            {
                // Only as the service writes it: every other spelling is somebody else's.
                return JsonSerializer.Deserialize<LoginList>(text) is { Count: > 0 } list && list.Count <= most && list.InFile == text ? list : throw Refused($"{field} is not a list that the service writes");
            }
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                throw Refused($"{field} cannot be read");
            }
        }
        var (logins, leave) = (ListIn("logins", LoginList.Most), ListIn("loginsLeave", LoginList.MostThatLeave));
        // The service writes `logins` with it. A file that lacks it is read as the tenant chart reads it: no list is the owner alone.
        logins ??= leave is null ? null : LoginList.OwnerAlone;
        if (leave?.Any(logins!.Contains) == true)
        {
            throw Refused("loginsLeave names a login that is in logins, or the owner of a tenant without a list");
        }
        // Without it the lists are of a request that nobody can tell. That is no reason not to read the file.
        if (fields.TryGetValue("loginsRequest", out var request) && (logins is null || !LoginsRequests.IsOne(request)))
        {
            throw Refused("loginsRequest is not one that the service writes beside logins");
        }
        return new TenantFile(match.Groups[1].Value, new Voice(Copies.File, generation, says), new TenantSettings(
            fields.GetValueOrDefault("env"), fields.GetValueOrDefault("tier"), fields.GetValueOrDefault("class"),
            fields.GetValueOrDefault("cluster"), fields.GetValueOrDefault("ring"), move))
        {
            ProductWaits = waits is not null,
            Logins = logins,
            LoginsLeave = leave,
            LoginsRequest = request,
            Arrival = InMap("arrival", "generation"), CopiedStop = InMap("copied", "stop"), CameHere = fields.ContainsKey("arrivalChart") || fields.ContainsKey("copied"), OldCopy = fields.ContainsKey("oldCopy") || (fields.ContainsKey("stop") && fields.GetValueOrDefault("move") is TenantRules.Prepared or TenantStates.Refused),
            OfHubs = TenantRules.IsFileWord(fields.GetValueOrDefault("move")) ? fields["move"] : fields.Keys.Any(MoveFields.Contains) ? "of a move" : null,
        };
    }

    [GeneratedRegex("^tenants/([^/]+)\\.yaml\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    [GeneratedRegex("^([a-zA-Z]+): (?:\"([^\"\\\\]*)\"|([0-9]+|true|\\{[^\\\\]*\\}|\\[[^\\\\]*\\]))\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LinePattern();
}

/// <summary>One tenant of the list. <paramref name="PurgeNotBefore"/>: the date of a purge that waits, if it is known.</summary>
public sealed record KnownTenant(string Id, string DisplayName, Voice Voice, TenantSettings Settings, DateTimeOffset? PurgeNotBefore, bool Migrating)
{
    public string? DataGone { get; init; }

    /// <summary>The state, word by word.</summary>
    public string State { get; init; } = "";

    /// <summary>Whether the id had left this hub for good; null on a list from before it said so, which is not a no.</summary>
    public bool? Departed { get; init; }

    /// <summary>The records that were missing when a comparison closed it (<see cref="HubMove.Doubt"/>); null for a tenant that was in no doubt.</summary>
    public string? Doubt { get; init; }
}

/// <summary>
/// The last known list, made every hour outside the platform from <c>GET /known-list</c>:
/// <c>{ "madeAt", "tenants" }</c>. Deleted tenants stay on it. Every entry says in <c>purge</c> whether a
/// purge of it <c>waits</c>, with a date or without one, or <c>none</c> does, and in <c>data</c> whether its
/// data is <c>gone</c>, <c>unknown</c>, or <c>unmarked</c>: an entry that does not say them is refused, and one that contradicts itself counts as the more closed.
/// </summary>
public sealed record KnownList(DateTimeOffset MadeAt, IReadOnlyList<KnownTenant> Tenants, string Digest)
{
    /// <summary>The head of the record store of the moves when the list was made; null when there was none, or on an older list.</summary>
    public string? RecordStore { get; init; }

    private const string What = "last known list";
    private const string Waits = "waits";
    private const string None = "none";
    private const string Unmarked = "unmarked";

    /// <summary>The list as the service writes it.</summary>
    public static JsonObject Write(IReadOnlyList<RegistryRow> rows, DateTimeOffset now, string? recordStore = null) => new()
    {
        ["madeAt"] = Text(now),
        ["recordStore"] = recordStore,
        ["tenants"] = new JsonArray(rows.Select(r => (JsonNode?)new JsonObject
        {
            ["id"] = r.Tenant.Id,
            ["displayName"] = r.Tenant.DisplayName,
            ["env"] = r.Tenant.Env,
            ["tier"] = r.Tenant.Tier,
            ["class"] = r.Tenant.Class,
            ["cluster"] = r.Tenant.Cluster,
            ["ring"] = r.Tenant.Ring,
            ["state"] = r.Tenant.State,
            ["generation"] = r.Tenant.Generation,
            ["purge"] = r.PurgeWaits ? Waits : None,
            ["data"] = r.DataGone ?? Unmarked,
            // Only what a record in the store backs: a departure that was never stored has left nothing.
            ["departed"] = r.Tenant.HubMove is { HasDeparted: true } move && (r.Tenant.State != TenantStates.Departed || move.Stored),
            ["purgeNotBefore"] = r.PurgeDate is { } date ? Text(date) : null,
            ["doubt"] = r.Tenant.HubMove?.Doubt,
        }).ToArray()),
    };

    public static KnownList Parse(string json)
    {
        var root = Read.Root(json, What);
        var tenants = Read.Array(root, "tenants", What).Select(t =>
        {
            var id = Read.TenantId(t, "id", What);
            var here = $"{What}, {id}";
            var state = Read.OptionalText(t, "state");
            var says = Read.Of(state) ?? throw new RecoveryRefusedException($"{here}: unknown state");
            var notBefore = Read.Optional(t, "purgeNotBefore") is { } date ? Read.Moment(date.ValueKind == JsonValueKind.String ? date.GetString() : null, here) : (DateTimeOffset?)null;
            var purge = Read.OptionalText(t, "purge");
            if (purge != Waits && notBefore is null && purge != None)
            {
                throw new RecoveryRefusedException($"{here}: it does not say whether a purge waits ({Waits} or {None})");
            }
            if ((purge == Waits || notBefore is not null) && says < Closedness.Purge)
            {
                says = Closedness.Purge;
            }
            var data = Read.OptionalText(t, "data");
            if (data is not (TenantData.Gone or TenantData.Unknown or Unmarked))
            {
                throw new RecoveryRefusedException($"{here}: it does not say whether the data is {TenantData.Gone}, {TenantData.Unknown} or {Unmarked}");
            }
            if (data != Unmarked && says < Closedness.Suspended)
            {
                says = Closedness.Suspended; // without its data nobody is open
            }
            var departed = Read.Optional(t, "departed");
            if (departed is { ValueKind: not (JsonValueKind.True or JsonValueKind.False) })
            {
                throw new RecoveryRefusedException($"{here}: departed is neither true nor false");
            }
            var tier = Read.Text(t, "tier", here);
            return new KnownTenant(id, Read.Text(t, "displayName", here), new Voice(Copies.List, Read.Generation(t, here), says),
                new TenantSettings(Read.Text(t, "env", here), tier, Read.Text(t, "class", here), Read.Text(t, "cluster", here), Read.Text(t, "ring", here)),
                // The row has the new tier from the copy on. Before that nothing of a change was begun.
                notBefore, state == TenantStates.Migrating && tier != Tiers.Standard) { DataGone = data == Unmarked ? null : data, State = state!, Doubt = Read.OptionalText(t, "doubt"), Departed = departed?.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } };
        }).ToList();
        return tenants.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() == tenants.Count
            ? new KnownList(Read.Moment(Read.OptionalText(root, "madeAt"), What), tenants, Read.Digest(json)) { RecordStore = Read.OptionalText(root, "recordStore") }
            : throw new RecoveryRefusedException($"{What}: a tenant is on it twice");
    }

    private static string Text(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture).Replace("+00:00", "Z", StringComparison.Ordinal);
}

/// <summary>One order in the incident file. <paramref name="From"/> belongs to <c>settings</c> only.</summary>
public sealed record IncidentOrder(string Tenant, int Generation, string Order, string By, DateTimeOffset At, string? From)
{
    public const string Suspend = "suspend";
    public const string Purge = "purge";
    public const string Open = "open";

    /// <summary>A person looked at the database of a tenant of which nobody could tell, and its data is there.</summary>
    public const string DataThere = "data-there";

    /// <summary>
    /// A person asked the other hub, and it has no record of this tenant that this store lacks; for an arrival also no `refused`. Two
    /// people who say so end a doubt. If the other hub has one, that is brought here instead. It answers a question, and opens nothing.
    /// </summary>
    public const string NoMove = "no-move";

    /// <summary>
    /// A person looked at both hubs: this id never lived here. Two people who say so of an id of which nothing is left but a file that cannot be
    /// believed bar it for ever, and nobody else waits for it any more. Of a generation that only a cluster has: it is given up, and held.
    /// </summary>
    public const string NeverHere = "never-here";

    /// <summary>Whether the order opens or closes; the others only answer a question of the list.</summary>
    public bool OpensOrCloses => Order is Suspend or Purge or Open;

    /// <summary>Which copy has the tenant's tier, move and place, when the copies differ or a tier change was under way.</summary>
    public const string Settings = "settings";
}

/// <summary>
/// The incident file of ADR 0016, as far as the comparison reads it: <c>incident</c>, and
/// <c>orders</c>, each with tenant, generation, order, name and hour, the newest last. A closing is a
/// voice like the others, and nothing later takes it back but an opening. An opening counts only while
/// no closing of that tenant follows it.
/// </summary>
public sealed record IncidentFile(string Incident, IReadOnlyList<IncidentOrder> Orders, string Digest)
{
    private static readonly string[] Fields = ["tenant", "generation", "order", "by", "at", "from"];
    private static readonly string[] Sources = ["registry", "file", "list", "cluster"];

    public static IncidentFile Parse(string json)
    {
        const string what = "incident file";
        var root = Read.Root(json, what);
        var orders = Read.Array(root, "orders", what).Select((o, i) =>
        {
            var here = $"{what}, order {i + 1}";
            if (o.ValueKind != JsonValueKind.Object || o.EnumerateObject().FirstOrDefault(p => !Fields.Contains(p.Name)) is { Value.ValueKind: not JsonValueKind.Undefined })
            {
                throw new RecoveryRefusedException($"{here}: only {string.Join(", ", Fields)} are known");
            }
            var order = Read.OptionalText(o, "order");
            var from = Read.OptionalText(o, "from");
            if (order is not (IncidentOrder.Suspend or IncidentOrder.Purge or IncidentOrder.Open or IncidentOrder.Settings or IncidentOrder.DataThere or IncidentOrder.NoMove or IncidentOrder.NeverHere))
            {
                throw new RecoveryRefusedException($"{here}: order must be suspend, purge, open, settings, data-there, no-move or never-here");
            }
            if (order == IncidentOrder.Settings ? !Sources.Contains(from) : Read.Optional(o, "from") is not null)
            {
                throw new RecoveryRefusedException($"{here}: settings, and only settings, names `from`: {string.Join(", ", Sources)}");
            }
            return new IncidentOrder(Read.TenantId(o, "tenant", here), Read.Generation(o, here), order, Read.Text(o, "by", here),
                Read.Moment(Read.OptionalText(o, "at"), here), from);
        }).ToList();
        for (var i = 1; i < orders.Count; i++)
        {
            if (orders[i].At < orders[i - 1].At)
            {
                throw new RecoveryRefusedException($"{what}: order {i + 1} is older than the one before it, so nobody can tell which name is the last");
            }
        }
        return new IncidentFile(Read.Text(root, "incident", what), orders, Read.Digest(json));
    }

    /// <summary>
    /// The closings by name, given the generations that a copy or a cluster knows. One of a generation that
    /// nobody knows is a voice until a later order names a known one: then it was a mistake, and is corrected.
    /// </summary>
    public IReadOnlyList<Voice> Closings(string tenant, IReadOnlySet<int> known) => ClosingOrders(tenant)
        .Where(c => known.Contains(c.Order.Generation) || !CorrectedAfter(tenant, c.At, known.Contains))
        .Select(c => new Voice($"{Copies.Incident} ({c.Order.By})", c.Order.Generation, c.Order.Order == IncidentOrder.Purge ? Closedness.Purge : Closedness.Suspended))
        .ToList();

    /// <summary>The first closing that names another generation than the one that wins, or one that nobody knows, and that no later order corrects.</summary>
    public IncidentOrder? Unfitting(string tenant, int winner, IReadOnlySet<int> known) => ClosingOrders(tenant)
        .Where(c => (c.Order.Generation != winner || !known.Contains(c.Order.Generation))
            && !CorrectedAfter(tenant, c.At, g => g == winner && known.Contains(g)))
        .Select(c => c.Order).FirstOrDefault();

    private IEnumerable<(IncidentOrder Order, int At)> ClosingOrders(string tenant) => Orders.Select((o, at) => (Order: o, At: at))
        .Where(o => o.Order.Tenant == tenant && o.Order.Order is (IncidentOrder.Suspend or IncidentOrder.Purge));

    private bool CorrectedAfter(string tenant, int at, Func<int, bool> right) =>
        Orders.Skip(at + 1).Any(o => o.Tenant == tenant && o.OpensOrCloses && right(o.Generation));

    public Opening? OpeningOf(string tenant) =>
        Orders.LastOrDefault(o => o.Tenant == tenant && o.OpensOrCloses) is { Order: IncidentOrder.Open } last
            ? new Opening(last.Generation, last.By)
            : null;

    /// <summary>Who looked and found the data of this generation there; null when nobody said so.</summary>
    public string? SawTheData(string tenant, int generation) =>
        Orders.LastOrDefault(o => o.Tenant == tenant && o.Generation == generation && o.Order == IncidentOrder.DataThere)?.By;

    /// <summary>Who says that the other hub has no record that is missing here. One name twice is one person.</summary>
    public IReadOnlyList<string> AskedTheOtherHub(string tenant, int generation, string order = IncidentOrder.NoMove) =>
        Orders.Where(o => o.Tenant == tenant && o.Generation == generation && o.Order == order).Select(o => o.By.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// The orders to close this tenant, counted for the id. The lives of one tenant that moves are one tenant: whoever closed it could not know
    /// which generation counts. A purge is of the generation that it names, but for a tenant in doubt, of which nothing is purged.
    /// </summary>
    public IncidentFile ForTheId(string tenant, int generation, bool inDoubt) => this with
    {
        Orders = Orders.Select(o => o.Tenant == tenant && (o.Order == IncidentOrder.Suspend || (inDoubt && o.Order == IncidentOrder.Purge)) ? o with { Generation = generation } : o).ToList(),
    };

    /// <summary>The newest answer to "which copy counts", and the generation that it is for.</summary>
    public IncidentOrder? SettingsOrder(string tenant) => Orders.LastOrDefault(o => o.Tenant == tenant && o.Order == IncidentOrder.Settings);

    public string? SettingsFrom(string tenant, int generation) =>
        Orders.LastOrDefault(o => o.Tenant == tenant && o.Generation == generation && o.Order == IncidentOrder.Settings)?.From;
}

/// <summary>A tenant as its cluster shows it.</summary>
public sealed record ClusterTenant(ClusterVoice Voice, string? Env, string? Tier, bool Ending)
{
    public const string DataThere = "there";

    /// <summary>What the <c>Database</c> object says of a standard tenant's data: <see cref="TenantData.Gone"/>, <see cref="DataThere"/>, or null for nothing.</summary>
    public string? Database { get; init; }

    /// <summary>There is a <c>Database</c> object, whatever it says.</summary>
    public bool DatabaseDeclared { get; init; }

    /// <summary>Without it only leftovers are there: the tenant is not.</summary>
    public bool HasNamespace { get; init; }

    /// <summary>The releases that have a login on the shared server: the <c>DatabaseRole</c> objects of the tenant, by their whole name.</summary>
    public IReadOnlyList<string> Logins { get; init; } = [];

    /// <summary>The Secret from which the owner's role takes its password; null when that object is not there.</summary>
    public string? OwnerSecret { get; init; }

    /// <summary>A premium tenant's own database cluster exists and is not being deleted.</summary>
    public bool OwnCluster { get; init; }
}

/// <summary>
/// A living cluster, as <c>reference/platform-recovery/read-cluster.sh</c> printed it: the namespaces of the
/// tenants, and anything else that is left of one. A person takes it with the cluster's certificate, because the new hub holds no
/// credential of any tenant's cluster before the list is signed (runbook, step 4).
/// </summary>
public sealed partial record ClusterSnapshot(string Name, IReadOnlyDictionary<string, ClusterTenant> Tenants, string Digest)
{
    /// <summary>What has to be asked of the cluster, for absence to mean absence.</summary>
    public static readonly string[] Asked = ["namespaces", "databases.postgresql.cnpg.io", "databaseroles.postgresql.cnpg.io", "clusters.postgresql.cnpg.io", "persistentvolumes"];

    /// <summary>How many objects of each kind the file has, for the list: a zero is for a person to notice.</summary>
    public string Counts { get; init; } = "";

    public static ClusterSnapshot Parse(string name, string json)
    {
        var what = $"cluster {name}";
        var root = Read.Root(json, what);
        if (Read.OptionalText(root, "kind")?.EndsWith("List", StringComparison.Ordinal) != true)
        {
            throw new RecoveryRefusedException($"{what}: not a list of kubectl");
        }
        if (Read.Optional(root, "metadata") is { } page && (Read.OptionalText(page, "continue") ?? "") != "")
        {
            throw new RecoveryRefusedException($"{what}: only the first page of the list; the tenants of the others would look absent");
        }
        var asked = Read.Optional(root, "asked") is { ValueKind: JsonValueKind.Array } kinds ? kinds.EnumerateArray().Select(k => k.ToString()).ToHashSet(StringComparer.Ordinal) : [];
        if (Asked.Where(k => !asked.Contains(k)).ToList() is { Count: > 0 } missing)
        {
            throw new RecoveryRefusedException($"{what}: the file does not say that the cluster was asked for {string.Join(", ", missing)}, so what it does not have may only be missing in the file: make it with reference/platform-recovery/read-cluster.sh");
        }
        var perKind = new Dictionary<string, int>(StringComparer.Ordinal);
        var tenants = new Dictionary<string, ClusterTenant>(StringComparer.Ordinal);
        var lines = new List<string>();
        var databases = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        var logins = new List<(string Id, string Release)>();
        var ownerSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var ownClusters = new HashSet<string>(StringComparer.Ordinal);
        var withNamespace = new HashSet<string>(StringComparer.Ordinal);
        var ofList = Read.OptionalText(root, "kind") is { } k && k != "List" ? k[..^4] : null; // NamespaceList and the like
        foreach (var item in Read.Array(root, "items", what))
        {
            var kind = Read.OptionalText(item, "kind") ?? ofList ?? throw new RecoveryRefusedException($"{what}: an object without a kind");
            perKind[kind] = perKind.GetValueOrDefault(kind) + 1;
            var metadata = Read.Optional(item, "metadata") ?? throw new RecoveryRefusedException($"{what}: an object without metadata");
            string? Label(string label) => Read.Optional(metadata, "labels") is { } l ? Read.OptionalText(l, $"tenant.cad/{label}") : null;
            var objectName = Read.OptionalText(metadata, "name") ?? "";
            var labelled = Label("id");
            var ending = Read.Optional(metadata, "deletionTimestamp") is not null;
            var ns = kind == "Namespace" ? objectName
                : kind == "PersistentVolume" && Read.Optional(item, "spec") is { } spec && Read.Optional(spec, "claimRef") is { } claim ? Read.OptionalText(claim, "namespace")
                : null;
            var named = ns?.StartsWith("tenant-", StringComparison.Ordinal) == true ? ns["tenant-".Length..] : null;
            var left = new ClusterTenant(new ClusterVoice(null, null), null, null, ending);
            foreach (var id in new[] { labelled, named }.OfType<string>().Distinct(StringComparer.Ordinal).Where(TenantIds.IsValid))
            {
                var seen = kind == "Namespace" && labelled == named && Speaks(Label("generation"), Label("lifecycle")) is { } voice
                    // One that is being deleted is no longer an active tenant, whatever its label says.
                    ? new ClusterTenant(ending && voice.Says == Closedness.Active ? voice with { Says = Closedness.Suspended } : voice, Label("env"), Label("tier"), ending)
                    : left;
                if (!tenants.TryGetValue(id, out var before) || before.Voice.Generation is null)
                {
                    tenants[id] = seen;
                }
                if (kind == "Namespace")
                {
                    withNamespace.Add(id);
                }
                string? data = null;
                if (kind == "Database")
                {
                    data = ending ? null : DataOf(item, metadata);
                    (databases.TryGetValue(id, out var all) ? all : databases[id] = []).Add(data);
                }
                else if (kind == "DatabaseRole")
                {
                    // One that is being deleted too: until it is gone, the login is there.
                    data = Read.Optional(item, "spec") is { } role && Read.Optional(role, "passwordSecret") is { } secret ? Read.OptionalText(secret, "name") : null;
                    if (LoginPattern().Match(objectName) is { Success: true } login && login.Groups[1].Value == id)
                    {
                        logins.Add((id, $"{login.Groups[2].Value}.{login.Groups[3].Value}"));
                    }
                    else if (objectName == $"tenant-{id}" && data is not null)
                    {
                        ownerSecrets[id] = data;
                    }
                }
                else if (kind == "Cluster" && objectName == $"tenant-{id}" && !ending)
                {
                    ownClusters.Add(id);
                }
                lines.Add($"{id} {kind} {objectName} {Read.OptionalText(metadata, "uid")} {Label("generation")} {Label("lifecycle")} {Label("env")} {Label("tier")} {ending} {data}");
            }
        }
        foreach (var id in tenants.Keys.ToList())
        {
            var all = databases.GetValueOrDefault(id) ?? [];
            tenants[id] = tenants[id] with
            {
                // Two objects for one tenant are not expected: the worse answer counts.
                Database = all.Contains(TenantData.Gone) ? TenantData.Gone : all.Count > 0 && all.All(d => d == ClusterTenant.DataThere) ? ClusterTenant.DataThere : null,
                DatabaseDeclared = all.Count > 0,
                OwnCluster = ownClusters.Contains(id),
                HasNamespace = withNamespace.Contains(id),
                Logins = logins.Where(l => l.Id == id).Select(l => l.Release).ToList(),
                OwnerSecret = ownerSecrets.GetValueOrDefault(id),
            };
        }
        lines.Sort(StringComparer.Ordinal);
        return new ClusterSnapshot(name, tenants, Read.Digest(string.Join('\n', lines)))
        {
            Counts = string.Join(", ", Asked.Select(k => (Plural: k.Split('.')[0], Kind: k))
                .Select(k => $"{perKind.Where(p => string.Equals(p.Key + "s", k.Plural, StringComparison.OrdinalIgnoreCase)).Sum(p => p.Value)} {k.Plural}")),
        };
    }

    /// <summary><c>tenant-&lt;id&gt;--r-&lt;a&gt;-&lt;b&gt;</c>. No id has two hyphens in a row, so a name is of one tenant only.</summary>
    [GeneratedRegex(@"^tenant-([a-z0-9]+(?:-[a-z0-9]+)*)--r-(0|[1-9][0-9]{0,3})-(0|[1-9][0-9]{0,3})\z", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();

    /// <summary>What was applied, as CloudNativePG reports it. "There" needs a report on this very declaration: an older one speaks of another.</summary>
    private static string? DataOf(JsonElement database, JsonElement metadata)
    {
        var ensure = Read.Optional(database, "spec") is { } spec ? Read.OptionalText(spec, "ensure") : null;
        if (Read.Optional(database, "status") is not { } status || Read.Optional(status, "applied") is not { ValueKind: JsonValueKind.True })
        {
            return null;
        }
        long? Number(JsonElement e, string name) => Read.Optional(e, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var value) ? value : null;
        return ensure == "absent" ? TenantData.Gone
            : ensure == "present" && Number(status, "observedGeneration") is { } seen && seen == Number(metadata, "generation") ? ClusterTenant.DataThere
            : null;
    }

    private static ClusterVoice? Speaks(string? generation, string? lifecycle)
    {
        Closedness? says = lifecycle switch
        {
            "active" => Closedness.Active,
            "suspended" => Closedness.Suspended,
            "purge" => Closedness.Purge,
            _ => null,
        };
        return says is not null && int.TryParse(generation, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && g > 0 ? new ClusterVoice(g, says) : null;
    }
}

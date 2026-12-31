using System.Text.Json;
using System.Text.RegularExpressions;
using TenantManager.Api.Domain;

namespace TenantManager.Api.Recovery;

/// <summary>
/// The names of the keys in OpenBao's Transit, as reference/platform-recovery/read-transit-keys.sh printed them. Names and
/// nothing else: whoever read them could read no key. A list that was not read is null where this is asked for, never an empty one.
/// </summary>
public sealed partial record TransitKeys(IReadOnlyList<string> Names, string Digest)
{
    private const string What = "names of the keys in OpenBao";

    public static TransitKeys Parse(string json)
    {
        var root = Read.Root(json, What);
        if (Read.OptionalText(root, "kind") != "TransitKeyNames")
        {
            throw new RecoveryRefusedException($"{What}: not a list that read-transit-keys.sh made");
        }
        var names = Read.Array(root, "keys", What).Select(k => k.ValueKind == JsonValueKind.String && k.GetString() is { Length: > 0 and <= 200 } name && name == Read.Printable(name) ? name
            : throw new RecoveryRefusedException($"{What}: one of them is not a name")).Order(StringComparer.Ordinal).ToList();
        return names.Distinct(StringComparer.Ordinal).Count() == names.Count ? new TransitKeys(names, Read.Digest(string.Join('\n', names)))
            : throw new RecoveryRefusedException($"{What}: a name is on it twice");
    }

    /// <summary>What each name is, beside what the list of the comparison leaves of its tenant. It decides nothing and writes nothing.</summary>
    public KeyFindings Beside(IReadOnlyList<Entry> entries)
    {
        var (nobodys, unclear, others) = (new List<(string, string)>(), new List<(string, string)>(), new List<string>());
        var byId = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var name in Names)
        {
            if (Pattern().Match(name) is not { Success: true } match || !TenantIds.IsValid(match.Groups[1].Value))
            {
                others.Add(name);
                continue;
            }
            int? move = match.Groups[2].Success ? int.TryParse(match.Groups[2].Value, out var g) ? g : 0 : null;
            switch (byId.GetValueOrDefault(match.Groups[1].Value))
            {
                case null:
                    nobodys.Add((name, "no source of this list knows such a tenant"));
                    break;
                case { Doubt: not null }:
                    unclear.Add((name, "its tenant is in doubt: look again once that is settled"));
                    break;
                case { Undecided: not null } or { Wanted: null }:
                    unclear.Add((name, "a person decides first what becomes of its tenant"));
                    break;
                case { Wanted: { } tenant }:
                    if ((move is null ? WhyNobodys(tenant) : WhyNobodys(tenant, move.Value)) is { } why)
                    {
                        nobodys.Add((name, why));
                    }
                    break;
            }
        }
        var there = Names.ToHashSet(StringComparer.Ordinal);
        var without = entries.Where(e => e is { Doubt: null, Undecided: null, AsRead.Tenant: { DataGone: null, State: TenantStates.Ready or TenantStates.Suspended }, Wanted: { DataGone: null, HeldPurge: null } w } && !TenantStates.IsOfMove(w.State) && w.State != TenantStates.Deleted && !there.Contains($"tenant-{e.Id}"))
            .Select(e => e.Id).ToList();
        return new KeyFindings(nobodys, unclear, others, without);
    }

    /// <summary>The tenant's own key. It stays after a departure, for the backups of that life; so it does for a return that was refused.</summary>
    private static string? WhyNobodys(Tenant t) => t.State switch
    {
        TenantStates.Deleted => $"the tenant is deleted, as generation {t.Generation}",
        TenantStates.Refused when t.HubMove?.Before is null => $"its arrival here as generation {t.Generation} was refused, and this hub has no tenant of that name",
        _ => null,
    };

    /// <summary>The pair of a move: the Job of the end or of the acceptance deletes it.</summary>
    private static string? WhyNobodys(Tenant t, int generation) =>
        t.Generation == generation && TenantRules.MoveUnderWay(t) == generation && t.State is not (TenantStates.Departing or TenantStates.Departed) ? null
            : $"no move to this hub as generation {generation} is under way";

    [GeneratedRegex("^tenant-([a-z0-9-]+?)(?:--move-([1-9][0-9]*))?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

/// <summary>
/// <paramref name="Nobodys"/>: keys that belong to no tenant and to no move under way, each with the reason. A person deletes them.
/// <paramref name="Unclear"/>: nobody can tell yet, because the list does not say what becomes of the tenant.
/// <paramref name="Others"/>: names that are not of a tenant. <paramref name="Without"/>: tenants that live here and have no key in the list:
/// it is then not the whole list, or not the one of this hub's OpenBao.
/// </summary>
public sealed record KeyFindings(IReadOnlyList<(string Key, string Why)> Nobodys, IReadOnlyList<(string Key, string Why)> Unclear, IReadOnlyList<string> Others, IReadOnlyList<string> Without);

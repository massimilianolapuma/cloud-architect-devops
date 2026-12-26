namespace TenantManager.Api.Recovery;

/// <summary>How closed a source says that a tenant is; the higher wins within one generation.</summary>
public enum Closedness
{
    Active,
    Suspended,
    Purge,
    Deleted,
}

/// <summary>What one copy says of a tenant: the registry, its file, an <c>offboard</c> commit, the last known list, the incident file.</summary>
public sealed record Voice(string Source, int Generation, Closedness Says);

/// <summary>
/// The tenant on its living cluster. Both null: something of it exists, but nothing that names its
/// generation and its lifecycle.
/// </summary>
public sealed record ClusterVoice(int? Generation, Closedness? Says);

/// <summary>A person opened this generation by name, in the incident file.</summary>
public sealed record Opening(int Generation, string By);

/// <summary><paramref name="Cluster"/> is null for a tenant that is absent; with <paramref name="ClusterLost"/> nobody can tell.</summary>
public sealed record TenantVoices(IReadOnlyList<Voice> Copies, bool ClusterLost, ClusterVoice? Cluster, Opening? Opened);

public enum VerdictKind
{
    /// <summary>No source knows a generation of this tenant: nothing is written, a person looks.</summary>
    Unknown,
    Open,
    Suspended,

    /// <summary>A purge that waits for a person: the tenant is closed and nothing of it is removed.</summary>
    Held,
    Deleted,

    /// <summary>It left for another hub (ADR 0018). Closed here, and opened by nobody: the tenant may be open there.</summary>
    Departed,

    /// <summary>It was coming from another hub. Closed: that one may have it, and may have it open.</summary>
    Arriving,

    /// <summary>Its arrival here has ended.</summary>
    Refused,
}

public sealed record Verdict(VerdictKind Kind, int Generation, IReadOnlyList<string> Reasons);

/// <summary>
/// The rule of the comparison (platform recovery, revision 5), pure. Nobody asks which copy is older:
/// <list type="number">
/// <item>the highest generation wins; an <c>offboard</c> commit speaks only for the one it removed;</item>
/// <item>within it, the more closed;</item>
/// <item>the living cluster only closes: a generation that only it knows is suspended, and so is a tenant
/// that should be active and is not there;</item>
/// <item>nothing is deleted while something of it exists: held;</item>
/// <item>an opening by name beats a suspension of its generation, never a purge.</item>
/// </list>
/// </summary>
public static class Judgement
{
    private static readonly string[] Says = ["active", "suspended", "purge", "deleted"];

    public static string Text(Closedness says) => Says[(int)says];

    /// <summary><c>source level/generation</c>, as the list prints every voice.</summary>
    public static string Text(Voice voice) => $"{voice.Source} {Text(voice.Says)}/{voice.Generation}";

    public static Verdict Of(TenantVoices voices)
    {
        var reasons = new List<string>();
        var cluster = voices.ClusterLost ? null : voices.Cluster;
        var known = cluster?.Generation is { } g ? g : 0;
        if (voices.Copies.Count == 0 && known == 0)
        {
            return new Verdict(VerdictKind.Unknown, 0, ["something of it is on the cluster, and no source names a generation: a person looks"]);
        }

        var generation = voices.Copies.Count == 0 ? 0 : voices.Copies.Max(v => v.Generation);
        var says = Closedness.Active;
        if (known > generation)
        {
            generation = known;
            says = Max(Closedness.Suspended, cluster!.Says ?? Closedness.Suspended);
            reasons.Add($"only the cluster knows generation {known}: closed until a person opens it by name");
        }
        else
        {
            var winners = voices.Copies.Where(v => v.Generation == generation).ToList();
            says = winners.Max(v => v.Says);
            reasons.Add($"generation {generation}, {Text(says)}: {Names(winners.Where(v => v.Says == says))}");
            if (known == generation && cluster!.Says > says)
            {
                says = cluster.Says.Value;
                reasons.Add($"the cluster runs it as {Text(says)}, which is more closed");
            }
        }
        var older = voices.Copies.Where(v => v.Generation < generation).ToList();
        if (older.Count > 0)
        {
            reasons.Add($"an earlier generation does not count: {Names(older)}");
        }

        if (!voices.ClusterLost && says == Closedness.Active && cluster?.Generation is null)
        {
            says = Closedness.Suspended;
            reasons.Add(cluster is null
                ? "it should be active and is not on its living cluster: closed until a person opens it by name"
                : "what is on its living cluster does not say its generation: closed until a person opens it by name");
        }
        if (cluster is not null && says == Closedness.Deleted)
        {
            says = Closedness.Purge;
            reasons.Add("not deleted: something of it is still on the cluster");
        }
        if (voices.Opened is { } opened)
        {
            var counts = opened.Generation == generation && says == Closedness.Suspended;
            reasons.Add(counts ? $"opened by name by {opened.By}"
                : opened.Generation != generation ? $"the opening by {opened.By} is for generation {opened.Generation} and does not count"
                : says == Closedness.Active ? $"opened by name by {opened.By}, and nothing closes it"
                : $"the opening by {opened.By} does not count: a purge is not opened by name");
            says = counts ? Closedness.Active : says;
        }
        return new Verdict((VerdictKind)((int)says + 1), generation, reasons);
    }

    private static Closedness Max(Closedness a, Closedness b) => a > b ? a : b;

    private static string Names(IEnumerable<Voice> voices) => string.Join(", ", voices.Select(Text));
}

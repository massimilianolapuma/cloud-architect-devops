using System.Text.RegularExpressions;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Moves;

/// <summary>Another hub, by the name that records use, and the fingerprint of the primary key of its tenant-manager.</summary>
public sealed class MovePeer
{
    public string Name { get; set; } = "";

    public string Fingerprint { get; set; } = "";
}

/// <summary>
/// Settings of the moves between hubs, section <c>Moves</c>. Without <see cref="Hub"/> the service knows no move.
/// The keys here count for records only: never put a peer's key where Argo CD looks for the key of commits.
/// </summary>
public sealed partial class MoveOptions
{
    /// <summary>The name of this hub. It is not the name of a cluster in Argo CD.</summary>
    public string Hub { get; set; } = "";

    public List<MovePeer> Peers { get; set; } = [];

    /// <summary>
    /// The hub that onboards new customers as long as no list of ids was signed: the source. Every hub has the
    /// same value, so a target that was given no list does not take that for an empty one.
    /// </summary>
    public string OnboardsFirst { get; set; } = "";

    /// <summary>Fingerprint of the emergency key of ADR 0012. It counts for one kind of record, a refusal by two people.</summary>
    public string EmergencyKey { get; set; } = "";

    /// <summary>The service's own key; that of <c>GitOps</c> if not set.</summary>
    public string SigningKey { get; set; } = "";

    /// <summary>GnuPG home with the service's key and the public keys of the peers; that of <c>GitOps</c> if not set.</summary>
    public string? GnupgHome { get; set; }

    /// <summary>The hub's own record store: URL or path of its Git repository (reference/provider-migration/store).</summary>
    public string StoreRemote { get; set; } = "";

    /// <summary>The service's own clone of the store.</summary>
    public string StoreWorkDir { get; set; } = "";

    public static MoveOptions? From(IConfiguration config)
    {
        var options = config.GetSection("Moves").Get<MoveOptions>();
        if (string.IsNullOrEmpty(options?.Hub))
        {
            return config.GetSection("Moves").GetChildren().Any(c => c.Value is not null || c.GetChildren().Any())
                ? throw new InvalidOperationException("Moves: there are settings, and Moves:Hub is not one of them")
                : null;
        }
        if (config.GetSection("GitOps").Get<GitOpsOptions>() is { } gitOps)
        {
            options.SigningKey = options.SigningKey.Length > 0 ? options.SigningKey : gitOps.SigningKey;
            options.GnupgHome ??= gitOps.GnupgHome;
        }
        options.Validate();
        return options;
    }

    /// <summary>Refuses settings under which one hub could speak for another.</summary>
    public void Validate()
    {
        var names = Peers.Select(p => p.Name).Append(Hub).ToList();
        var keys = Peers.Select(p => p.Fingerprint).Append(SigningKey).Append(EmergencyKey).ToList();
        var why = names.Any(n => !PlacementOptions.IsClusterName(n)) ? "Hub and the name of each peer are lowercase letters, digits and hyphens"
            : Peers.Count == 0 ? "at least one peer is needed"
            : names.Distinct(StringComparer.Ordinal).Count() != names.Count ? "two hubs have one name"
            : keys.Any(k => !FingerprintPattern().IsMatch(k)) ? "SigningKey, EmergencyKey and the key of each peer are whole fingerprints"
            : keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Count ? "one key stands for two"
            : !names.Contains(OnboardsFirst) ? "OnboardsFirst is not the name of one of the hubs"
            : null;
        if (why is not null)
        {
            throw new InvalidOperationException($"Moves: {why}");
        }
    }

    [GeneratedRegex("^([0-9A-Fa-f]{40}|[0-9A-Fa-f]{64})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintPattern();
}

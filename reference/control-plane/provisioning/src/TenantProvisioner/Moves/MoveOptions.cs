using System.Text.RegularExpressions;

namespace TenantProvisioner.Moves;

public enum MoveMode
{
    Pair,
    Out,
    In,
    Rehearsal,
    EndMove,
    Erasures,
}

/// <summary>
/// The arguments of the Jobs of a move, exactly as the tenant chart renders them (templates/move.yaml, and
/// <c>end-move</c> in templates/provisioning.yaml). The fence at the API server accepts the same ones. Whatever names
/// something has to be this tenant's; an argument of another mode is refused.
/// </summary>
public sealed partial record MoveOptions
{
    private static readonly string[] Bao = ["--openbao-address", "--openbao-ca-file", "--openbao-auth-mount", "--openbao-role", "--kv-mount", "--transit-mount"];
    private static readonly string[] Database = ["--tenant-namespace", "--credential-secret", "--db-host", "--db-name", "--db-ca-file", "--transit-key"];

    /// <summary>What may be missing: a tenant can have no encrypted column, and the chart does not give the folder yet.</summary>
    private static readonly string[] Optional = ["--encrypted-columns", "--move-folder"];

    public required MoveMode Mode { get; init; }
    public required string Tenant { get; init; }

    /// <summary>The generation of the tenant at this hub.</summary>
    public required long Generation { get; init; }

    /// <summary>What the lists are made for. Its generation is the source's, at both hubs. Null for <c>pair</c> and <c>end-move</c>.</summary>
    public ListHeader? Header { get; init; }

    public required string Pair { get; init; }
    public required string OpenBaoAddress { get; init; }
    public required string OpenBaoCaFile { get; init; }
    public required string OpenBaoRole { get; init; }
    public required BaoSettings Mounts { get; init; }

    public string SecretNamespace { get; init; } = "";
    public string SecretName { get; init; } = "";
    public string DbName { get; init; } = "";
    public DbEndpoint? Server { get; init; }

    /// <summary>In <c>in</c>: the hash of the source's result line, from the signed <c>copied</c> by way of the signed tenant file.</summary>
    public string? SourceResult { get; init; }

    /// <summary>In <c>in</c>: the mark of this load.</summary>
    public LoadMark? Mark { get; init; }

    /// <summary>In <c>out</c> and <c>rehearsal</c>: the public half from the signed <c>arrival</c>, base64 of its SubjectPublicKeyInfo.</summary>
    public string? PublicKey { get; init; }

    public IReadOnlyList<EncryptedColumn> Encrypted { get; init; } = [];

    /// <summary>Where the files of the move are. The chart has no argument for it yet.</summary>
    public string? Folder { get; init; }

    /// <summary>In <c>out</c>: how long it waits for the tenant's Pods to end. Zero without the argument: it looks once.</summary>
    public TimeSpan PodsWait { get; init; }

    /// <summary>In <c>out</c>: the logins of the releases, whose sessions end with the owner's. Null for a tenant without a list.</summary>
    public LoginList? Logins { get; init; }

    public static bool Knows(string mode) => mode is "pair" or "out" or "in" or "rehearsal" or "end-move" or "erasures";

    public static MoveOptions Parse(IReadOnlyList<string> args)
    {
        var mode = Array.IndexOf([.. args], "--mode") is var i and >= 0 && i + 1 < args.Count ? args[i + 1] : "";
        string[] own = mode switch
        {
            "pair" => ["--move-key"],
            "end-move" => ["--move-state"],
            "out" => [.. Database, "--stop", "--pods-wait-seconds", LoginList.Flag, "--move-entry", "--move-key", "--move-public-key", .. Optional],
            "rehearsal" => [.. Database, "--rehearsal", "--move-key", "--move-public-key", .. Optional],
            "in" => [.. Database, "--stop", "--rehearsal", "--source-generation", "--source-result", "--move-key", .. Optional],
            "erasures" => ["--stop", "--source-generation", "--source-result", "--move-folder"],
            _ => throw new ArgumentException($"unknown mode {mode}"),
        };
        var values = JobOptions.Read(args, ["--mode", "--tenant", "--generation", .. mode == "erasures" ? [] : Bao, .. own]);
        string Get(string flag) => values.TryGetValue(flag, out var v) && v.Length > 0 ? v : throw new ArgumentException($"missing {flag}");
        void Is(string flag, string expected)
        {
            if (Get(flag) != expected)
            {
                throw new ArgumentException($"{flag} {Get(flag)} is not tenant {Get("--tenant")}'s");
            }
        }

        var id = Get("--tenant");
        if (!TenantIds.IsValid(id))
        {
            throw new ArgumentException($"invalid tenant id {id}");
        }
        var generation = JobOptions.Number("--generation", Get("--generation"));
        if (mode == "erasures")
        {
            // No login, no key, no lock: a file is compared with a file.
            return new MoveOptions
            {
                Mode = MoveMode.Erasures, Tenant = id, Generation = generation, Pair = MoveNames.Pair(id, generation), OpenBaoAddress = "", OpenBaoCaFile = "", OpenBaoRole = "", Mounts = new BaoSettings(),
                Header = new ListHeader(id, JobOptions.Number("--source-generation", Get("--source-generation")), JobOptions.Number("--stop", Get("--stop"))),
                SourceResult = ResultHash(Get("--source-result")), Folder = Get("--move-folder"),
            };
        }
        var options = new MoveOptions
        {
            Mode = mode switch { "pair" => MoveMode.Pair, "out" => MoveMode.Out, "in" => MoveMode.In, "rehearsal" => MoveMode.Rehearsal, _ => MoveMode.EndMove },
            Tenant = id,
            Generation = generation,
            Pair = MoveNames.Pair(id, generation),
            OpenBaoAddress = BaoTls.Address(Get("--openbao-address")).OriginalString,
            OpenBaoCaFile = Get("--openbao-ca-file"),
            OpenBaoRole = Get("--openbao-role"),
            Mounts = new BaoSettings(Get("--kv-mount"), Get("--transit-mount"), Get("--openbao-auth-mount")),
        };
        if (mode == "end-move")
        {
            return Get("--move-state") == "refused" ? options : throw new ArgumentException("--mode end-move is for --move-state refused");
        }
        if (mode is "pair" or "in")
        {
            Is("--move-key", options.Pair); // made here, so it has the generation of this hub
        }
        else if (!PairName().IsMatch(Get("--move-key")) || !Get("--move-key").StartsWith(MoveNames.Key(id) + "--move-", StringComparison.Ordinal))
        {
            throw new ArgumentException($"--move-key {Get("--move-key")} is not a key pair of tenant {id}");
        }
        if (mode == "pair")
        {
            return options;
        }

        Is("--tenant-namespace", MoveNames.Key(id));
        Is("--transit-key", MoveNames.Key(id));
        Is("--db-name", TenantIds.DatabaseName(id));
        if (mode == "out")
        {
            Is("--move-entry", MoveNames.PasswordEntry(id));
        }
        var secret = JobOptions.SecretRef(Get("--credential-secret"), "--credential-secret");
        return options with
        {
            Pair = Get("--move-key"),
            Header = new ListHeader(id, mode == "in" ? JobOptions.Number("--source-generation", Get("--source-generation")) : generation, StopOf(mode, values)),
            SecretNamespace = secret[0],
            SecretName = secret[1],
            DbName = Get("--db-name"),
            Server = new DbEndpoint(Get("--db-host"), 5432, CaFile: Get("--db-ca-file")),
            SourceResult = mode == "in" ? ResultHash(Get("--source-result")) : null,
            Mark = mode == "in" ? new LoadMark(values.ContainsKey("--rehearsal"), JobOptions.Number("the number", values.GetValueOrDefault("--stop") ?? Get("--rehearsal")), ResultHash(Get("--source-result"))) : null,
            PublicKey = mode == "in" ? null : Get("--move-public-key"),
            Encrypted = values.ContainsKey("--encrypted-columns") ? Columns(Get("--encrypted-columns")) : [],
            Logins = values.ContainsKey(LoginList.Flag) ? LoginList.Parse(Get(LoginList.Flag)) : null,
            PodsWait = values.ContainsKey("--pods-wait-seconds") ? TimeSpan.FromSeconds(JobOptions.Number("--pods-wait-seconds", Get("--pods-wait-seconds"))) : TimeSpan.Zero,
            Folder = values.ContainsKey("--move-folder") ? Get("--move-folder") : null,
        };
    }

    internal static string ResultHash(string text) => Hash().IsMatch(text) ? text : throw new ArgumentException("--source-result is not a SHA-256");

    /// <summary>The number of a stop, or null for a rehearsal. A rehearsal's number is in the mark of its load; the lists say only that it is one.</summary>
    private static long? StopOf(string mode, Dictionary<string, string> values)
    {
        var stop = values.TryGetValue("--stop", out var s) ? JobOptions.Number("--stop", s) : (long?)null;
        var rehearsal = values.TryGetValue("--rehearsal", out var r) ? JobOptions.Number("--rehearsal", r) : (long?)null;
        return stop is null == rehearsal is null ? throw new ArgumentException($"--mode {mode} needs one of --stop and --rehearsal") : stop;
    }

    /// <summary><c>schema.table.column,...</c>. Names that need quotes for other characters cannot be written in a tenant file.</summary>
    private static List<EncryptedColumn> Columns(string text) =>
        [.. text.Split(',').Select(c => ColumnName().Match(c) is { Success: true } m
            ? new EncryptedColumn(m.Groups["table"].Value, m.Groups["column"].Value)
            : throw new ArgumentException($"--encrypted-columns: {c} is not schema.table.column"))];

    public override string ToString() => $"{Mode} tenant {Tenant}, generation {Generation}" + (Header is null ? "" : $", {Header}") + $", key pair {Pair}";

    [GeneratedRegex("^(?<table>[a-z0-9_]+\\.[a-z0-9_]+)\\.(?<column>[a-z0-9_]+)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnName();

    [GeneratedRegex("--move-[1-9][0-9]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PairName();

    [GeneratedRegex("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hash();
}

/// <summary>
/// How long the program works in each mode, a little less than the Job's own limit in the chart, so that it can still
/// say why it ends. The lists of a move grow with the data; the others do not.
/// </summary>
public static class ModeLimits
{
    public static TimeSpan Of(string mode) => mode switch
    {
        "out" => TimeSpan.FromMinutes(280), // 17100: the same work, and 45 minutes for the tenant's Pods
        "in" or "rehearsal" or "erasures" => TimeSpan.FromMinutes(235), // moveDeadlineSeconds: 14400
        "carry" => TimeSpan.FromDays(7), // a move's folder that is older is reported
        "freeze" or "end-sessions" => TimeSpan.FromSeconds(280), // 300
        _ => TimeSpan.FromMinutes(14), // 900; the pair has the limit of a move and does not need it
    };
}

using System.Globalization;

namespace TenantProvisioner;

public enum JobMode
{
    Provision,
    Deprovision,
}

/// <summary>The phase of a tier change from standard to premium the Job runs in (design D10).</summary>
public enum MovePhase
{
    /// <summary>Compare the copy with the frozen source, then switch the credential to the new cluster.</summary>
    Copy,

    /// <summary>Verify that the source database is gone.</summary>
    Retire,
}

/// <summary>The state of a move to another hub in which the provisioning Job runs.</summary>
public enum MoveState
{
    /// <summary>At the source: a stop begins, and its entry is made.</summary>
    Departing,

    /// <summary>At the target: the empty database is made ready for the load.</summary>
    Arriving,

    /// <summary>At the target, after the acceptance and for the life of this generation: the load is closed for good.</summary>
    Accepted,
}

/// <summary>Where the source of a tier change is: its credential Secret and its host.</summary>
public sealed record SourceRef(string SecretNamespace, string SecretName, string Host);

/// <summary>The Job's arguments, as the tenant chart renders them (templates/provisioning.yaml).</summary>
public sealed record JobOptions(
    JobMode Mode,
    TenantTarget Target,
    string SecretNamespace,
    string SecretName,
    string OpenBaoAddress,
    string OpenBaoCaFile,
    string OpenBaoAuthMount,
    string OpenBaoRole,
    BaoSettings Bao,
    string DbCaFile,
    MovePhase? Move = null,
    SourceRef? Source = null,
    string? SourceDbCaFile = null,
    MoveState? MoveState = null,
    long? Generation = null,
    long? Stop = null,
    Moves.LoadMark? Accepted = null,
    long? SourceGeneration = null,
    string? MoveFolder = null,
    bool KeepKey = false,
    LoginList? Logins = null)
{
    /// <summary>The tenant's server, with its CA.</summary>
    public DbEndpoint Database => new(Target.DbHost, Target.DbPort, CaFile: DbCaFile);

    /// <summary>The source of a tier change: another server, with a CA of its own.</summary>
    public DbEndpoint? SourceDatabase => Source is null ? null : new(Source.Host, 5432, CaFile: SourceDbCaFile);

    /// <summary>
    /// The source of a tier change was dropped before this Job ran: in the retire phase, and at a purge
    /// whatever the phase was.
    /// </summary>
    public bool SourceMustBeGone => Source is not null && (Mode == JobMode.Deprovision || Move == MovePhase.Retire);

    private static readonly string[] Flags =
    [
        "--mode", "--tenant", "--tier", "--credential-secret", "--db-host", "--db-name", "--tenant-namespace",
        "--openbao-address", "--openbao-ca-file", "--openbao-auth-mount", "--openbao-role", "--kv-mount", "--transit-mount",
        "--move-phase", "--source-credential-secret", "--source-db-host",
        "--db-ca-file", "--source-db-ca-file", "--move-state", "--generation", "--stop",
        "--source-result", "--source-stop", "--source-generation", "--move-folder", "--keep-key", LoginList.Flag,
    ];

    public static JobOptions Parse(IReadOnlyList<string> args)
    {
        var values = Read(args, Flags);
        string Get(string flag) => values.TryGetValue(flag, out var v) && v.Length > 0
            ? v
            : throw new ArgumentException($"missing {flag}");

        var mode = Get("--mode") switch
        {
            "provision" => JobMode.Provision,
            "deprovision" => JobMode.Deprovision,
            var m => throw new ArgumentException($"unknown mode {m}"),
        };
        var secret = SecretRef(Get("--credential-secret"), "--credential-secret");
        MovePhase? move = values.TryGetValue("--move-phase", out var phase)
            ? phase switch
            {
                "copy" => MovePhase.Copy,
                "retire" => MovePhase.Retire,
                _ => throw new ArgumentException($"unknown move phase {phase}"),
            }
            : null;
        SourceRef? source = null;
        if (move is not null)
        {
            var s = SecretRef(Get("--source-credential-secret"), "--source-credential-secret");
            source = new SourceRef(s[0], s[1], Get("--source-db-host"));
        }
        MoveState? state = values.ContainsKey("--move-state")
            ? Get("--move-state") switch
            {
                "departing" => TenantProvisioner.MoveState.Departing,
                "arriving" => TenantProvisioner.MoveState.Arriving,
                "accepted" => TenantProvisioner.MoveState.Accepted,
                var s => throw new ArgumentException($"--mode {Get("--mode")} knows no move state {s}"),
            }
            : null;
        long? generation = values.ContainsKey("--generation") ? Number("--generation", Get("--generation")) : null;
        long? stop = values.ContainsKey("--stop") ? Number("--stop", Get("--stop")) : null;
        if (state is null != generation is null || (state == TenantProvisioner.MoveState.Departing && stop is null))
        {
            throw new ArgumentException("--move-state and --generation belong together, and departing needs --stop");
        }
        if (state is not null && (mode != JobMode.Provision || move is not null))
        {
            throw new ArgumentException("--move-state is for --mode provision, without a tier change");
        }
        // Which result was accepted. The chart does not say it yet; the acceptance refuses an open load without it.
        string[] accepted = ["--source-result", "--source-stop", "--source-generation"];
        if (accepted.Append("--move-folder").Any(values.ContainsKey) && (state != TenantProvisioner.MoveState.Accepted || !accepted.All(values.ContainsKey)))
        {
            throw new ArgumentException("--source-result, --source-stop and --source-generation belong together, to --move-state accepted");
        }
        // Every argument has a value: the fence at the API server counts them in pairs.
        if (values.TryGetValue("--keep-key", out var keep) && (keep != "true" || mode != JobMode.Deprovision || Get("--tier") != "standard" || move is not null))
        {
            throw new ArgumentException("--keep-key true is for --mode deprovision of a standard tenant, without a tier change");
        }
        // A premium tenant has no list yet, and none during a tier change (ADR 0014).
        var logins = values.ContainsKey(LoginList.Flag) ? LoginList.Parse(Get(LoginList.Flag)) : null;
        if (logins is not null && (Get("--tier") != "standard" || move is not null))
        {
            throw new ArgumentException($"{LoginList.Flag} is for a standard tenant, without a tier change");
        }
        var host = Get("--db-host");
        var target = TenantTarget.Create(
            Get("--tenant"), Get("--tier"), Get("--db-name"), Get("--tenant-namespace"), host, 5432);
        return new JobOptions(
            mode, target, secret[0], secret[1],
            BaoTls.Address(Get("--openbao-address")).OriginalString, Get("--openbao-ca-file"), Get("--openbao-auth-mount"), Get("--openbao-role"),
            new BaoSettings(Get("--kv-mount"), Get("--transit-mount"), Get("--openbao-auth-mount")),
            Get("--db-ca-file"), move, source, move is null ? null : Get("--source-db-ca-file"),
            state, generation, stop,
            values.ContainsKey("--source-result") ? new Moves.LoadMark(false, Number("--source-stop", Get("--source-stop")), Moves.MoveOptions.ResultHash(Get("--source-result"))) : null,
            values.ContainsKey("--source-generation") ? Number("--source-generation", Get("--source-generation")) : null,
            values.ContainsKey("--move-folder") ? Get("--move-folder") : null, keep is not null, logins);
    }

    /// <summary>A generation or the number of a stop: from 1 up, written in one way only.</summary>
    internal static long Number(string flag, string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && n.ToString(CultureInfo.InvariantCulture) == text
            ? n
            : throw new ArgumentException($"{flag} {text} is not a number from 1 up");

    internal static Dictionary<string, string> Read(IReadOnlyList<string> args, IReadOnlyCollection<string> flags)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (!flags.Contains(args[i]) || i + 1 >= args.Count)
            {
                throw new ArgumentException($"unknown or incomplete argument {args[i]}");
            }
            if (!values.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException($"argument {args[i]} is there twice");
            }
        }
        return values;
    }

    internal static string[] SecretRef(string value, string flag)
    {
        var parts = value.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0))
        {
            throw new ArgumentException($"{flag} is <namespace>/<name>");
        }
        return parts;
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Mode} tenant {Target.Id} ({Target.Tier}), credential {SecretNamespace}/{SecretName}")
        + (Move is { } m ? $", move phase {m}, source {Source!.SecretNamespace}/{Source.SecretName}" : "")
        + (MoveState is { } s ? $", {s} with generation {Generation}" : "") + (Stop is { } n ? $", stop {n}" : "") + (KeepKey ? ", the transit key stays" : "") + (Logins is { } l ? $", logins {l}" : "");
}

/// <summary>
/// The Jobs that touch only a database on the shared cluster, with the tenant's own credential and no
/// OpenBao login: <c>freeze</c>, in the copy phase of a tier change, and <c>end-sessions</c>, before a
/// purge drops the database.
/// </summary>
public sealed record DatabaseJobOptions(string Mode, string TenantId, string SecretNamespace, string SecretName, string DbHost, string DbName, string DbCaFile, LoginList? Logins = null)
{
    public DbEndpoint Database => new(DbHost, 5432, CaFile: DbCaFile);

    private static readonly string[] Flags = ["--mode", "--tenant", "--credential-secret", "--db-host", "--db-name", "--db-ca-file", LoginList.Flag];

    public static DatabaseJobOptions Parse(IReadOnlyList<string> args)
    {
        var values = JobOptions.Read(args, Flags);
        string Get(string flag) => values.TryGetValue(flag, out var v) && v.Length > 0
            ? v
            : throw new ArgumentException($"missing {flag}");
        var mode = Get("--mode");
        if (mode is not ("freeze" or "end-sessions"))
        {
            throw new ArgumentException("--mode must be freeze or end-sessions");
        }
        if (mode == "freeze" && values.ContainsKey(LoginList.Flag))
        {
            throw new ArgumentException($"--mode freeze takes no {LoginList.Flag}: a tenant with a list does not change its tier");
        }
        var id = Get("--tenant");
        if (!TenantIds.IsValid(id))
        {
            throw new ArgumentException($"invalid tenant id {id}");
        }
        var db = Get("--db-name");
        if (db != TenantIds.DatabaseName(id))
        {
            throw new ArgumentException($"database {db} is not tenant {id}'s");
        }
        var secret = JobOptions.SecretRef(Get("--credential-secret"), "--credential-secret");
        return new DatabaseJobOptions(mode, id, secret[0], secret[1], Get("--db-host"), db, Get("--db-ca-file"),
            values.ContainsKey(LoginList.Flag) ? LoginList.Parse(Get(LoginList.Flag)) : null);
    }

    public override string ToString() => $"{Mode} tenant {TenantId}, database {DbName}, credential {SecretNamespace}/{SecretName}" + (Logins is { } l ? $", logins {l}" : "");
}

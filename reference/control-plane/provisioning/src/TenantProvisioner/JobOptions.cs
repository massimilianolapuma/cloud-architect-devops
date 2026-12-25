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

/// <summary>Where the source of a tier change is: its credential Secret and its host.</summary>
public sealed record SourceRef(string SecretNamespace, string SecretName, string Host);

/// <summary>The Job's arguments, as the tenant chart renders them (templates/provisioning.yaml).</summary>
public sealed record JobOptions(
    JobMode Mode,
    TenantTarget Target,
    string SecretNamespace,
    string SecretName,
    string OpenBaoAddress,
    string OpenBaoAuthMount,
    string OpenBaoRole,
    BaoSettings Bao,
    MovePhase? Move = null,
    SourceRef? Source = null,
    string? DbCaFile = null,
    string? SourceDbCaFile = null)
{
    /// <summary>The tenant's server. A CA argument that is empty stays one, and is refused when it is used.</summary>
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
        "--openbao-address", "--openbao-auth-mount", "--openbao-role", "--kv-mount", "--transit-mount",
        "--move-phase", "--source-credential-secret", "--source-db-host",
        "--db-ca-file", "--source-db-ca-file",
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
        var host = Get("--db-host");
        var target = TenantTarget.Create(
            Get("--tenant"), Get("--tier"), Get("--db-name"), Get("--tenant-namespace"), host, 5432);
        return new JobOptions(
            mode, target, secret[0], secret[1],
            Get("--openbao-address"), Get("--openbao-auth-mount"), Get("--openbao-role"),
            new BaoSettings(Get("--kv-mount"), Get("--transit-mount"), Get("--openbao-auth-mount")),
            move, source, values.GetValueOrDefault("--db-ca-file"), values.GetValueOrDefault("--source-db-ca-file"));
    }

    internal static Dictionary<string, string> Read(IReadOnlyList<string> args, IReadOnlyCollection<string> flags)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (!flags.Contains(args[i]) || i + 1 >= args.Count)
            {
                throw new ArgumentException($"unknown or incomplete argument {args[i]}");
            }
            values[args[i]] = args[i + 1];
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
        + (Move is { } m ? $", move phase {m}, source {Source!.SecretNamespace}/{Source.SecretName}" : "");
}

/// <summary>
/// The Jobs that touch only a database on the shared cluster, with the tenant's own credential and no
/// OpenBao login: <c>freeze</c>, in the copy phase of a tier change, and <c>end-sessions</c>, before a
/// purge drops the database.
/// </summary>
public sealed record DatabaseJobOptions(string Mode, string TenantId, string SecretNamespace, string SecretName, string DbHost, string DbName, string? DbCaFile = null)
{
    public DbEndpoint Database => new(DbHost, 5432, CaFile: DbCaFile);

    private static readonly string[] Flags = ["--mode", "--tenant", "--credential-secret", "--db-host", "--db-name", "--db-ca-file"];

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
        return new DatabaseJobOptions(mode, id, secret[0], secret[1], Get("--db-host"), db, values.GetValueOrDefault("--db-ca-file"));
    }

    public override string ToString() => $"{Mode} tenant {TenantId}, database {DbName}, credential {SecretNamespace}/{SecretName}";
}

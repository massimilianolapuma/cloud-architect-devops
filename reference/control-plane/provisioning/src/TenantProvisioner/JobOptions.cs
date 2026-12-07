using System.Globalization;

namespace TenantProvisioner;

public enum JobMode
{
    Provision,
    Deprovision,
}

/// <summary>The Job's arguments, as the tenant chart renders them (templates/provisioning.yaml).</summary>
public sealed record JobOptions(
    JobMode Mode,
    TenantTarget Target,
    string SecretNamespace,
    string SecretName,
    string OpenBaoAddress,
    string OpenBaoAuthMount,
    string OpenBaoRole,
    BaoSettings Bao)
{
    private static readonly string[] Flags =
    [
        "--mode", "--tenant", "--tier", "--credential-secret", "--db-host", "--db-name", "--tenant-namespace",
        "--tenant-service-account", "--openbao-address", "--openbao-auth-mount", "--openbao-role", "--kv-mount", "--transit-mount",
    ];

    public static JobOptions Parse(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (!Flags.Contains(args[i]) || i + 1 >= args.Count)
            {
                throw new ArgumentException($"unknown or incomplete argument {args[i]}");
            }
            values[args[i]] = args[i + 1];
        }
        string Get(string flag) => values.TryGetValue(flag, out var v) && v.Length > 0
            ? v
            : throw new ArgumentException($"missing {flag}");

        var mode = Get("--mode") switch
        {
            "provision" => JobMode.Provision,
            "deprovision" => JobMode.Deprovision,
            var m => throw new ArgumentException($"unknown mode {m}"),
        };
        var secret = Get("--credential-secret").Split('/');
        if (secret.Length != 2 || secret.Any(s => s.Length == 0))
        {
            throw new ArgumentException("--credential-secret is <namespace>/<name>");
        }
        var host = Get("--db-host");
        var target = TenantTarget.Create(
            Get("--tenant"), Get("--tier"), Get("--db-name"), Get("--tenant-namespace"), Get("--tenant-service-account"), host, 5432);
        return new JobOptions(
            mode, target, secret[0], secret[1],
            Get("--openbao-address"), Get("--openbao-auth-mount"), Get("--openbao-role"),
            new BaoSettings(Get("--kv-mount"), Get("--transit-mount"), Get("--openbao-auth-mount")));
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Mode} tenant {Target.Id} ({Target.Tier}), credential {SecretNamespace}/{SecretName}");
}

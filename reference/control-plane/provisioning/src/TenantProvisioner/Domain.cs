using System.Text.RegularExpressions;

namespace TenantProvisioner;

/// <summary>The identifier rule of ADR 0006 (CP-D13) and the names derived from it (design D4).</summary>
public static partial class TenantIds
{
    public static bool IsValid(string? id) =>
        id is not null && IdRule().IsMatch(id) && !id.Contains("--", StringComparison.Ordinal);

    /// <summary>PostgreSQL database and role: <c>tenant_&lt;id&gt;</c>, hyphens to underscores.</summary>
    public static string DatabaseName(string id) => "tenant_" + id.Replace('-', '_');

    [GeneratedRegex("^[a-z][a-z0-9-]{1,28}[a-z0-9]\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdRule();
}

/// <summary>The tenant as the Job sees it. <see cref="DbHost"/> and <see cref="DbPort"/> are what
/// the tenant's workloads use; they are written to OpenBao with the credential.</summary>
public sealed record TenantTarget(string Id, string Tier, string DbName, string Namespace, string DbHost, int DbPort)
{
    public static TenantTarget Create(string id, string tier, string dbName, string ns, string dbHost, int dbPort)
    {
        if (!TenantIds.IsValid(id))
        {
            throw new ArgumentException($"invalid tenant id {id}", nameof(id));
        }
        if (tier is not ("standard" or "premium"))
        {
            throw new ArgumentException($"invalid tier {tier}", nameof(tier));
        }
        if (dbName != TenantIds.DatabaseName(id))
        {
            throw new ArgumentException($"database {dbName} is not tenant {id}'s", nameof(dbName));
        }
        if (ns != $"tenant-{id}")
        {
            throw new ArgumentException($"namespace {ns} is not tenant {id}'s", nameof(ns));
        }
        return new TenantTarget(id, tier, dbName, ns, dbHost, dbPort);
    }

    public string BaoName => $"tenant-{Id}";
}

public sealed record DbCredential(string Username, string Password)
{
    public override string ToString() => $"DbCredential {{ Username = {Username} }}";
}

/// <summary>Where the Job connects to PostgreSQL (in the cluster, the tenant's own host).
/// <paramref name="CaFile"/> is the certificate of the server's CA. Without it no connection is made; see <see cref="DbTls"/>.
/// <paramref name="Encrypt"/> is false only in tests, to a loopback address: the cluster tests, which connect through a
/// kubectl port-forward (already inside the tunnel to the API server) from macOS, whose TLS
/// stack refuses CloudNativePG's TLS 1.3-only server.</summary>
public sealed record DbEndpoint(string Host, int Port, bool Encrypt = true, string? CaFile = null);

public sealed record BaoSettings(string KvMount = "secret", string TransitMount = "transit", string AuthMount = "kubernetes");

/// <summary>What a run changed and which postconditions it verified.</summary>
public sealed class Report
{
    public List<string> Changes { get; } = [];
    public List<string> Verified { get; } = [];
}

/// <summary>A postcondition did not hold after the run: the Job exits non-zero.</summary>
public sealed class PostconditionException(string message) : Exception(message);

/// <summary>The wait for the tenant's Pods ran out, and this run has not touched the login. The program ends with an exit code of its own.</summary>
public sealed class PodsLeftException(string tenant, int pods) : Exception($"tenant {tenant} still has {pods} Pod(s)");

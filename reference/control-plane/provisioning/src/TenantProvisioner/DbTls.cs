using System.Net;
using System.Security.Cryptography;
using Npgsql;

namespace TenantProvisioner;

/// <summary>
/// How every connection to PostgreSQL finds out who answers. Encryption alone does not say it: a server put in between
/// would get the login, what is read would come from it, and its errors would be believed.
/// <para>
/// <b>The certificate and its name</b> (verify-full), against the CA of the server, before anything is sent. There is
/// no way without a CA: until a sign-in has ended a server proves nothing by it, and an error comes before that. "The
/// database does not exist" from an impostor would pass for a purge that is done.
/// </para>
/// <para>
/// <b>SCRAM with channel binding</b>, and no other way to sign in: the server also proves that it knows the verifier of
/// this password, bound to that certificate. Both settings are needed: with channel binding alone, Npgsql 11 gives a
/// password in clear to a server that asks for it, and takes a server that lets everybody in.
/// </para>
/// </summary>
public static class DbTls
{
    /// <summary>What the server's log calls these sessions.</summary>
    public const string ProgramName = "tenant-provisioner";

    private const string ClusterSuffix = ".svc.cluster.local.";

    public static NpgsqlConnectionStringBuilder Builder(DbEndpoint server, DbCredential credential, string db)
    {
        var (host, mode, ca) = Checked(server);
        return new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = server.Port,
            Database = db,
            Username = credential.Username,
            Password = credential.Password,
            SslMode = mode,
            RootCertificate = ca,
            // Without encryption (tests, loopback only) there is no channel to bind to.
            ChannelBinding = mode == SslMode.Disable ? ChannelBinding.Disable : ChannelBinding.Require,
            RequireAuth = "ScramSHA256",
            GssEncryptionMode = GssEncryptionMode.Disable, // it would take the place of TLS
            ApplicationName = ProgramName, // to find its lines in the server's log
            Pooling = false,
        };
    }

    /// <summary>
    /// The same for a program that uses libpq. Every other PG variable goes: PGHOSTADDR or PGSERVICE would lead
    /// elsewhere. libpq knows the binding since PostgreSQL 13 and the required method since 16.
    /// </summary>
    public static string LibpqEnvironment(IDictionary<string, string?> environment, DbEndpoint server, DbCredential credential)
    {
        var (host, mode, ca) = Checked(server);
        foreach (var name in environment.Keys.Where(k => k.StartsWith("PG", StringComparison.Ordinal)).ToList())
        {
            environment.Remove(name);
        }
        environment["PGAPPNAME"] = ProgramName;
        environment["PGPASSWORD"] = credential.Password;
        environment["PGREQUIREAUTH"] = "scram-sha-256";
        environment["PGGSSENCMODE"] = "disable";
        environment["PGCHANNELBINDING"] = mode == SslMode.Disable ? "disable" : "require";
        environment["PGSSLMODE"] = mode == SslMode.Disable ? "disable" : "verify-full";
        if (ca is not null)
        {
            environment["PGSSLROOTCERT"] = ca;
        }
        return host;
    }

    /// <summary>
    /// True when the server itself said one of these codes. This is the one place where an error becomes evidence that
    /// a database is absent or a login refused. Its connection was opened by <see cref="Builder"/>, so the certificate
    /// was checked before the server could say anything; before TLS the driver makes no
    /// <see cref="PostgresException"/>. A network error, a timeout or a failure of TLS is none either, and says nothing.
    /// </summary>
    public static bool Says(DbEndpoint server, Exception e, params ReadOnlySpan<string> codes)
    {
        _ = Checked(server); // throws for a server that nobody could have opened with a check
        return e is PostgresException p && codes.Contains(p.SqlState);
    }

    private static (string Host, SslMode Mode, string? Ca) Checked(DbEndpoint server)
    {
        if (!server.Encrypt)
        {
            return IPAddress.TryParse(server.Host, out var address) && IPAddress.IsLoopback(address)
                ? (server.Host, SslMode.Disable, null)
                : throw new ArgumentException($"no connection without encryption to {server.Host}: only to a loopback address, in tests");
        }
        var ca = server.CaFile ?? throw new ArgumentException($"no connection to {server.Host} without the CA of that server");
        CheckCa(ca);
        return (NameInCertificate(server.Host), SslMode.VerifyFull, ca);
    }

    /// <summary>
    /// CloudNativePG's certificates hold <c>&lt;service&gt;.&lt;namespace&gt;</c>. The full name with a dot at the end,
    /// which the workloads use, is in none; without the dot a search domain can answer it
    /// (reference/gitops/bootstrap/values/openbao.yaml).
    /// </summary>
    private static string NameInCertificate(string host)
    {
        if (host.EndsWith(ClusterSuffix, StringComparison.Ordinal) && host[..^ClusterSuffix.Length] is var name && name.Count(c => c == '.') == 1)
        {
            return name;
        }
        return host.EndsWith('.') ? throw new ArgumentException($"no certificate holds the name {host}") : host;
    }

    /// <summary>A CA that cannot be used is an error, never a reason to go on without it.</summary>
    internal static void CheckCa(string path)
    {
        try
        {
            KubernetesSecrets.LoadCa(path);
            if (File.ReadAllText(path).Contains("PRIVATE KEY", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("it holds a private key: only the certificate may be handed out");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            throw new ArgumentException($"the CA file \"{path}\" cannot be used: {Failures.Describe(e)}", e);
        }
    }
}

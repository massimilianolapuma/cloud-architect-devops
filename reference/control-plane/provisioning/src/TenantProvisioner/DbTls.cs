using System.Net;
using System.Security.Cryptography;
using Npgsql;

namespace TenantProvisioner;

/// <summary>
/// How every connection to PostgreSQL finds out who answers. Encryption alone does not say it: a server put in between
/// would get the login, and what is read would come from it.
/// <para>
/// <b>Always</b>: SCRAM with channel binding, and no other way to sign in. The server has to prove that it knows the
/// verifier of this password, and the proof is bound to the certificate of this TLS connection, so nobody can pass it
/// on. Both settings are needed: with channel binding alone, Npgsql 11 gives a password in clear to a server that asks
/// for it, and takes a server that lets everybody in.
/// </para>
/// <para>
/// <b>With a CA file</b>: also the certificate and its name (verify-full). It is checked before anything is sent.
/// Without it the name of the role and the start of the exchange go to whoever answers, and whoever knows the
/// password or its verifier (a tenant's own people, a stolen backup of the server) can answer as the database.
/// </para>
/// </summary>
public static class DbTls
{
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
        environment["PGPASSWORD"] = credential.Password;
        environment["PGREQUIREAUTH"] = "scram-sha-256";
        environment["PGGSSENCMODE"] = "disable";
        environment["PGCHANNELBINDING"] = mode == SslMode.Disable ? "disable" : "require";
        environment["PGSSLMODE"] = mode switch { SslMode.Disable => "disable", SslMode.VerifyFull => "verify-full", _ => "require" };
        if (ca is not null)
        {
            environment["PGSSLROOTCERT"] = ca;
        }
        return host;
    }

    /// <summary>A move carries a whole tenant between two hubs: its modes work only with a CA. Loopback without encryption is for tests.</summary>
    public static DbEndpoint ForMove(DbEndpoint server)
    {
        var (_, mode, _) = Checked(server);
        return mode is SslMode.VerifyFull or SslMode.Disable ? server
            : throw new ArgumentException($"a move needs the CA of the database server {server.Host}");
    }

    private static (string Host, SslMode Mode, string? Ca) Checked(DbEndpoint server)
    {
        if (!server.Encrypt)
        {
            return IPAddress.TryParse(server.Host, out var address) && IPAddress.IsLoopback(address)
                ? (server.Host, SslMode.Disable, null)
                : throw new ArgumentException($"no connection without encryption to {server.Host}: only to a loopback address, in tests");
        }
        if (server.CaFile is not { } ca)
        {
            return (server.Host, SslMode.Require, null);
        }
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

    /// <summary>A CA that was given and cannot be used is an error, never a reason to go on without it.</summary>
    private static void CheckCa(string path)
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
            throw new ArgumentException($"the CA file \"{path}\" cannot be used: {e.Message}", e);
        }
    }
}

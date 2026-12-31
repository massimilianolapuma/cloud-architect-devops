using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace TenantProvisioner;

/// <summary>
/// How a Job finds out that OpenBao answers, before its token or a password leaves: the certificate and the name in it,
/// against the CA of OpenBao and no other. There is no way without: no address but <c>https://</c>, no missing CA, and
/// no switch that leaves the check out.
/// </summary>
public static class BaoTls
{
    public static HttpClient Client(string address, string caFile) => Client(address, caFile, null);

    /// <summary><paramref name="at"/>: where the connection goes instead, for a test through a port-forward. The name that is checked stays that of the address.</summary>
    internal static HttpClient Client(string address, string caFile, EndPoint? at)
    {
        var uri = Address(address);
        DbTls.CheckCa(caFile);
        // The platform's address ends with a dot, so that no search domain answers it. A certificate holds the name
        // without: so the connection goes to the one, and the check asks for the other.
        var named = new UriBuilder(uri) { Host = uri.Host.TrimEnd('.') }.Uri;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, // a variable of the environment would lead elsewhere
            AllowAutoRedirect = false,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(at ?? new DnsEndPoint(uri.Host, uri.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.AddRange(KubernetesSecrets.LoadCa(caFile));
        handler.SslOptions.CertificateChainPolicy = policy;
        return new HttpClient(handler) { BaseAddress = named, Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>The address, if it is one with TLS.</summary>
    internal static Uri Address(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : throw new ArgumentException($"--openbao-address \"{address}\" does not begin with https://: OpenBao is reached with TLS only");
}

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TenantProvisioner.Tests;

/// <summary>Who answers for OpenBao is checked before a token or a password leaves: against servers that listen here.</summary>
public sealed class BaoTlsTests : IDisposable
{
    private const string Name = "openbao.openbao.svc.cluster.local";
    private const string Address = $"https://{Name}.:8200"; // as the chart has it, with the dot at the end
    private readonly TestCa _ca = new();

    public void Dispose() => _ca.Dispose();

    /// <summary>A server that answers one request with 200, or <paramref name="answer"/>. `Asked` is what it could read.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _serves;

        public Server(X509Certificate2? certificate, string answer = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}")
        {
            _listener.Start();
            _serves = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        try
                        {
                            await AnswerAsync(client.GetStream(), certificate, answer);
                        }
                        catch (Exception e) when (e is IOException or AuthenticationException)
                        {
                            // the client went away: what these tests want to see
                        }
                    }
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // closed
                }
            });
        }

        public string Asked { get; private set; } = "";

        public EndPoint EndPoint => _listener.LocalEndpoint;

        private async Task AnswerAsync(Stream stream, X509Certificate2? certificate, string answer)
        {
            if (certificate is not null)
            {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(certificate);
                stream = tls;
            }
            var buffer = new byte[4096];
            while (!Asked.Contains("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(buffer) is > 0 and var n)
            {
                Asked += Encoding.ASCII.GetString(buffer, 0, n);
                if (certificate is null)
                {
                    break; // a greeting of TLS has no end that a server without TLS knows
                }
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
            await stream.FlushAsync();
        }

        public void Dispose() => _listener.Dispose();
    }

    private static async Task<HttpStatusCode> AskAsync(Server server, string ca)
    {
        using var http = BaoTls.Client(Address, ca, server.EndPoint);
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/secret/data/x");
        request.Headers.Add("X-Vault-Token", "the-token");
        using var response = await http.SendAsync(request, CancellationToken.None);
        return response.StatusCode;
    }

    [Fact]
    public async Task TheRightCaAndName_Pass_AlsoWithTheDotAtTheEnd()
    {
        using var server = new Server(_ca.Issue("openbao.openbao.svc", Name).Certificate);

        Assert.Equal(HttpStatusCode.OK, await AskAsync(server, _ca.File));
        Assert.Contains("the-token", server.Asked, StringComparison.Ordinal);
        Assert.Contains($"Host: {Name}:8200", server.Asked, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnotherCa_AnotherName_AndNoTls_AreRefused_BeforeAnythingIsSent()
    {
        using var other = new TestCa();
        foreach (var certificate in new[]
        {
            other.Issue(Name).Certificate,
            _ca.Issue("openbao.elsewhere.svc.cluster.local").Certificate,
            _ca.Issue("127.0.0.1").Certificate, // where the connection goes, which is not whom we asked for
            null,
        })
        {
            using var server = new Server(certificate);

            await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync(server, _ca.File));
            Assert.DoesNotContain("the-token", server.Asked, StringComparison.Ordinal);
        }
    }

    /// <summary>Two CAs in one file: how a CA is changed without a stop.</summary>
    [Fact]
    public async Task DuringAChangeOfTheCa_BothPass()
    {
        using var next = new TestCa();
        await File.AppendAllTextAsync(_ca.File, "\n" + await File.ReadAllTextAsync(next.File, CancellationToken.None), CancellationToken.None);
        foreach (var ca in new[] { _ca, next })
        {
            using var server = new Server(ca.Issue(Name).Certificate);

            Assert.Equal(HttpStatusCode.OK, await AskAsync(server, _ca.File));
        }
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed()
    {
        using var server = new Server(_ca.Issue(Name).Certificate, "HTTP/1.1 307 Temporary Redirect\r\nLocation: https://elsewhere.example/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        Assert.Equal(HttpStatusCode.TemporaryRedirect, await AskAsync(server, _ca.File));
    }

    [Theory]
    [InlineData("http://openbao.openbao.svc.cluster.local.:8200")]
    [InlineData("HTTP://openbao:8200")]
    [InlineData("openbao:8200")]
    [InlineData("")]
    public void AnAddressWithoutTls_IsRefused(string address) =>
        Assert.Contains("https://", Assert.Throws<ArgumentException>(() => BaoTls.Client(address, _ca.File)).Message, StringComparison.Ordinal);

    [Fact]
    public void ACaThatCannotBeUsed_IsRefused()
    {
        var (_, pem, key) = _ca.Issue(Name);
        var file = Path.GetTempFileName();
        try
        {
            foreach (var text in new[] { "", "not a certificate", pem + "\n" + key })
            {
                File.WriteAllText(file, text);
                Assert.Contains("cannot be used", Assert.Throws<ArgumentException>(() => BaoTls.Client(Address, file)).Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(file);
        }
        Assert.Throws<ArgumentException>(() => BaoTls.Client(Address, file));
    }

    // ---- the arguments

    private static readonly string[] Provision =
    [
        "--mode", "provision", "--tenant", "acme", "--tier", "standard", "--credential-secret", "data/tenant-acme-db",
        "--db-host", "shared-rw.data.svc.cluster.local.", "--db-name", "tenant_acme", "--db-ca-file", "/ca", "--tenant-namespace", "tenant-acme",
        "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner", "--kv-mount", "secret", "--transit-mount", "transit",
    ];

    private static readonly string[] Pair =
    [
        "--mode", "pair", "--tenant", "acme", "--generation", "5", "--move-key", "tenant-acme--move-5",
        "--openbao-auth-mount", "kubernetes", "--openbao-role", "tenant-move", "--kv-mount", "secret", "--transit-mount", "transit",
    ];

    [Fact]
    public void AddressAndCa_AreArguments_OfEveryJobThatSignsIn()
    {
        string[] bao = ["--openbao-address", Address, "--openbao-ca-file", "/openbao-ca/ca.crt"];

        Assert.Equal((Address, "/openbao-ca/ca.crt"), JobOptions.Parse([.. Provision, .. bao]) is var o ? (o.OpenBaoAddress, o.OpenBaoCaFile) : default);
        Assert.Equal((Address, "/openbao-ca/ca.crt"), TenantProvisioner.Moves.MoveOptions.Parse([.. Pair, .. bao]) is var m ? (m.OpenBaoAddress, m.OpenBaoCaFile) : default);
    }

    /// <summary>The Job ends here: before it reads a Secret of Kubernetes, and long before it would send one.</summary>
    [Theory]
    [InlineData("--openbao-ca-file", "--openbao-address", Address)]
    [InlineData("--openbao-ca-file", "--openbao-address", Address, "--openbao-ca-file", "")]
    [InlineData("https://", "--openbao-address", "http://openbao.openbao.svc.cluster.local.:8200", "--openbao-ca-file", "/ca")]
    public void WithoutTheCa_OrWithoutTls_NothingStarts(string said, params string[] bao)
    {
        Assert.Contains(said, Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Provision, .. bao])).Message, StringComparison.Ordinal);
        Assert.Contains(said, Assert.Throws<ArgumentException>(() => TenantProvisioner.Moves.MoveOptions.Parse([.. Pair, .. bao])).Message, StringComparison.Ordinal);
    }
}

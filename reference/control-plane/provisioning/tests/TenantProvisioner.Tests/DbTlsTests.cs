using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>
/// Who answers as the database. The driver runs for real, against a server on the loopback address that speaks
/// PostgreSQL's protocol up to the end of the sign-in, honest or not. No PostgreSQL is needed.
/// </summary>
public sealed class DbTlsTests : IDisposable
{
    private const string Password = "the tenant's password";
    private readonly TestCa _ca = new();

    public void Dispose() => _ca.Dispose();

    private enum Server { Honest, LetsIn, AsksForThePassword, OffersNoBinding, DoesNotKnowThePassword }

    /// <summary>One connection. <see cref="SignedIn"/> is true when the client went on to work with this server.</summary>
    private sealed class Listener : IAsyncDisposable
    {
        private readonly TcpListener _tcp = new(IPAddress.Loopback, 0);
        private readonly Task _run;

        public Listener(Server kind, X509Certificate2 certificate)
        {
            _tcp.Start();
            _run = RunAsync(kind, certificate);
        }

        public int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;
        public bool SignedIn { get; private set; }
        public List<string> Received { get; } = [];

        private async Task RunAsync(Server kind, X509Certificate2 certificate)
        {
            try
            {
                using var client = await _tcp.AcceptTcpClientAsync();
                var plain = client.GetStream();
                await plain.ReadExactlyAsync(new byte[8]); // the request for TLS
                await plain.WriteAsync("S"u8.ToArray());
                await using var tls = new SslStream(plain);
                await tls.AuthenticateAsServerAsync(certificate);
                await tls.ReadExactlyAsync(new byte[await LengthAsync(tls)]); // the start-up message
                switch (kind)
                {
                    case Server.LetsIn:
                        await LetInAsync(tls);
                        break;
                    case Server.AsksForThePassword:
                        await SendAsync(tls, 3, []);
                        await ReadAsync(tls);
                        await LetInAsync(tls);
                        break;
                    case Server.OffersNoBinding:
                        await SendAsync(tls, 10, "SCRAM-SHA-256\0\0"u8.ToArray());
                        await ReadAsync(tls);
                        break;
                    default:
                        await ScramAsync(tls, certificate, kind == Server.Honest ? Password : "a guess");
                        break;
                }
                await tls.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
            {
                // The client went away: the tests look at what it had sent before.
            }
        }

        private async Task ScramAsync(SslStream tls, X509Certificate2 certificate, string password)
        {
            await SendAsync(tls, 10, "SCRAM-SHA-256-PLUS\0SCRAM-SHA-256\0\0"u8.ToArray());
            var first = await ReadAsync(tls);
            var bare = first[first.IndexOf("n=", StringComparison.Ordinal)..];
            var salt = new byte[16];
            var serverFirst = $"r={bare[(bare.IndexOf("r=", StringComparison.Ordinal) + 2)..]}server,s={Convert.ToBase64String(salt)},i=4096";
            await SendAsync(tls, 11, Encoding.UTF8.GetBytes(serverFirst));
            var final = await ReadAsync(tls);
            var withoutProof = final[..final.IndexOf(",p=", StringComparison.Ordinal)];
            // Bound to this certificate: what a server in between cannot pass on, because it has another one.
            byte[] bound = [.. "p=tls-server-end-point,,"u8, .. SHA256.HashData(certificate.RawData)];
            Assert.Equal(Convert.ToBase64String(bound), withoutProof[2..withoutProof.IndexOf(",r=", StringComparison.Ordinal)]);
            var salted = Rfc2898DeriveBytes.Pbkdf2(password, salt, 4096, HashAlgorithmName.SHA256, 32);
            var signature = HMACSHA256.HashData(HMACSHA256.HashData(salted, "Server Key"u8), Encoding.UTF8.GetBytes($"{bare},{serverFirst},{withoutProof}"));
            await SendAsync(tls, 12, Encoding.UTF8.GetBytes($"v={Convert.ToBase64String(signature)}"));
            await LetInAsync(tls);
        }

        /// <summary>The end of a sign-in. The driver now asks for its types; a client that refused is gone instead.</summary>
        private async Task LetInAsync(SslStream tls)
        {
            await SendAsync(tls, 0, []);
            await tls.WriteAsync("S\0\0\0\u0019server_version\017.12\0Z\0\0\0\u0005I"u8.ToArray());
            SignedIn = await tls.ReadAsync(new byte[1]) == 1;
        }

        private static async Task<int> LengthAsync(Stream stream)
        {
            var length = new byte[4];
            await stream.ReadExactlyAsync(length);
            return BinaryPrimitives.ReadInt32BigEndian(length) - 4;
        }

        private async Task<string> ReadAsync(Stream stream)
        {
            await stream.ReadExactlyAsync(new byte[1]);
            var body = new byte[await LengthAsync(stream)];
            await stream.ReadExactlyAsync(body);
            Received.Add(Encoding.UTF8.GetString(body));
            return Received[^1];
        }

        private static async Task SendAsync(Stream stream, int request, byte[] body)
        {
            var message = new byte[9 + body.Length];
            message[0] = (byte)'R';
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), 8 + body.Length);
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(5), request);
            body.CopyTo(message, 9);
            await stream.WriteAsync(message);
        }

        public async ValueTask DisposeAsync()
        {
            _tcp.Stop();
            await _run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>Connects as the Job does. It always ends in an error, because the server knows no SQL; what counts is how far it came.</summary>
    private static async Task<(bool SignedIn, List<string> Received, Exception Error)> ConnectAsync(Server kind, X509Certificate2 certificate, string? caFile, string host = "127.0.0.1")
    {
        var server = new Listener(kind, certificate);
        Exception error;
        await using (server)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            error = await Record.ExceptionAsync(() => Provisioner.OpenAsync(new DbEndpoint(host, server.Port, CaFile: caFile), "tenant_acme", Password, "tenant_acme", limit.Token));
        }
        Assert.NotNull(error);
        return (server.SignedIn, server.Received, error);
    }

    [Fact]
    public async Task AServerThatKnowsThePassword_IsBelieved_AndBoundToItsCertificate()
    {
        var (signedIn, _, _) = await ConnectAsync(Server.Honest, _ca.Issue("127.0.0.1").Certificate, caFile: null);

        Assert.True(signedIn);
    }

    /// <summary>With TLS alone they were believed, and the one that asked for it got the password itself.</summary>
    [Theory]
    [InlineData(nameof(Server.DoesNotKnowThePassword))]
    [InlineData(nameof(Server.LetsIn))]
    [InlineData(nameof(Server.AsksForThePassword))]
    [InlineData(nameof(Server.OffersNoBinding))]
    public async Task AServerThatCannotProveIt_IsRefused_AndGetsNoPassword(string kind)
    {
        var (signedIn, received, error) = await ConnectAsync(Enum.Parse<Server>(kind), _ca.Issue("127.0.0.1").Certificate, caFile: null);

        Assert.False(signedIn);
        Assert.IsType<NpgsqlException>(error);
        Assert.DoesNotContain(received, r => r.Contains(Password, StringComparison.Ordinal));
        if (kind != nameof(Server.DoesNotKnowThePassword))
        {
            Assert.Empty(received); // not even the start of an exchange
        }
    }

    [Fact]
    public async Task WithACa_TheCertificateAndItsNameCount()
    {
        using var other = new TestCa();
        var right = _ca.Issue("127.0.0.1").Certificate;

        Assert.True((await ConnectAsync(Server.Honest, right, _ca.File)).SignedIn);

        foreach (var (certificate, ca) in new[] { (right, other.File), (_ca.Issue("shared-rw.data").Certificate, _ca.File) })
        {
            var (signedIn, received, error) = await ConnectAsync(Server.Honest, certificate, ca);
            Assert.False(signedIn);
            Assert.Empty(received);
            Assert.Contains("SSL", error.Message, StringComparison.Ordinal);
        }
    }

    // ---- the settings

    private static readonly DbCredential Tenant = new("tenant_acme", Password);

    [Theory]
    [InlineData("shared-rw.data.svc.cluster.local.", "shared-rw.data")]
    [InlineData("tenant-acme--inc43-rw.tenant-acme.svc.cluster.local.", "tenant-acme--inc43-rw.tenant-acme")]
    [InlineData("shared-rw.data", "shared-rw.data")]
    public void WithACa_TheShortNameIsUsed_WhichTheCertificateHolds(string host, string name) =>
        Assert.Equal((name, SslMode.VerifyFull, _ca.File), Of(DbTls.Builder(new DbEndpoint(host, 5432, CaFile: _ca.File), Tenant, "d")));

    [Fact]
    public void WithoutACa_TheHostStays() =>
        Assert.Equal(("shared-rw.data.svc.cluster.local.", SslMode.Require, null), Of(DbTls.Builder(new DbEndpoint("shared-rw.data.svc.cluster.local.", 5432), Tenant, "d")));

    private static (string?, SslMode, string?) Of(NpgsqlConnectionStringBuilder b)
    {
        Assert.Equal(ChannelBinding.Require, b.ChannelBinding);
        Assert.Equal("ScramSHA256", b.RequireAuth);
        Assert.Equal(GssEncryptionMode.Disable, b.GssEncryptionMode);
        return (b.Host, b.SslMode, b.RootCertificate);
    }

    [Theory]
    [InlineData("db.example.com.")] // a dot at the end is in no certificate, and this name has no known short form
    [InlineData("a.b.c.svc.cluster.local.")]
    public void WithACa_ANameThatNoCertificateHolds_IsRefused(string host) =>
        Assert.Throws<ArgumentException>(() => DbTls.Builder(new DbEndpoint(host, 5432, CaFile: _ca.File), Tenant, "d"));

    [Fact]
    public void ACaThatCannotBeRead_IsRefused_NeverPassedOver()
    {
        var empty = Path.GetTempFileName();
        var withKey = Path.GetTempFileName();
        try
        {
            File.WriteAllText(withKey, File.ReadAllText(_ca.File) + "-----BEGIN EC PRIVATE KEY-----\n");
            foreach (var path in new[] { "", "/no/such/file", Path.GetTempPath(), empty, withKey })
            {
                Assert.Throws<ArgumentException>(() => DbTls.Builder(new DbEndpoint("shared-rw.data", 5432, CaFile: path), Tenant, "d"));
            }
        }
        finally
        {
            File.Delete(empty);
            File.Delete(withKey);
        }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("localhost", false)] // a name, whatever it means here
    [InlineData("shared-rw.data", false)]
    [InlineData("10.96.0.10", false)]
    public void WithoutEncryption_OnlyALoopbackAddress(string host, bool allowed)
    {
        var endpoint = new DbEndpoint(host, 5432, Encrypt: false);
        if (allowed)
        {
            Assert.Equal(SslMode.Disable, DbTls.Builder(endpoint, Tenant, "d").SslMode);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => DbTls.Builder(endpoint, Tenant, "d"));
        }
    }

    [Fact]
    public void AMove_NeedsACa()
    {
        Assert.Throws<ArgumentException>(() => DbTls.ForMove(new DbEndpoint("shared-rw.data", 5432)));
        Assert.Equal(_ca.File, DbTls.ForMove(new DbEndpoint("shared-rw.data", 5432, CaFile: _ca.File)).CaFile);
        DbTls.ForMove(new DbEndpoint("127.0.0.1", 5432, Encrypt: false)); // tests
    }

    // ---- the arguments

    private static readonly string[] Provision =
    [
        "--mode", "provision", "--tenant", "acme", "--tier", "standard", "--credential-secret", "data/tenant-acme-db",
        "--db-host", "shared-rw.data.svc.cluster.local.", "--db-name", "tenant_acme", "--tenant-namespace", "tenant-acme",
        "--openbao-address", "http://openbao:8200", "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner",
        "--kv-mount", "secret", "--transit-mount", "transit",
    ];

    [Fact]
    public void TheCa_IsAnArgument_OfEachServer()
    {
        string[] move = ["--move-phase", "copy", "--source-credential-secret", "data/tenant-acme-db", "--source-db-host", "h."];
        var o = JobOptions.Parse([.. Provision, .. move, "--db-ca-file", "/ca/new.crt", "--source-db-ca-file", "/ca/old.crt"]);

        Assert.Equal(("/ca/new.crt", "/ca/old.crt"), (o.Database.CaFile, o.SourceDatabase!.CaFile));
        Assert.Equal("shared-rw.data.svc.cluster.local.", o.Target.DbHost); // what the workloads get does not change
        Assert.Null(JobOptions.Parse(Provision).Database.CaFile);
        Assert.Equal("/ca", DatabaseJobOptions.Parse(["--mode", "freeze", "--tenant", "acme", "--credential-secret", "data/tenant-acme-db",
            "--db-host", "h.", "--db-name", "tenant_acme", "--db-ca-file", "/ca"]).Database.CaFile);
        Assert.Equal("/ca", ProbeArgs.Parse(["connect", "--credential-dir", "/c", "--db-ca-file", "/ca"]).CaFile);
    }

    /// <summary>An empty value is a fault of who rendered it, not "no CA".</summary>
    [Fact]
    public void AnEmptyCaArgument_ReachesTheCheck()
    {
        var o = JobOptions.Parse([.. Provision, "--db-ca-file", ""]);

        Assert.Throws<ArgumentException>(() => DbTls.Builder(o.Database, Tenant, "d"));
    }
}

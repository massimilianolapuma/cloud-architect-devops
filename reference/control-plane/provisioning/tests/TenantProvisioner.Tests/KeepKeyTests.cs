using System.Net;

namespace TenantProvisioner.Tests;

/// <summary>A return to a hub that still has the tenant's old copy: the credential goes, the Transit key stays (decision D5c).</summary>
public sealed class KeepKeyTests : IDisposable
{
    private const string Key = "/v1/transit/keys/tenant-acme";
    private const string Credential = "/v1/secret/metadata/tenants/tenant-acme/db";
    private readonly TestCa _ca = new();
    private readonly Bao _bao = new() { There = { Key, Credential } };

    public void Dispose()
    {
        _ca.Dispose();
        _bao.Dispose();
    }

    /// <summary>What is there, and what was changed.</summary>
    private sealed class Bao : HttpMessageHandler
    {
        public HashSet<string> There { get; } = [];
        public List<string> Changed { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Get)
            {
                Changed.Add($"{request.Method} {path}");
                There.Remove(request.Method == HttpMethod.Delete ? path : "");
            }
            return Task.FromResult(new HttpResponseMessage(request.Method != HttpMethod.Get ? HttpStatusCode.NoContent : There.Contains(path) ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>The database says 3D000, with its right certificate.</summary>
    private async Task<Report> RunAsync(bool keepKey)
    {
        await using var server = new DbTlsTests.Listener(DbTlsTests.Server.SaysAnError, _ca.Issue("127.0.0.1").Certificate, "3D000");
        var target = TenantTarget.Create("acme", "standard", "tenant_acme", "tenant-acme", "127.0.0.1", 5432);
        return await new Provisioner(new OpenBaoClient(new HttpClient(_bao, disposeHandler: false) { BaseAddress = new Uri("http://openbao.invalid/") }), new BaoSettings(), TimeSpan.Zero)
            .DeprovisionAsync(target, new DbCredential("tenant_acme", "p"), new DbEndpoint("127.0.0.1", server.Port, CaFile: _ca.File), CancellationToken.None, keepKey);
    }

    [Fact]
    public async Task WithTheFlag_TheKeyStays_AndIsReportedAsKept()
    {
        var report = await RunAsync(keepKey: true);

        Assert.Equal([$"DELETE {Credential}"], _bao.Changed);
        Assert.Equal([Key], _bao.There);
        Assert.Contains(report.Verified, v => v.Contains("transit key tenant-acme KEPT", StringComparison.Ordinal));
        Assert.Contains(report.Verified, v => v.StartsWith("database absent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutIt_NothingChanges_TheKeyGoes()
    {
        await RunAsync(keepKey: false);

        Assert.Equal([$"DELETE {Credential}", $"POST {Key}/config", $"DELETE {Key}"], _bao.Changed);
        Assert.Empty(_bao.There);
    }

    /// <summary>Without it the older backups of this hub cannot be opened: that is not a success.</summary>
    [Fact]
    public async Task AKeyThatShouldBeKept_AndIsNotThere_IsAFailure()
    {
        _bao.There.Remove(Key);

        await Assert.ThrowsAsync<PostconditionException>(() => RunAsync(keepKey: true));
    }

    [Fact]
    public void TheArgument_IsForADeprovisionOfAStandardTenantOnly()
    {
        string[] Job(string mode, string tier) =>
        [
            "--mode", mode, "--tenant", "acme", "--tier", tier, "--credential-secret", "data/tenant-acme-db", "--db-host", "h.", "--db-name", "tenant_acme", "--tenant-namespace", "tenant-acme",
            "--openbao-address", "https://openbao:8200", "--openbao-ca-file", "/openbao-ca", "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner", "--kv-mount", "secret", "--transit-mount", "transit", "--db-ca-file", "/ca",
        ];

        Assert.True(JobOptions.Parse([.. Job("deprovision", "standard"), "--keep-key", "true"]).KeepKey);
        Assert.False(JobOptions.Parse(Job("deprovision", "standard")).KeepKey);
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Job("deprovision", "standard"), "--keep-key", "false"]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Job("deprovision", "premium"), "--keep-key", "true"]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Job("provision", "standard"), "--keep-key", "true"]));
    }
}

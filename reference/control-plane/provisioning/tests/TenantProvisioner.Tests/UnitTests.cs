namespace TenantProvisioner.Tests;

/// <summary>What the Job decides without a cluster: names, its arguments.</summary>
public class UnitTests
{
    [Theory]
    [InlineData("Acme")]
    [InlineData("a_b")]
    [InlineData("ab")]
    [InlineData("x;drop table t")]
    [InlineData("a--b")]
    [InlineData("-ab")]
    [InlineData("acme\n")] // `$` also matches before a last line feed
    public void Target_InvalidTenantId_IsRefused(string id)
    {
        Assert.Throws<ArgumentException>(() => Target(id));
    }

    [Fact]
    public void DatabaseName_MapsHyphensToUnderscores()
    {
        Assert.Equal("tenant_a_b", TenantIds.DatabaseName("a-b"));
    }

    [Fact]
    public void Target_DatabaseNameMustBeTheTenants()
    {
        Assert.Throws<ArgumentException>(() => TenantTarget.Create("acme", "standard", "tenant_globex", "tenant-acme", "h.", 5432));
    }

    /// <summary>The Job once wrote a policy and a role for each tenant, and so could write any (2026-12-24). It knows no such path.</summary>
    [Fact]
    public async Task TheJob_AsksOpenBaoForNoPolicyAndNoRole()
    {
        var asked = new List<string>();
        using var http = new HttpClient(new Recorder(asked)) { BaseAddress = new Uri("http://openbao.invalid/") };
        var job = new Provisioner(new OpenBaoClient(http), new BaoSettings(), TimeSpan.Zero);

        // Ends at the database, which is not there; everything that it does in OpenBao comes before.
        await Assert.ThrowsAnyAsync<Exception>(() => job.DeprovisionAsync(Target("acme"), new DbCredential("u", "p"), new DbEndpoint("127.0.0.1", 1, Encrypt: false), CancellationToken.None));

        Assert.Equal(["/v1/secret/metadata/tenants/tenant-acme/db", "/v1/transit/keys/tenant-acme"], asked.Distinct());
    }

    private sealed class Recorder(List<string> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public void Options_Parse_ReadsEveryFlag()
    {
        var o = JobOptions.Parse([
            "--mode", "provision", "--tenant", "acme", "--tier", "standard",
            "--credential-secret", "data/tenant-acme-db", "--db-host", "shared-rw.data.svc.cluster.local.",
            "--db-name", "tenant_acme", "--tenant-namespace", "tenant-acme",
            "--openbao-address", "https://openbao:8200", "--openbao-ca-file", "/openbao-ca", "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner",
            "--kv-mount", "secret", "--transit-mount", "transit", "--db-ca-file", "/db-ca/ca.crt",
        ]);
        Assert.Equal(JobMode.Provision, o.Mode);
        Assert.Equal(("data", "tenant-acme-db"), (o.SecretNamespace, o.SecretName));
        Assert.Equal("tenant_acme", o.Target.DbName);
        Assert.Equal(5432, o.Target.DbPort);
        Assert.Equal("provisioner", o.OpenBaoRole);
    }

    [Fact]
    public void Options_Parse_MissingFlag_Fails()
    {
        Assert.Throws<ArgumentException>(() => JobOptions.Parse(["--mode", "provision", "--tenant", "acme"]));
    }

    [Fact]
    public void Options_Parse_UnknownMode_Fails()
    {
        Assert.Throws<ArgumentException>(() => JobOptions.Parse(["--mode", "drop"]));
    }

    private static TenantTarget Target(string id) =>
        TenantTarget.Create(id, "standard", TenantIds.DatabaseName(id.Replace(";", "").Replace(" ", "")), $"tenant-{id}", "h.", 5432);
}

namespace TenantProvisioner.Tests;

/// <summary>What the Job decides without a cluster: names, the OpenBao policy, its arguments.</summary>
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
        Assert.Throws<ArgumentException>(() => TenantTarget.Create("acme", "standard", "tenant_globex", "tenant-acme", "tenant-secrets", "h.", 5432));
    }

    [Fact]
    public void Policy_GrantsReadOnTheTenantPathOnly()
    {
        var policy = Provisioner.PolicyFor("acme", new BaoSettings());
        Assert.Equal("path \"secret/data/tenants/acme/*\" {\n  capabilities = [\"read\"]\n}\n", policy);
    }

    [Fact]
    public void Options_Parse_ReadsEveryFlag()
    {
        var o = JobOptions.Parse([
            "--mode", "provision", "--tenant", "acme", "--tier", "standard",
            "--credential-secret", "data/tenant-acme-db", "--db-host", "shared-rw.data.svc.cluster.local.",
            "--db-name", "tenant_acme", "--tenant-namespace", "tenant-acme", "--tenant-service-account", "tenant-secrets",
            "--openbao-address", "http://openbao:8200", "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner",
            "--kv-mount", "secret", "--transit-mount", "transit",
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
        TenantTarget.Create(id, "standard", TenantIds.DatabaseName(id.Replace(";", "").Replace(" ", "")), $"tenant-{id}", "tenant-secrets", "h.", 5432);
}

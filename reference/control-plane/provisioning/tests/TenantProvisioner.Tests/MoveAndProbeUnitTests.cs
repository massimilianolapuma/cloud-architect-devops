using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>The tier change's arguments (design D10) and the probe that check.sh uses, without a cluster.</summary>
public class MoveAndProbeUnitTests
{
    private static readonly string[] Provision =
    [
        "--mode", "provision", "--tenant", "acme", "--tier", "premium",
        "--credential-secret", "tenant-acme/tenant-acme-app", "--db-host", "tenant-acme-rw.tenant-acme.svc.cluster.local.",
        "--db-name", "tenant_acme", "--tenant-namespace", "tenant-acme",
        "--openbao-address", "https://openbao:8200", "--openbao-ca-file", "/openbao-ca", "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner",
        "--kv-mount", "secret", "--transit-mount", "transit", "--db-ca-file", "/db-ca/ca.crt",
    ];

    [Fact]
    public void Options_WithoutMove_HaveNoSource()
    {
        var o = JobOptions.Parse(Provision);

        Assert.Null(o.Move);
        Assert.Null(o.Source);
    }

    [Theory]
    [InlineData("copy", MovePhase.Copy)]
    [InlineData("retire", MovePhase.Retire)]
    public void Options_MovePhase_ReadsTheSource(string phase, MovePhase expected)
    {
        var o = JobOptions.Parse([.. Provision, "--move-phase", phase,
            "--source-credential-secret", "data/tenant-acme-db", "--source-db-host", "shared-rw.data.svc.cluster.local.", "--source-db-ca-file", "/source-db-ca/ca.crt"]);

        Assert.Equal(expected, o.Move);
        Assert.Equal(new SourceRef("data", "tenant-acme-db", "shared-rw.data.svc.cluster.local."), o.Source);
    }

    /// <summary>A tenant purged in the middle of a tier change has two databases: the last Job checks both.</summary>
    [Theory]
    [InlineData("provision", "copy", false)] // the source is still in use
    [InlineData("provision", "retire", true)]
    [InlineData("deprovision", "copy", true)]
    [InlineData("deprovision", "retire", true)]
    public void Options_SayWhenTheSourceHasToBeGone(string mode, string phase, bool gone)
    {
        string[] args = [.. Provision, "--move-phase", phase, "--source-credential-secret", "data/tenant-acme-db", "--source-db-host", "h.", "--source-db-ca-file", "/s.crt"];
        args[1] = mode;

        Assert.Equal(gone, JobOptions.Parse(args).SourceMustBeGone);
    }

    [Fact]
    public void Options_MovePhaseWithoutSource_Fails()
    {
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Provision, "--move-phase", "copy"]));
    }

    [Fact]
    public void Options_UnknownMovePhase_Fails()
    {
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Provision, "--move-phase", "swap",
            "--source-credential-secret", "data/tenant-acme-db", "--source-db-host", "h.", "--source-db-ca-file", "/s.crt"]));
    }

    [Fact]
    public void DatabaseJobOptions_NeedOnlyTheSource()
    {
        var o = DatabaseJobOptions.Parse(["--mode", "freeze", "--tenant", "acme", "--credential-secret", "data/tenant-acme-db",
            "--db-host", "shared-rw.data.svc.cluster.local.", "--db-name", "tenant_acme", "--db-ca-file", "/db-ca/ca.crt"]);

        Assert.Equal(("data", "tenant-acme-db", "tenant_acme"), (o.SecretNamespace, o.SecretName, o.DbName));
        Assert.Equal("shared-rw.data.svc.cluster.local.", o.DbHost);
    }

    [Fact]
    public void DatabaseJobOptions_DatabaseOfAnotherTenant_Fails()
    {
        Assert.Throws<ArgumentException>(() => DatabaseJobOptions.Parse(["--mode", "freeze", "--tenant", "acme",
            "--credential-secret", "data/tenant-acme-db", "--db-host", "h.", "--db-name", "tenant_globex", "--db-ca-file", "/db-ca/ca.crt"]));
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("end-sessions")]
    public void DatabaseJobOptions_KnowTheirMode(string mode)
    {
        var o = DatabaseJobOptions.Parse(["--mode", mode, "--tenant", "acme", "--credential-secret", "data/tenant-acme-db",
            "--db-host", "h.", "--db-name", "tenant_acme", "--db-ca-file", "/db-ca/ca.crt"]);

        Assert.Equal(mode, o.Mode);
        Assert.StartsWith(mode, o.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DatabaseJobOptions_AnotherMode_Fails() =>
        Assert.Throws<ArgumentException>(() => DatabaseJobOptions.Parse(["--mode", "provision", "--tenant", "acme",
            "--credential-secret", "data/tenant-acme-db", "--db-host", "h.", "--db-name", "tenant_acme", "--db-ca-file", "/db-ca/ca.crt"]));

    [Fact]
    public void Probe_Credential_ReadsTheFilesOfTheMountedSecret()
    {
        var dir = Directory.CreateTempSubdirectory("probe").FullName;
        try
        {
            foreach (var (k, v) in new[] { ("username", "tenant_acme"), ("password", "pw"), ("host", "h."), ("port", "5432"), ("dbname", "tenant_acme") })
            {
                File.WriteAllText(Path.Combine(dir, k), v);
            }

            var c = Probe.ReadCredential(dir);

            Assert.Equal(new ProbeCredential("h.", 5432, "tenant_acme", "pw", "tenant_acme"), c);
            Assert.DoesNotContain("pw", c.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Probe_Outcome_IsOkOrTheSqlState()
    {
        Assert.Equal("ok", Probe.Outcome(null));
        Assert.Equal("sqlstate 42501", Probe.Outcome(new PostgresException("denied", "FATAL", "FATAL", "42501")));
        Assert.Equal("error TimeoutException", Probe.Outcome(new TimeoutException()));
    }

    [Fact]
    public void Probe_WriteLine_HasSequenceTimeHostAndCode()
    {
        Assert.Equal("ok 7 1700000000123 h.", Probe.WriteLine(7, 1700000000123, "h.", null));
        Assert.Equal("err 8 1700000000456 h. 25006", Probe.WriteLine(8, 1700000000456, "h.", new PostgresException("ro", "ERROR", "ERROR", "25006")));
        Assert.Equal("err 9 1 h. connect", Probe.WriteLine(9, 1, "h.", new NpgsqlException("refused")));
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("exec")]
    [InlineData("write-loop")]
    public void Probe_Args_KnowTheThreeCommands(string command)
    {
        var a = ProbeArgs.Parse([command, "--credential-dir", "/credential", "--db", "tenant_acme", "--sql", "SELECT 1", "--interval-ms", "200", "--db-ca-file", "/db-ca/ca.crt"]);

        Assert.Equal(command, a.Command);
        Assert.Equal("/credential", a.CredentialDir);
    }

    [Fact]
    public void Probe_Args_UnknownCommand_Fails()
    {
        Assert.Throws<ArgumentException>(() => ProbeArgs.Parse(["drop", "--credential-dir", "/c"]));
    }
}

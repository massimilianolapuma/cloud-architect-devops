using System.Net;
using Npgsql;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests;

/// <summary>The logins of the releases (ADR 0014), without a database: names, arguments, Secrets, and what goes at a purge.</summary>
public sealed class LoginsTests
{
    private const string Owner = "tenant_acme";
    private static readonly string[] Provision =
    [
        "--mode", "provision", "--tenant", "acme", "--tier", "standard", "--credential-secret", "data/tenant-acme-db", "--db-host", "h.", "--db-name", "tenant_acme", "--tenant-namespace", "tenant-acme",
        "--openbao-address", "https://openbao:8200", "--openbao-ca-file", "/openbao-ca", "--openbao-auth-mount", "kubernetes", "--openbao-role", "provisioner", "--kv-mount", "secret", "--transit-mount", "transit", "--db-ca-file", "/ca",
    ];

    private static readonly string[] EndSessions = ["--mode", "end-sessions", "--tenant", "acme", "--credential-secret", "data/tenant-acme-db", "--db-host", "h.", "--db-name", "tenant_acme", "--db-ca-file", "/ca"];

    private static string[] With(string[] args, string flag, string value)
    {
        string[] changed = [.. args];
        changed[Array.IndexOf(changed, flag) + 1] = value;
        return changed;
    }

    /// <summary>The last three begin like a login of acme, or like one of its releases.</summary>
    [Theory]
    [InlineData("tenant_acme__r_1_6", "1.6")]
    [InlineData("tenant_acme__r_0_0", "0.0")]
    [InlineData("tenant_acme__r_9999_9999", "9999.9999")]
    [InlineData("tenant_acme", null)]
    [InlineData("tenant_acme__r_", null)]
    [InlineData("tenant_acme__r_1", null)]
    [InlineData("tenant_acme__r_01_6", null)]
    [InlineData("tenant_acme__r_1.6", null)]
    [InlineData("tenant_acme__r_1_10000", null)]
    [InlineData("tenant_acme__r_1_6\n", null)]
    [InlineData("tenant_acme__R_1_6", null)]
    [InlineData("tenant_acme__r_1_6_7", null)]
    [InlineData("tenant_acme__r_1_6x", null)]
    [InlineData("tenant_acme_corp__r_1_6", null)]
    public void ALogin_IsToldByItsWholeName(string name, string? release)
    {
        Assert.Equal(release, LoginNames.Release(Owner, name));
        if (release is not null)
        {
            Assert.Equal(name, LoginNames.Login(Owner, release));
        }
    }

    /// <summary>The migrators give rights to the names that they make: one rule, read from their own source.</summary>
    [Fact]
    public void TheNames_AreThoseOfTheMigrators()
    {
        string[] owners = ["tenant_acme", "tenant_acme_corp", "tenant_a1_2", "tenant_acme__r_1_6", "tenant_1a", "acme"];
        string[] releases = ["1.6", "0.1", "10.0", "1.06", "1", "1.6.1", "x"];
        foreach (var owner in owners)
        {
            foreach (var release in releases)
            {
                var ours = Record.Exception(() => LoginNames.Login(owner, release)) is null ? LoginNames.Login(owner, release) : null;
                Assert.Equal(Record.Exception(() => Dbrel.Names.Login(owner, release)) is null ? Dbrel.Names.Login(owner, release) : null, ours);
                foreach (var other in owners)
                {
                    Assert.Equal(Dbrel.Names.Release(other, ours ?? release), LoginNames.Release(other, ours ?? release));
                }
            }
        }
    }

    [Fact]
    public void Secret_AndProperty_HaveTheNamesOfTheChart()
    {
        Assert.Equal(("tenant-acme--r-1-8-db", "r-1-8"), (LoginNames.Secret("acme", "1.8"), LoginNames.Property("1.8")));
        Assert.Throws<ArgumentException>(() => LoginNames.Property("1.8-db"));
    }

    [Fact]
    public void TheArgument_IsReadInTheModesThatWorkOnLogins()
    {
        var provision = JobOptions.Parse([.. Provision, "--logins", "1.8,1.7,owner"]);
        var purge = JobOptions.Parse([.. With(Provision, "--mode", "deprovision"), "--logins", "1.7,owner,1.5", "--keep-key", "true"]);
        var end = DatabaseJobOptions.Parse([.. EndSessions, "--logins", "1.8"]);

        Assert.Equal(["1.8", "1.7"], provision.Logins!.Releases);
        Assert.True(provision.Logins.Owner);
        Assert.Equal(["tenant_acme__r_1_7", "tenant_acme__r_1_5"], purge.Logins!.Roles("tenant_acme")); // at a purge also those that were leaving
        Assert.Equal(["1.8"], end.Logins!.Releases);
        Assert.False(end.Logins.Owner);
        Assert.EndsWith("logins 1.8, 1.7, owner", provision.ToString(), StringComparison.Ordinal);
        Assert.Null(JobOptions.Parse(Provision).Logins); // today's tenants
        Assert.Null(DatabaseJobOptions.Parse(EndSessions).Logins);
        Assert.Throws<ArgumentException>(() => DatabaseJobOptions.Parse([.. With(EndSessions, "--mode", "freeze"), "--logins", "1.8"]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. With(Provision, "--tier", "premium"), "--logins", "1.8"]));
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Provision, "--logins", "1.8", "--move-phase", "copy", "--source-credential-secret", "data/tenant-acme-db", "--source-db-host", "h.", "--source-db-ca-file", "/ca"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.8,")]
    [InlineData("1.8,1.8")]
    [InlineData("owner,owner")]
    [InlineData("1.8, 1.7")]
    [InlineData("1.08")]
    [InlineData("Owner")]
    [InlineData("1.8;drop")]
    [InlineData("1.8\n")]
    public void AListThatIsNotOne_IsRefused(string list)
    {
        Assert.Throws<ArgumentException>(() => JobOptions.Parse([.. Provision, "--logins", list]));
        Assert.Throws<ArgumentException>(() => DatabaseJobOptions.Parse([.. EndSessions, "--logins", list]));
    }

    [Fact]
    public async Task EachReleaseHasItsOwnSecret_AndTheOwnersIsNotAmongThem()
    {
        var asked = new List<string>();
        Task<DbCredential> Read(string name)
        {
            asked.Add(name);
            return Task.FromResult(new DbCredential(name == "tenant-acme--r-1-8-db" ? "tenant_acme__r_1_8" : "tenant_acme__r_1_7", name));
        }
        var tenant = TenantTarget.Create("acme", "standard", "tenant_acme", "tenant-acme", "h.", 5432);

        var logins = await TenantLogins.ReadAsync(LoginList.Parse("1.8,1.7,owner"), tenant, Read);

        Assert.Equal(["tenant-acme--r-1-8-db", "tenant-acme--r-1-7-db"], asked);
        Assert.Equal(asked, logins!.Credentials.Select(c => c.Password));
        Assert.Null(await TenantLogins.ReadAsync(null, tenant, Read));
        // A Secret with the credential of another login would be handed to the wrong release.
        await Assert.ThrowsAsync<PostconditionException>(() => TenantLogins.ReadAsync(LoginList.Parse("1.6"), tenant, Read));
    }

    /// <summary>A tenant that works as the owner can hold all of its connections (R12).</summary>
    [Fact]
    public void AFullPool_MeansNotYet()
    {
        Assert.True(Provisioner.NotYet(new PostgresException("", "", "", PostgresErrorCodes.TooManyConnections)));
        Assert.False(Provisioner.NotYet(new PostgresException("", "", "", PostgresErrorCodes.InsufficientPrivilege)));
    }

    /// <summary>Only with a list: without one the Job asks for no path that its policy may not have yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AtAPurge_TheEntryOfTheLoginsGoesToo(bool list)
    {
        const string Entry = "/v1/secret/metadata/tenants/tenant-acme/logins";
        using var kv = new FakeKv { Paths = { [Entry] = "{}" } };
        var job = new Provisioner(kv.Client(), new BaoSettings(), TimeSpan.Zero);
        var tenant = TenantTarget.Create("acme", "standard", "tenant_acme", "tenant-acme", "h.", 5432);

        // Ends at the database, which is not there; everything that it does in OpenBao comes before.
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => job.DeprovisionAsync(tenant, new DbCredential("u", "p"), new DbEndpoint("127.0.0.1", 1, Encrypt: false), CancellationToken.None, logins: list ? LoginList.Parse("1.8") : null));

        Assert.Equal(!list, kv.Paths.ContainsKey(Entry));
        Assert.Equal(list, kv.Asked.Contains(Entry));
    }
}

/// <summary>OpenBao's KV v2 and Transit as far as the Job uses them: a document for each path, and what was written.</summary>
internal sealed class FakeKv : HttpMessageHandler
{
    public Dictionary<string, string> Paths { get; init; } = [];
    public List<string> Asked { get; } = [];
    public List<string> Written { get; } = [];

    public OpenBaoClient Client() => new(new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("http://openbao.invalid/") });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Asked.Add(path);
        if (request.Method == HttpMethod.Get)
        {
            return Paths.TryGetValue(path, out var text)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"data\":{text}}}", System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        Written.Add($"{request.Method} {path}");
        if (request.Method == HttpMethod.Delete)
        {
            Paths.Remove(path);
        }
        else
        {
            Paths[path] = await request.Content!.ReadAsStringAsync(cancellationToken);
        }
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}

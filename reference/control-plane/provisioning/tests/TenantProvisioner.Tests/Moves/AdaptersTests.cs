using System.Net;
using System.Text;
using System.Text.Json;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests.Moves;

/// <summary>What is sent to OpenBao, Kubernetes and pg_dump, without any of them.</summary>
public class AdaptersTests
{
    /// <summary>Answers from a list, and keeps what was asked.</summary>
    private sealed class Script(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        private int _next;

        public List<string> Asked { get; } = [];

        public OpenBaoClient Client(TimeProvider? time = null) =>
            new(new HttpClient(this) { BaseAddress = new Uri("http://openbao.invalid/") }, time);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken))}".TrimEnd());
            var (status, body) = answers[_next++];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static BaoMoveEntries Entries(Script script) => new(script.Client(), "secret", "acme");

    [Fact]
    public async Task AnEntry_IsReadWithItsVersion()
    {
        var script = new Script((HttpStatusCode.OK, """{"data":{"data":{"stop":7,"password":"p"},"metadata":{"version":2}}}"""),
            (HttpStatusCode.OK, """{"data":{"data":{"stop":7},"metadata":{"version":1}}}"""), (HttpStatusCode.NotFound, "{}"));
        var entries = Entries(script);

        Assert.Equal(new MoveEntry(7, "p", 2), await entries.ReadAsync(CancellationToken.None));
        Assert.Equal(new MoveEntry(7, null, 1), await entries.ReadAsync(CancellationToken.None));
        Assert.Null(await entries.ReadAsync(CancellationToken.None));
        Assert.Equal("GET /v1/secret/data/moves/tenant-acme", script.Asked[0]);
    }

    /// <summary>Version 0 means "only if it does not exist"; any other, "only over this one".</summary>
    [Fact]
    public async Task AnEntry_IsWrittenOnlyOverTheVersionThatWasRead()
    {
        var script = new Script((HttpStatusCode.OK, "{}"), (HttpStatusCode.OK, "{}"), (HttpStatusCode.NoContent, ""));
        var entries = Entries(script);

        await entries.CreateAsync(7, CancellationToken.None);
        await entries.UpdateAsync(new MoveEntry(7, "p", 1), CancellationToken.None);
        await entries.DeleteAsync(CancellationToken.None);

        Assert.Equal([
            """POST /v1/secret/data/moves/tenant-acme {"options":{"cas":0},"data":{"stop":7}}""",
            """POST /v1/secret/data/moves/tenant-acme {"options":{"cas":1},"data":{"stop":7,"password":"p"}}""",
            "DELETE /v1/secret/metadata/moves/tenant-acme",
        ], script.Asked);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => entries.UpdateAsync(new MoveEntry(7, "p", 0), CancellationToken.None)); // that would create it
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The token of a move lives 120 seconds and cannot be renewed, and a list can take longer.</summary>
    [Fact]
    public async Task ALongJob_SignsInAgain_WithTheAccountsTokenOfThatMoment()
    {
        const string Login = """{"auth":{"client_token":"t","lease_duration":120}}""";
        var script = new Script((HttpStatusCode.OK, Login), (HttpStatusCode.NotFound, ""), (HttpStatusCode.OK, Login), (HttpStatusCode.NotFound, ""));
        var (clock, jwt) = (new Clock(), 0);
        var bao = script.Client(clock);
        await bao.SignInAsync("kubernetes", "tenant-move", () => $"jwt{++jwt}", CancellationToken.None);

        clock.Now += TimeSpan.FromSeconds(50);
        await bao.ReadAsync("a", CancellationToken.None);
        clock.Now += TimeSpan.FromSeconds(50);
        await bao.ReadAsync("b", CancellationToken.None);

        Assert.Equal([
            """POST /v1/auth/kubernetes/login {"role":"tenant-move","jwt":"jwt1"}""", "GET /v1/a",
            """POST /v1/auth/kubernetes/login {"role":"tenant-move","jwt":"jwt2"}""", "GET /v1/b",
        ], script.Asked);
    }

    [Fact]
    public void OnlyPodsThatHaveEnded_AreNotCounted()
    {
        using var list = JsonDocument.Parse("""
            {"items":[{"status":{"phase":"Running"}},{"status":{"phase":"Pending"}},{"status":{"phase":"Unknown"}},{"status":{}},
                      {"status":{"phase":"Succeeded"}},{"status":{"phase":"Failed"}}]}
            """);

        Assert.Equal(4, KubernetesPods.Living(list.RootElement));
    }

    [Fact]
    public void PgDump_ProvesWhoAnswers_AndGetsThePasswordInItsEnvironment()
    {
        using var ca = new TestCa();
        var server = new DbEndpoint("shared-rw.data.svc.cluster.local.", 5432, CaFile: ca.File);
        var tenant = new DbCredential("tenant_acme", "hidden");
        Environment.SetEnvironmentVariable("PGHOSTADDR", "192.0.2.1"); // of the Job's own surroundings: it would lead elsewhere
        try
        {
            var start = PgDump.Schema(server, tenant, "tenant_acme", "0003-1");

            Assert.Equal(["--host=shared-rw.data", "--port=5432", "--username=tenant_acme", "--dbname=tenant_acme", "--no-password", "--no-owner", "--no-acl",
                "--snapshot=0003-1", "--schema-only", "--restrict-key=tenantlists"], start.ArgumentList);
            Assert.Equal(new Dictionary<string, string?>
            {
                ["PGCHANNELBINDING"] = "require", ["PGGSSENCMODE"] = "disable", ["PGPASSWORD"] = "hidden", ["PGREQUIREAUTH"] = "scram-sha-256",
                ["PGSSLMODE"] = "verify-full", ["PGSSLROOTCERT"] = ca.File,
            }, start.Environment.Where(e => e.Key.StartsWith("PG", StringComparison.Ordinal)).ToDictionary());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PGHOSTADDR", null);
        }
        var data = PgDump.Data(server, tenant, "d", "s", "/dump/d");
        Assert.Contains("--format=custom", data.ArgumentList);
        Assert.DoesNotContain(data.ArgumentList, a => a.Contains("hidden", StringComparison.Ordinal));
    }

    [Fact]
    public void TheModesOfAMove_AcceptNoServerWithoutACa()
    {
        var server = new DbEndpoint("shared-rw.data", 5432);

        Assert.Throws<ArgumentException>(() => new PostgresLogin(server, "u", "d"));
        Assert.Throws<ArgumentException>(() => new PostgresData(server, "u", "d", "f"));
        Assert.Throws<ArgumentException>(() => new PostgresFields(server, new DbCredential("u", "p"), "d"));
        Assert.Throws<ArgumentException>(() => PgDump.Schema(server, new DbCredential("u", "p"), "d", "s"));
    }
}

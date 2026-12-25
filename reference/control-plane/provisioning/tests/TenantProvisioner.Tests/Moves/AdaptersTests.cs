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
            var start = PgTools.Schema(server, tenant, "tenant_acme", "0003-1");

            Assert.Equal(["--host=shared-rw.data", "--port=5432", "--username=tenant_acme", "--dbname=tenant_acme", "--no-password", "--no-owner", "--no-acl",
                "--snapshot=0003-1", "--schema-only", "--restrict-key=tenantlists"], start.ArgumentList);
            Assert.Equal(new Dictionary<string, string?>
            {
                ["PGAPPNAME"] = "tenant-provisioner", ["PGCHANNELBINDING"] = "require", ["PGGSSENCMODE"] = "disable", ["PGPASSWORD"] = "hidden", ["PGREQUIREAUTH"] = "scram-sha-256",
                ["PGSSLMODE"] = "verify-full", ["PGSSLROOTCERT"] = ca.File,
            }, start.Environment.Where(e => e.Key.StartsWith("PG", StringComparison.Ordinal)).ToDictionary());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PGHOSTADDR", null);
        }
        Assert.Equal(["--host=shared-rw.data", "--port=5432", "--username=tenant_acme", "--dbname=d", "--no-password", "--format=custom", "--exclude-extension=*", "--snapshot=s"],
            PgTools.Dump(server, tenant, "d", "s").ArgumentList);
        var restore = PgTools.Restore(server, tenant, "d");
        Assert.Equal("pg_restore", restore.FileName);
        Assert.Equal(["--host=shared-rw.data", "--port=5432", "--username=tenant_acme", "--dbname=d", "--no-password", "--no-owner", "--no-acl", "--single-transaction", "--exit-on-error"],
            restore.ArgumentList);
        Assert.Equal("verify-full", restore.Environment["PGSSLMODE"]);
    }

    [Theory]
    [InlineData("pg_dump (PostgreSQL) 17.12", "17.12")]
    [InlineData("pg_restore (PostgreSQL) 17.13 (Debian 17.13-1.pgdg13+1)\n", "17.13")]
    [InlineData("pg_dump (PostgreSQL) 17.5", null)]
    [InlineData("pg_dump (PostgreSQL) 18.4", null)]
    [InlineData("", null)]
    public void OnlyTheVersionsThatWereTried_AreTaken(string text, string? version) => Assert.Equal(version, PgTools.VersionIn(text));

    private static System.Diagnostics.ProcessStartInfo Sh(string script) => new("/bin/sh") { UseShellExecute = false, ArgumentList = { "-c", script } };

    [Fact]
    public async Task AProgram_GetsItsInput_AndGivesItsOutput()
    {
        using var output = new MemoryStream();
        var input = new byte[3_000_000];

        await PgTools.RunAsync(Sh("cat"), (to, ct) => to.WriteAsync(input, ct).AsTask(), (from, ct) => from.CopyToAsync(output, ct), CancellationToken.None);

        Assert.Equal(input.Length, output.Length);
        Assert.Equal("a\n", await PgTools.TextAsync(Sh("echo a"), CancellationToken.None));
    }

    /// <summary>
    /// Half a dump, because the sealed file turned out to be cut: the program must not see an ordinary end of its input,
    /// after which it would commit.
    /// </summary>
    [Fact]
    public async Task WhenTheInputFails_TheProgramIsKilled_BeforeItCanFinish()
    {
        var done = Path.Combine(Path.GetTempPath(), $"done-{Guid.NewGuid():N}");

        await Assert.ThrowsAsync<MoveRefusedException>(() => PgTools.RunAsync(Sh($"cat > /dev/null; touch {done}"), async (to, ct) =>
        {
            await to.WriteAsync(new byte[100], ct);
            throw new MoveRefusedException("cut");
        }, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));

        await Task.Delay(200);
        Assert.False(File.Exists(done));
    }

    [Fact]
    public async Task WhenTheOutputCannotBeTaken_OrTheProgramFails_ItSaysSo_WithoutTheTenantsRows()
    {
        await Assert.ThrowsAsync<IOException>(() => PgTools.RunAsync(Sh("while :; do echo xxxxxxxxxxxxxxxx; done"), null,
            (_, _) => throw new IOException("disk"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));

        const string Printed = """
            pg_restore: while PROCESSING TOC:
            pg_restore: from TOC entry 3341; 0 16385 TABLE DATA orders tenant_acme
            pg_restore: error: COPY failed for table "orders": ERROR:  invalid input syntax for type integer: "Anna 9001"
            CONTEXT:  COPY orders, line 1, column id: "Anna 9001"
            """;
        var e = await Assert.ThrowsAsync<ToolException>(() => PgTools.RunAsync(Sh($"cat >&2 <<'X'\n{Printed}\nX\nexit 1"),
            (to, ct) => to.WriteAsync(new byte[1_000_000], ct).AsTask(), null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal((3341, "/bin/sh ended with exit code 1"), (e.Entry, e.Message));
        Assert.DoesNotContain("9001", e.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The name comes from the dump's own table of contents. Of what was printed only a number is used.</summary>
    [Fact]
    public void TheNameOfTheEntry_ComesFromTheDump()
    {
        const string List = """
            ;
            ; Archive created at 2026-12-25 00:00:00 UTC
            215; 1259 16385 TABLE public orders tenant_acme
            3341; 0 16385 TABLE DATA public orders tenant_acme
            3; 3079 16500 EXTENSION - hstore
            """;

        Assert.Equal("TABLE DATA public orders", PgTools.NameIn(List, 3341));
        Assert.Equal("TABLE public orders", PgTools.NameIn(List, 215));
        Assert.Null(PgTools.NameIn(List, 21));
        Assert.Null(PgTools.EntryIn("pg_restore: error: Anna from TOC entry 7; 0 0 TABLE"));
        Assert.Null(PgTools.EntryIn("pg_restore: from TOC entry 99999999999; 0 0 TABLE x"));
        Assert.Null(PgTools.EntryIn("pg_restore: from TOC entry Anna"));
    }

    // ---- the sealed dump

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1024 * 1024)] // exactly one piece
    [InlineData(1024 * 1024 + 1)]
    [InlineData(3 * 1024 * 1024)]
    public async Task ASealedDump_OpensAsItWas(int size)
    {
        var (clear, key) = (System.Security.Cryptography.RandomNumberGenerator.GetBytes(size), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        using var file = new MemoryStream();
        using var opened = new MemoryStream();

        var sha256 = await SealedStream.SealAsync(new MemoryStream(clear), file, key, CancellationToken.None);
        await SealedStream.OpenAsync(new MemoryStream(file.ToArray()), opened, key, CancellationToken.None);

        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file.ToArray())), sha256);
        Assert.True(clear.AsSpan().SequenceEqual(opened.ToArray()));
    }

    [Fact]
    public async Task ASealedDump_ThatWasCutOrChanged_IsRefused()
    {
        const int Piece = 4 + 1024 * 1024 + 16;
        var key = new byte[32];
        using var file = new MemoryStream();
        await SealedStream.SealAsync(new MemoryStream(new byte[2 * 1024 * 1024 + 5]), file, key, CancellationToken.None);
        var good = file.ToArray();
        byte[] changed = [.. good];
        changed[100] ^= 1;

        foreach (var bad in new byte[][] { [], good[..3], good[..^1], good[..Piece], good[..(2 * Piece)], good[Piece..], [.. good[Piece..(2 * Piece)], .. good[..Piece], .. good[(2 * Piece)..]], [.. good, .. good[(2 * Piece)..]], changed })
        {
            await Assert.ThrowsAsync<MoveRefusedException>(() => SealedStream.OpenAsync(new MemoryStream(bad), Stream.Null, key, CancellationToken.None));
        }
        await Assert.ThrowsAsync<MoveRefusedException>(() => SealedStream.OpenAsync(new MemoryStream(good), Stream.Null, [.. key[1..], 1], CancellationToken.None));
        await SealedStream.OpenAsync(new MemoryStream(good), Stream.Null, key, CancellationToken.None);
    }
}

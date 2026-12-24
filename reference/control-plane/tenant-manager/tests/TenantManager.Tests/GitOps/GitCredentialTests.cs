using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TenantManager.Api.GitOps;
using TenantManager.Api.Recovery;

namespace TenantManager.Tests.GitOps;

/// <summary>
/// The remote is configured with its password in the address. No process may show it in its arguments, no
/// clone may keep it, no message may print it; the Git host still gets it.
/// </summary>
public sealed class GitCredentialTests(SigningKeyFixture keys) : IClassFixture<SigningKeyFixture>, IDisposable
{
    private const string Password = "s3cr3t-p%40ss"; // %40: an @ in the password itself
    private static readonly string Basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("tenant-manager:s3cr3t-p@ss"));
    private readonly GitTestRepo _repo = new(keys);

    public void Dispose() => _repo.Dispose();

    /// <summary>A host that refuses everybody and remembers what it was given.</summary>
    private static async Task<(string? Seen, Exception Error, List<ProcessStartInfo> Started)> Against(GitOpsOptions options, Func<GitOpsOptions, Task> act)
    {
        using var host = new TcpListener(IPAddress.Loopback, 0); // it holds its port from the start
        host.Start();
        var port = ((IPEndPoint)host.LocalEndpoint).Port;
        string? seen = null;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await host.AcceptTcpClientAsync();
                using var reader = new StreamReader(client.GetStream());
                while (await reader.ReadLineAsync() is { Length: > 0 } line)
                {
                    seen ??= line.StartsWith("Authorization: ", StringComparison.OrdinalIgnoreCase) ? line["Authorization: ".Length..] : null;
                }
                await client.GetStream().WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            }
        });
        options.Remote = $"http://tenant-manager:{Password}@127.0.0.1:{port}/git/tenants.git";
        var started = new List<ProcessStartInfo>();
        GitCli.StartingForTests.Value = started.Add;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => act(options));
        GitCli.StartingForTests.Value = null;
        host.Stop();
        await serving.ContinueWith(_ => { }, TaskScheduler.Default);
        return (seen, error, started);
    }

    public static TheoryData<string> Users => ["writer", "reader", "recovery"];

    [Theory]
    [MemberData(nameof(Users))]
    public async Task TheHostGetsTheCredential_AndNoArgumentNoCloneAndNoMessageHasIt(string user)
    {
        var (seen, error, started) = await Against(_repo.Options(user), o => user switch
        {
            "writer" => new GitCliWriter(o, new FakePurgeLookup()).WriteTenantAsync(new TenantSpec("acme", "prod", 1, "standard", "customer", "cad", "standard", Lifecycle.Active), CancellationToken.None),
            "reader" => new GitTenantRepository(o).ReadHeadAsync(CancellationToken.None),
            _ => new RecoveryWriter(o).WriteAsync(null, [new FileChange("acme", null, "x")], "t", (_, _, _) => Task.CompletedTask, () => Task.CompletedTask, CancellationToken.None),
        });

        Assert.Equal($"Basic {Basic}", seen);
        Assert.NotEmpty(started);
        foreach (var secret in new[] { "s3cr3t", Basic })
        {
            Assert.DoesNotContain(started.SelectMany(p => p.ArgumentList), a => a.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(secret, error.ToString());
            foreach (var file in Directory.EnumerateFiles(_repo.Root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(_repo.Remote, StringComparison.Ordinal)))
            {
                Assert.DoesNotContain(secret, await File.ReadAllTextAsync(file));
            }
        }
    }

    /// <summary>A clone made before this change has the address with the password in its configuration: the next use cleans it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOlderClone_LosesThePassword(bool writer)
    {
        var options = _repo.Options();
        var dir = writer ? options.WorkDir : options.WorkDir + "-reader";
        _repo.Git(_repo.Root, "init", "--quiet", dir);
        _repo.Git(dir, "remote", "add", "origin", $"http://tenant-manager:{Password}@127.0.0.1:1/git/tenants.git");

        await Against(options, o => writer
            ? new GitCliWriter(o, new FakePurgeLookup()).WriteTenantAsync(new TenantSpec("acme", "prod", 1, "standard", "customer", "cad", "standard", Lifecycle.Active), CancellationToken.None)
            : new GitTenantRepository(o).ReadHeadAsync(CancellationToken.None));

        Assert.DoesNotContain("s3cr3t", await File.ReadAllTextAsync(Path.Combine(dir, ".git", "config")));
    }

    /// <summary>Settings that the caller gave to git by the environment stay, as t2.sh gives its header.</summary>
    [Fact]
    public async Task AnAddressWithoutAPassword_AddsNothing()
    {
        var started = new List<ProcessStartInfo>();
        GitCli.StartingForTests.Value = started.Add;
        await new GitTenantRepository(_repo.Options()).ReadHeadAsync(CancellationToken.None);
        GitCli.StartingForTests.Value = null;

        Assert.All(started, p => Assert.Equal(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), p.Environment.TryGetValue("GIT_CONFIG_COUNT", out var n) ? n : null));
    }
}

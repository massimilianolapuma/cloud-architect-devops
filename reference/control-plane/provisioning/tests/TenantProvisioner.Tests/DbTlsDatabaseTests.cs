using System.Text;
using Npgsql;

namespace TenantProvisioner.Tests;

/// <summary>
/// The same on a real PostgreSQL 17 (task services:test:db), which gets a certificate of a CA made for the test. The
/// server of that task has no TLS of its own, so its superuser writes the files and turns it on; the end turns it
/// off. Without TENANT_MANAGER_TEST_DB these tests fail; they never skip.
/// </summary>
[Trait("Category", "Database")]
public sealed class DbTlsDatabaseTests : IAsyncLifetime
{
    private readonly string _server = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
        ?? throw new InvalidOperationException("TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
    private readonly string _role = $"tenant_tls_{Guid.NewGuid():N}"[..24];
    private readonly string _password = Guid.NewGuid().ToString("N");
    private readonly TestCa _ca = new();

    public async Task InitializeAsync()
    {
        await AdminAsync($"CREATE ROLE {_role} LOGIN PASSWORD '{_password}'");
        await AdminAsync($"CREATE DATABASE {_role} OWNER {_role}");
    }

    public async Task DisposeAsync()
    {
        await AdminAsync("ALTER SYSTEM RESET ssl");
        await AdminAsync("ALTER SYSTEM RESET ssl_cert_file");
        await AdminAsync("ALTER SYSTEM RESET ssl_key_file");
        await AdminAsync("SELECT pg_reload_conf()");
        await AdminAsync("COPY (SELECT 1) TO PROGRAM 'rm -f cad-test.crt cad-test.key'");
        await AdminAsync($"DROP DATABASE IF EXISTS {_role} WITH (FORCE)");
        await AdminAsync($"DROP ROLE IF EXISTS {_role}");
        _ca.Dispose();
    }

    private async Task AdminAsync(string sql)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Pooling = false }.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The key of the test goes through the server's own program, with rights for its owner only, as the server demands.</summary>
    private async Task ServeAsync(string name)
    {
        var (certificate, pem, key) = _ca.Issue(name);
        certificate.Dispose();
        foreach (var (file, text) in new[] { ("cad-test.crt", pem), ("cad-test.key", key) })
        {
            await AdminAsync($"COPY (SELECT '{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}') TO PROGRAM 'umask 077; base64 -d > {file}'");
        }
        await AdminAsync("ALTER SYSTEM SET ssl_cert_file = 'cad-test.crt'");
        await AdminAsync("ALTER SYSTEM SET ssl_key_file = 'cad-test.key'");
        await AdminAsync("ALTER SYSTEM SET ssl = on");
        await AdminAsync("SELECT pg_reload_conf()");
        await Task.Delay(TimeSpan.FromSeconds(1)); // the server reads it asynchronously
    }

    private async Task<bool> UsesTlsAsync(string caFile)
    {
        var to = new NpgsqlConnectionStringBuilder(_server);
        await using var c = await Provisioner.OpenAsync(new DbEndpoint(to.Host!, to.Port, CaFile: caFile), _role, _password, _role, CancellationToken.None);
        await using var command = new NpgsqlCommand("SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()", c);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task TheRightCaAndName_Open()
    {
        await ServeAsync("127.0.0.1");

        Assert.True(await UsesTlsAsync(_ca.File));
    }

    [Fact]
    public async Task AWrongCa_IsRefused()
    {
        using var other = new TestCa();
        await ServeAsync("127.0.0.1");

        await Assert.ThrowsAsync<NpgsqlException>(() => UsesTlsAsync(other.File));
        Assert.True(await UsesTlsAsync(_ca.File)); // the control
    }

    [Fact]
    public async Task AWrongName_IsRefused()
    {
        await ServeAsync("shared-rw.data");

        await Assert.ThrowsAsync<NpgsqlException>(() => UsesTlsAsync(_ca.File));
        await ServeAsync("127.0.0.1");
        Assert.True(await UsesTlsAsync(_ca.File)); // the control: only the name was wrong
    }

    [Fact]
    public async Task AServerWithoutTls_IsRefused() => await Assert.ThrowsAsync<NpgsqlException>(() => UsesTlsAsync(_ca.File));

    /// <summary>A database that is absent, said by the right server and by one with another CA.</summary>
    [Fact]
    public async Task AnAbsentDatabase_IsBelievedOnlyFromTheRightServer()
    {
        using var other = new TestCa();
        await ServeAsync("127.0.0.1");
        var to = new NpgsqlConnectionStringBuilder(_server);
        var report = new Report();

        await Assert.ThrowsAsync<NpgsqlException>(() => VerifyAsync(other.File));
        Assert.Empty(report.Verified);
        await VerifyAsync(_ca.File);
        Assert.Single(report.Verified);

        Task VerifyAsync(string ca) => Provisioner.VerifyAbsentAsync(new DbEndpoint(to.Host!, to.Port, CaFile: ca), new DbCredential(_role, _password),
            "tenant_absent", TimeSpan.Zero, report, CancellationToken.None);
    }
}

using System.Globalization;
using Npgsql;

namespace TenantProvisioner;

/// <summary>The probe's arguments: a command and flags given as pairs.</summary>
public sealed record ProbeArgs(string Command, string CredentialDir, string? Db, string? Sql, int IntervalMs, string CaFile)
{
    private static readonly string[] Commands = ["connect", "exec", "write-loop"];
    private static readonly string[] Flags = ["--credential-dir", "--db", "--sql", "--interval-ms", "--db-ca-file"];

    public static ProbeArgs Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !Commands.Contains(args[0]))
        {
            throw new ArgumentException($"probe command must be one of {string.Join(", ", Commands)}");
        }
        var values = JobOptions.Read(args.Skip(1).ToList(), Flags);
        var dir = values.GetValueOrDefault("--credential-dir") ?? throw new ArgumentException("missing --credential-dir");
        var interval = values.TryGetValue("--interval-ms", out var ms) ? int.Parse(ms, CultureInfo.InvariantCulture) : 200;
        return new ProbeArgs(args[0], dir, values.GetValueOrDefault("--db"), values.GetValueOrDefault("--sql"), interval,
            values.TryGetValue("--db-ca-file", out var ca) && ca.Length > 0 ? ca : throw new ArgumentException("missing --db-ca-file"));
    }
}

/// <summary>A database credential as a mounted Secret holds it (one file per key).</summary>
public sealed record ProbeCredential(string Host, int Port, string Username, string Password, string Db)
{
    public override string ToString() => $"ProbeCredential {{ {Username}@{Host}:{Port}/{Db} }}";
}

/// <summary>
/// A test tool in the provisioner's image, used by reference/control-plane/check.sh from Pods
/// of a tenant's namespace with the tenant's own credential mounted: it reports connection
/// outcomes by SQLSTATE, of a server whose certificate was checked (psql prints no SQLSTATE for a refused connection), runs SQL as the
/// tenant, and is the writer of the tier change (A6). It never prints a password.
/// </summary>
public static class Probe
{
    public static ProbeCredential ReadCredential(string dir)
    {
        string F(string key) => File.ReadAllText(Path.Combine(dir, key)).Trim();
        return new ProbeCredential(F("host"), int.Parse(F("port"), CultureInfo.InvariantCulture), F("username"), F("password"), F("dbname"));
    }

    /// <summary><c>ok</c>, <c>sqlstate XXXXX</c> for an error of the server, <c>error &lt;type&gt;</c> otherwise.</summary>
    public static string Outcome(Exception? e) => e switch
    {
        null => "ok",
        PostgresException p => $"sqlstate {p.SqlState}",
        _ => $"error {e.GetType().Name}",
    };

    /// <summary>A line of the writer: <c>ok|err &lt;seq&gt; &lt;unix ms&gt; &lt;host&gt; [&lt;code&gt;]</c>.</summary>
    public static string WriteLine(long seq, long unixMs, string host, Exception? e) => e switch
    {
        null => $"ok {seq} {unixMs} {host}",
        PostgresException p => $"err {seq} {unixMs} {host} {p.SqlState}",
        NpgsqlException => $"err {seq} {unixMs} {host} connect",
        _ => $"err {seq} {unixMs} {host} {e.GetType().Name}",
    };

    public static async Task<int> RunAsync(IReadOnlyList<string> args)
    {
        var a = ProbeArgs.Parse(args);
        switch (a.Command)
        {
            case "connect":
            {
                var c = ReadCredential(a.CredentialDir);
                try
                {
                    await using var conn = await OpenAsync(c, a.Db ?? c.Db, a.CaFile, CancellationToken.None);
                    Console.WriteLine(Outcome(null));
                }
                catch (Exception e) when (e is PostgresException or NpgsqlException or TimeoutException)
                {
                    Console.WriteLine(Outcome(e));
                }
                return 0;
            }
            case "exec":
            {
                var c = ReadCredential(a.CredentialDir);
                try
                {
                    await using var conn = await OpenAsync(c, a.Db ?? c.Db, a.CaFile, CancellationToken.None);
                    Console.WriteLine(await LastScalarAsync(conn, a.Sql ?? throw new ArgumentException("missing --sql")));
                }
                catch (PostgresException e)
                {
                    Console.WriteLine(Outcome(e));
                }
                return 0;
            }
            default:
                await WriteLoopAsync(a.CredentialDir, a.IntervalMs, a.CaFile);
                return 0;
        }
    }

    /// <summary>The first column of the first row of the last result set that has rows.</summary>
    private static async Task<string> LastScalarAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        string? last = null;
        do
        {
            if (reader.FieldCount > 0 && await reader.ReadAsync())
            {
                last = reader.IsDBNull(0) ? "" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture);
            }
        }
        while (await reader.NextResultAsync());
        return last ?? "";
    }

    /// <summary>
    /// The writer of A6: every interval, one INSERT into <c>writes</c> with the credential
    /// read again from the mounted Secret, so that a switched credential is picked up as soon
    /// as the kubelet updates the volume. One line per attempt.
    /// </summary>
    private static async Task WriteLoopAsync(string dir, int intervalMs, string caFile)
    {
        NpgsqlConnection? conn = null;
        ProbeCredential? used = null;
        var tableReady = false;
        for (long seq = 1; ; seq++)
        {
            var c = ReadCredential(dir);
            Exception? error = null;
            try
            {
                if (conn is null || used != c)
                {
                    if (conn is not null)
                    {
                        await conn.DisposeAsync();
                    }
                    conn = null;
                    conn = await OpenAsync(c, c.Db, caFile, CancellationToken.None, timeoutSeconds: 3);
                    used = c;
                }
                if (!tableReady)
                {
                    await using var create = new NpgsqlCommand(
                        "CREATE TABLE IF NOT EXISTS writes (seq bigint PRIMARY KEY, at timestamptz NOT NULL DEFAULT now(), host text NOT NULL)", conn);
                    await create.ExecuteNonQueryAsync();
                    tableReady = true;
                }
                await using var insert = new NpgsqlCommand("INSERT INTO writes (seq, host) VALUES (@seq, @host)", conn);
                insert.Parameters.AddWithValue("seq", seq);
                insert.Parameters.AddWithValue("host", c.Host);
                await insert.ExecuteNonQueryAsync();
            }
            catch (Exception e) when (e is PostgresException or NpgsqlException or TimeoutException or InvalidOperationException)
            {
                error = e;
                if (conn is not null)
                {
                    await conn.DisposeAsync();
                }
                conn = null;
            }
            Console.WriteLine(WriteLine(seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), c.Host, error));
            await Task.Delay(intervalMs);
        }
    }

    private static async Task<NpgsqlConnection> OpenAsync(ProbeCredential c, string db, string caFile, CancellationToken ct, int timeoutSeconds = 10)
    {
        var csb = DbTls.Builder(new DbEndpoint(c.Host, c.Port, CaFile: caFile), new DbCredential(c.Username, c.Password), db);
        csb.Timeout = timeoutSeconds;
        csb.CommandTimeout = 10;
        var conn = new NpgsqlConnection(csb.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }
}

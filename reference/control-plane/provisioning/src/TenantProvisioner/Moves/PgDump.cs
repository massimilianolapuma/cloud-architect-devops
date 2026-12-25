using System.Diagnostics;
using System.Globalization;

namespace TenantProvisioner.Moves;

/// <summary>
/// pg_dump, which has to be in the Job's image: today it is not. Both sides need the same version, 17.12 or later of
/// that line, for <c>--restrict-key</c>. The password goes into its environment, not on its command line.
/// </summary>
public static class PgDump
{
    public static ProcessStartInfo Schema(DbEndpoint server, DbCredential credential, string db, string snapshot) =>
        Start(server, credential, db, snapshot, "--schema-only", $"--restrict-key={ListSql.RestrictKey}");

    /// <summary>The whole database, large objects included, for a rehearsal.</summary>
    public static ProcessStartInfo Data(DbEndpoint server, DbCredential credential, string db, string snapshot, string file) =>
        Start(server, credential, db, snapshot, "--format=custom", $"--file={file}");

    public static async Task<string> RunAsync(ProcessStartInfo start, CancellationToken ct)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pg_dump did not start");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return process.ExitCode == 0 ? await output : throw new PostconditionException($"pg_dump ended with {process.ExitCode}: {(await errors).Trim()}");
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static ProcessStartInfo Start(DbEndpoint server, DbCredential credential, string db, string snapshot, params string[] more)
    {
        var start = new ProcessStartInfo("pg_dump") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        string[] arguments =
        [
            $"--host={server.Host}", string.Create(CultureInfo.InvariantCulture, $"--port={server.Port}"), $"--username={credential.Username}", $"--dbname={db}",
            "--no-password", "--no-owner", "--no-acl", $"--snapshot={snapshot}", .. more,
        ];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["PGPASSWORD"] = credential.Password;
        start.Environment["PGSSLMODE"] = server.Encrypt ? "require" : "disable";
        return start;
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TenantProvisioner.Moves;

/// <summary>
/// pg_dump and pg_restore, as the tenant's own role. An administrator runs neither: a dump brings the tenant's code,
/// which would run with the administrator's rights. The password and the demands on the server (<see cref="DbTls"/>) go
/// into the environment, not on a command line.
/// </summary>
public static partial class PgTools
{
    public static ProcessStartInfo Schema(DbEndpoint server, DbCredential credential, string db, string snapshot) =>
        Start("pg_dump", server, credential, db, "--no-owner", "--no-acl", $"--snapshot={snapshot}", "--schema-only", $"--restrict-key={ListSql.RestrictKey}");

    /// <summary>
    /// The whole database, large objects included, to standard output. Not the extensions: some need an administrator,
    /// so the operator makes them at the target before the load. The first list has them, so a missing one is found.
    /// </summary>
    public static ProcessStartInfo Dump(DbEndpoint server, DbCredential credential, string db, string snapshot) =>
        Start("pg_dump", server, credential, db, "--format=custom", "--exclude-extension=*", $"--snapshot={snapshot}");

    /// <summary>From standard input, in one transaction. Everything belongs to the tenant's role afterwards; no rights are carried.</summary>
    public static ProcessStartInfo Restore(DbEndpoint server, DbCredential credential, string db) =>
        Start("pg_restore", server, credential, db, "--no-owner", "--no-acl", "--single-transaction", "--exit-on-error");

    /// <summary>17.12 or later of 17: before 17.6 there is no <c>--restrict-key</c>, and another major writes another dump.</summary>
    public static async Task<string> VersionAsync(string program, CancellationToken ct)
    {
        var text = await TextAsync(new ProcessStartInfo(program, "--version") { UseShellExecute = false }, ct);
        return VersionIn(text) ?? throw new MoveRefusedException($"{program} is not 17.12 or later of PostgreSQL 17: {text.Trim()}");
    }

    internal static string? VersionIn(string text) =>
        VersionText().Match(text) is { Success: true } m && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) >= 12 ? $"17.{m.Groups[1].Value}" : null;

    public static async Task<string> TextAsync(ProcessStartInfo start, CancellationToken ct)
    {
        using var text = new MemoryStream();
        await RunAsync(start, null, (output, token) => output.CopyToAsync(text, token), ct);
        return System.Text.Encoding.UTF8.GetString(text.ToArray());
    }

    /// <summary>
    /// Runs a program with its input and output as streams. If the input fails, the program is killed: it must not take
    /// half a dump for a whole one and commit it.
    /// </summary>
    public static async Task RunAsync(ProcessStartInfo start, Func<Stream, CancellationToken, Task>? input, Func<Stream, CancellationToken, Task>? output, CancellationToken ct)
    {
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var errors = process.StandardError.ReadToEndAsync(stop.Token);
            var read = OrKillAsync(output is null ? process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, stop.Token) : output(process.StandardOutput.BaseStream, stop.Token));
            var given = OrKillAsync(GiveAsync());
            await process.WaitForExitAsync(stop.Token);
            await given; // what failed here comes first: the exit code is then of the kill
            await read;
            if (process.ExitCode != 0)
            {
                throw new PostconditionException($"{start.FileName} ended with {process.ExitCode}: {FirstLine(await errors)}");
            }
        }
        finally
        {
            await stop.CancelAsync();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        async Task GiveAsync()
        {
            if (input is not null)
            {
                try
                {
                    await input(process.StandardInput.BaseStream, stop.Token);
                }
                catch (IOException) when (process.WaitForExit(TimeSpan.FromSeconds(5)))
                {
                    return; // it ended first, and its exit code says why
                }
            }
            process.StandardInput.Close();
        }

        async Task OrKillAsync(Task work)
        {
            try
            {
                await work;
            }
            catch
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
        }
    }

    /// <summary>The first line only: the ones after it can quote a row (DETAIL, CONTEXT).</summary>
    private static string FirstLine(string errors) => errors.Trim().Split('\n')[0];

    private static ProcessStartInfo Start(string program, DbEndpoint server, DbCredential credential, string db, params string[] more)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        var host = DbTls.LibpqEnvironment(start.Environment, server, credential);
        string[] arguments =
        [
            $"--host={host}", string.Create(CultureInfo.InvariantCulture, $"--port={server.Port}"), $"--username={credential.Username}", $"--dbname={db}", "--no-password", .. more,
        ];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    [GeneratedRegex("\\(PostgreSQL\\) 17\\.([0-9]+)\\b", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();
}

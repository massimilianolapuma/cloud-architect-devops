using System.Diagnostics;

namespace TenantManager.Api.GitOps;

public sealed record GitResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Runs <c>git</c> with an argument list, never through a shell, in an
/// environment isolated from the machine's Git configuration: no global or
/// system config, no prompts, and the service's own GnuPG home.
/// </summary>
public static class GitCli
{
    public static async Task<GitResult> RunAsync(string workDir, IReadOnlyList<string> args, string? gnupgHome, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_ALL"] = "C";
        if (gnupgHome is not null)
        {
            psi.Environment["GNUPGHOME"] = gnupgHome;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return new GitResult(process.ExitCode, await stdout, await stderr);
    }
}

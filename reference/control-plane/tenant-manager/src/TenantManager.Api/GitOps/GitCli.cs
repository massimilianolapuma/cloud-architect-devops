using System.Diagnostics;
using System.Text;

namespace TenantManager.Api.GitOps;

public sealed record GitResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// The remote without the credential that its configured address may hold. The address alone goes into
/// arguments and clones; the credential reaches <c>git</c> by its environment, as a header for that host only.
/// </summary>
public sealed record GitRemote(string Url, string? Host, string? Header)
{
    public static GitRemote Of(string configured)
    {
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length == 0)
        {
            return new GitRemote(configured, null, null);
        }
        var start = configured.IndexOf("://", StringComparison.Ordinal) + 3;
        var user = string.Join(':', uri.UserInfo.Split(':', 2).Select(Uri.UnescapeDataString));
        return new GitRemote(configured[..start] + configured[(configured.IndexOf('@', start) + 1)..], $"{uri.Scheme}://{uri.Authority}/",
            $"Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes(user.Contains(':') ? user : user + ':'))}");
    }

    /// <summary>One more setting after those that the caller's environment already gives to git.</summary>
    public void AddTo(IDictionary<string, string?> environment)
    {
        if (Header is null)
        {
            return;
        }
        var n = environment.TryGetValue("GIT_CONFIG_COUNT", out var count) && int.TryParse(count, out var given) ? given : 0;
        environment[$"GIT_CONFIG_KEY_{n}"] = $"http.{Host}.extraHeader";
        environment[$"GIT_CONFIG_VALUE_{n}"] = Header;
        environment["GIT_CONFIG_COUNT"] = $"{n + 1}";
    }

    /// <summary>Never the header: a record prints its members.</summary>
    public override string ToString() => Url;
}

/// <summary>
/// Runs <c>git</c> with an argument list, never through a shell, in an
/// environment isolated from the machine's Git configuration: no global or
/// system config, no prompts, and the service's own GnuPG home.
/// </summary>
public static class GitCli
{
    /// <summary>Test seam: sees every process of this flow before it starts.</summary>
    internal static readonly AsyncLocal<Action<ProcessStartInfo>?> StartingForTests = new();

    public static async Task<GitResult> RunAsync(string workDir, IReadOnlyList<string> args, string? gnupgHome, CancellationToken ct, GitRemote? remote = null)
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
        remote?.AddTo(psi.Environment);

        StartingForTests.Value?.Invoke(psi);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return new GitResult(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            // Not left behind: a push that goes on after its caller has given up could land much later.
            process.Kill(entireProcessTree: true);
            throw;
        }
    }
}

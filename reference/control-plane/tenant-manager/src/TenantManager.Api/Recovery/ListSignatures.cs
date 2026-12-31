using System.Diagnostics;
using System.Text;

namespace TenantManager.Api.Recovery;

/// <summary>
/// The signatures under a list: detached GnuPG signatures over its exact bytes
/// (<c>gpg --armor --detach-sign list.txt</c>), one file per person, by two different people of
/// <c>Recovery:Signers</c>. The service's own key never counts: it would sign for itself.
/// </summary>
public static class ListSignatures
{
    public const int Needed = 2;

    /// <summary>One good signature: the person, and the key that made it.</summary>
    public sealed record Signature(string Name, string Fingerprint);

    /// <summary>Those who signed, each with the key. Refuses when any signature is not good, or fewer than two people signed.</summary>
    public static async Task<IReadOnlyList<Signature>> VerifyAsync(byte[] list, IReadOnlyList<string> signatureFiles, IReadOnlyList<RecoverySigner> signers,
        string serviceKey, string? gnupgHome, CancellationToken ct)
    {
        var by = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in signatureFiles)
        {
            var fingerprint = File.Exists(file) ? await SignedByAsync(list, file, gnupgHome, ct) : null;
            if (fingerprint is null)
            {
                throw new RecoveryRefusedException($"{Path.GetFileName(file)}: no good signature of this list");
            }
            var signer = signers.FirstOrDefault(s => string.Equals(s.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.Name));
            if (signer is null || string.Equals(fingerprint, serviceKey, StringComparison.OrdinalIgnoreCase))
            {
                throw new RecoveryRefusedException($"{Path.GetFileName(file)}: key {fingerprint} is not of a person who may sign");
            }
            by[signer.Name.Trim()] = fingerprint.ToUpperInvariant();
        }
        return by.Count >= Needed ? by.Select(b => new Signature(b.Key, b.Value)).ToList()
            : throw new RecoveryRefusedException($"signed by {(by.Count == 0 ? "nobody" : string.Join(", ", by.Keys))}: two different people sign a list");
    }

    /// <summary>The fingerprint of the primary key of the one good signature in the file; null if there is anything else in it.</summary>
    internal static async Task<string?> SignedByAsync(byte[] list, string signatureFile, string? gnupgHome, CancellationToken ct) =>
        (await SignatureAsync(list, signatureFile, gnupgHome, ct))?.Fingerprint;

    /// <summary>The same, and the hour that is inside the signature: whoever changes it breaks the signature.</summary>
    internal static async Task<(string Fingerprint, DateTimeOffset At)?> SignatureAsync(byte[] list, string signatureFile, string? gnupgHome, CancellationToken ct)
    {
        var (exit, output) = await Gnupg.RunAsync(["--batch", "--no-auto-key-retrieve", "--status-fd", "1", "--verify", "--", Path.GetFullPath(signatureFile), "-"], list, gnupgHome, ct);
        var status = output.Split('\n').Where(l => l.StartsWith("[GNUPG:] ", StringComparison.Ordinal)).Select(l => l[9..].Trim().Split(' ')).ToList();
        // GOODSIG and not only VALIDSIG: an expired or revoked key gives a VALIDSIG too.
        var good = status.Count(l => l[0] == "GOODSIG");
        var valid = status.Where(l => l[0] == "VALIDSIG").ToList();
        return exit == 0 && status.Count(l => l[0] == "NEWSIG") == 1 && good == 1 && valid.Count == 1 && MadeAt(valid[0]) is { } at ? (valid[0][^1], at) : null;
    }

    /// <summary>VALIDSIG names the key, the day, and then the moment in seconds.</summary>
    private static DateTimeOffset? MadeAt(string[] valid) =>
        valid.Length > 3 && long.TryParse(valid[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
}

/// <summary>Runs <c>gpg</c> with an argument list, never through a shell, and gives it its input on the standard input.</summary>
internal static class Gnupg
{
    public static Task<(int ExitCode, string StdOut)> RunAsync(IReadOnlyList<string> args, string input, string? gnupgHome, CancellationToken ct) =>
        RunAsync(args, Encoding.UTF8.GetBytes(input), gnupgHome, ct);

    public static async Task<(int ExitCode, string StdOut)> RunAsync(IReadOnlyList<string> args, byte[] input, string? gnupgHome, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("gpg") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        psi.Environment["LC_ALL"] = "C";
        if (gnupgHome is not null)
        {
            psi.Environment["GNUPGHOME"] = gnupgHome;
        }
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("gpg did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(input, ct);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // gpg stopped before it read everything: it says why in its status, and nothing it says is good.
        }
        await process.WaitForExitAsync(ct);
        await stderr;
        return (process.ExitCode, await stdout);
    }
}

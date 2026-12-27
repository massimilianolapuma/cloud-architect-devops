using TenantManager.Api.Recovery;

namespace TenantManager.Api.Moves;

/// <summary>
/// Signs a text and tells who signed one. A signed file is the text, then one armored detached signature of
/// exactly these bytes, and nothing after it.
/// </summary>
public interface IMoveSeal
{
    Task<string> SignAsync(string text, CancellationToken ct);

    /// <summary>The text of the file, the fingerprint of the one key whose good signature it has, and when that was made; refuses anything else.</summary>
    Task<(string Text, string Fingerprint, DateTimeOffset At)> OpenAsync(string file, CancellationToken ct);
}

/// <summary>With GnuPG, and the key that signs the commits of the service.</summary>
public sealed class GnupgSeal(string signingKey, string? gnupgHome) : IMoveSeal
{
    private const string Begin = "-----BEGIN PGP SIGNATURE-----\n";
    private const string End = "\n-----END PGP SIGNATURE-----\n";

    public async Task<string> SignAsync(string text, CancellationToken ct)
    {
        var (exit, signature) = await Gnupg.RunAsync(["--batch", "--quiet", "--armor", "--local-user", signingKey, "--detach-sign"], text, gnupgHome, ct);
        var file = text + signature;
        return exit == 0 && Split(file) == text.Length ? file : throw new InvalidOperationException("gpg did not sign");
    }

    public async Task<(string Text, string Fingerprint, DateTimeOffset At)> OpenAsync(string file, CancellationToken ct)
    {
        var at = Split(file) ?? throw new MoveRefusedException("not one text with one signature after it");
        var signature = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(signature, file[at..], ct);
            var by = await ListSignatures.SignatureAsync(System.Text.Encoding.UTF8.GetBytes(file[..at]), signature, gnupgHome, ct);
            return by is var (fingerprint, made) ? (file[..at], fingerprint, made) : throw new MoveRefusedException("no good signature of this text");
        }
        finally
        {
            File.Delete(signature);
        }
    }

    /// <summary>Where the signature begins; null when the file is not one text, one signature, and its end.</summary>
    private static int? Split(string file)
    {
        var at = file.IndexOf(Begin, StringComparison.Ordinal);
        return at > 0 && file[at - 1] == '\n' && file.IndexOf("-----BEGIN", at + 1, StringComparison.Ordinal) < 0
            && file.IndexOf(End, StringComparison.Ordinal) == file.Length - End.Length ? at : null;
    }
}

/// <summary>A record with the file that it was read from.</summary>
public sealed record SignedRecord(MoveRecord Record, string File)
{
    /// <summary>When it was signed, by the clock of the hub that signed it. The hour is part of the signature.</summary>
    public DateTimeOffset SignedAt { get; init; }
}

public sealed record SignedIdList(IdList List, string File);

/// <summary>
/// Says which signed files this hub believes: the ones of a move between itself and a hub that it knows, signed
/// by the key of the hub that may say that kind. The emergency key counts for a refusal by two people and for
/// nothing else, and no other key counts for that one.
/// </summary>
public sealed class MoveBook(MoveOptions options, IMoveSeal seal)
{
    public string Hub => options.Hub;

    public async Task<SignedRecord> OpenAsync(string file, CancellationToken ct)
    {
        var (text, by, at) = await seal.OpenAsync(file, ct);
        var record = MoveRecord.Parse(text);
        CheckHubs(record.Source, record.Target);
        CheckKey(record.ShutOut is not null ? options.EmergencyKey : KeyOf(record.Signer), by,
            record.ShutOut is not null ? "a refusal by two people counts with the emergency key only" : $"a record `{record.Kind}` counts with the key of {record.Signer} only");
        return new SignedRecord(record, file) { SignedAt = at };
    }

    public async Task<SignedIdList> OpenListAsync(string file, CancellationToken ct)
    {
        var (text, by, _) = await seal.OpenAsync(file, ct);
        var list = IdList.Parse(text);
        CheckHubs(list.Source, list.Target);
        CheckKey(KeyOf(list.Source), by, $"this list counts with the key of {list.Source} only");
        return new SignedIdList(list, file);
    }

    /// <summary>Signs a text of this hub.</summary>
    public Task<string> SignAsync(string text, CancellationToken ct) => seal.SignAsync(text, ct);

    private void CheckHubs(string source, string target)
    {
        var other = source == options.Hub ? target : target == options.Hub ? source
            : throw new MoveRefusedException($"it is between {source} and {target}, and this hub is {options.Hub}");
        if (options.Peers.All(p => p.Name != other) && options.Former.All(p => p.Name != other))
        {
            throw new MoveRefusedException($"{other} is not a hub that {options.Hub} knows");
        }
    }

    private string KeyOf(string hub) => hub == options.Hub ? options.SigningKey
        : options.Peers.FirstOrDefault(p => p.Name == hub)?.Fingerprint ?? options.Former.Single(p => p.Name == hub).Fingerprint;

    private static void CheckKey(string expected, string by, string why)
    {
        if (!string.Equals(expected, by, StringComparison.OrdinalIgnoreCase))
        {
            throw new MoveRefusedException($"signed with key {by}: {why}");
        }
    }
}

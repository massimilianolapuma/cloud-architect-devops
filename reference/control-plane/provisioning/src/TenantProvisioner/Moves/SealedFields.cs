using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TenantProvisioner.Moves;

/// <summary>
/// The first line of a sealed file. <paramref name="PublicKey"/> is the SHA-256 of the public half that it was sealed
/// for; <paramref name="Keys"/> holds the data key and the hash key, encrypted to that half.
/// </summary>
internal sealed record SealedHead(
    [property: JsonPropertyName("sealed-fields")] int Version,
    [property: JsonPropertyName("tenant")] string Tenant,
    [property: JsonPropertyName("generation")] long Generation,
    [property: JsonPropertyName("stop")] long? Stop,
    [property: JsonPropertyName("pair")] string Pair,
    [property: JsonPropertyName("public-key-sha256")] string PublicKey,
    [property: JsonPropertyName("keys")] string Keys);

/// <summary>
/// The form of the file: a head, then one line for each batch, "more" or, for the end, "last". A batch is encrypted
/// with AES-256-GCM. Its number is the nonce, which is safe because each file has a data key of its own; the hash of
/// the head, the number and the word are authenticated with it, so no line can be changed, moved, repeated or left out.
/// </summary>
internal static class SealedForm
{
    public const int KeyBytes = 32;
    public const int TagBytes = 16;

    public static byte[] Nonce(int number)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(nonce.AsSpan(8), number);
        return nonce;
    }

    public static byte[] Authenticated(string head, int number, bool last)
    {
        var data = new byte[SHA256.HashSizeInBytes + 5];
        SHA256.HashData(Encoding.UTF8.GetBytes(head), data);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(SHA256.HashSizeInBytes), number);
        data[^1] = last ? (byte)1 : (byte)0;
        return data;
    }

    /// <summary>Reads a public half and says which one it is. Only RSA of 4096 bits, the one kind that a move makes.</summary>
    public static (RSA Key, string Sha256) PublicKey(string pem)
    {
        var key = RSA.Create();
        try
        {
            key.ImportFromPem(pem);
            return key.KeySize == 4096
                ? (key, Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo())))
                : throw new MoveRefusedException($"the public key of the move has {key.KeySize} bits, not 4096");
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new MoveRefusedException("the public key of the move cannot be read", e);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Seals the fields of one Job at the source for the target's key pair. Hash key and data key are random, live in this
/// object, and leave it only encrypted to the public half.
/// </summary>
public sealed class SealedWriter : IDisposable
{
    private readonly TextWriter _file;
    private readonly byte[] _dataKey = RandomNumberGenerator.GetBytes(SealedForm.KeyBytes);
    private readonly string _head;
    private readonly List<ClearField> _batch = [];
    private int _number;
    private bool _complete;

    public SealedWriter(TextWriter file, ListHeader header, string pair, string publicKeyPem)
    {
        _file = file;
        var (key, sha256) = SealedForm.PublicKey(publicKeyPem);
        using (key)
        {
            byte[] keys = [.. _dataKey, .. HashKey];
            // OAEP with SHA-256: what the transit engine should open by default (UNVERIFIED, see MovePair).
            var wrapped = Convert.ToBase64String(key.Encrypt(keys, RSAEncryptionPadding.OaepSHA256));
            CryptographicOperations.ZeroMemory(keys);
            _head = JsonSerializer.Serialize(new SealedHead(1, header.Tenant, header.Generation, header.Stop, pair, sha256, wrapped));
        }
    }

    /// <summary>For the second list of this Job. The Job at the target finds it in the file.</summary>
    public byte[] HashKey { get; } = RandomNumberGenerator.GetBytes(SealedForm.KeyBytes);

    public async Task AddAsync(ClearField field, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_complete, this);
        if (_batch.Count == TransitFields.MostInOneRequest)
        {
            await WriteAsync(last: false, ct);
        }
        _batch.Add(field);
    }

    /// <summary>Writes the last batch, also when it is empty. A file without it is refused.</summary>
    public async Task CompleteAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_complete, this);
        await WriteAsync(last: true, ct);
        _complete = true;
        await _file.FlushAsync(ct);
    }

    public void Dispose()
    {
        _complete = true;
        CryptographicOperations.ZeroMemory(_dataKey);
        CryptographicOperations.ZeroMemory(HashKey);
    }

    private async Task WriteAsync(bool last, CancellationToken ct)
    {
        if (_number == 0)
        {
            await _file.WriteAsync($"{_head}\n".AsMemory(), ct);
        }
        var clear = JsonSerializer.SerializeToUtf8Bytes(_batch);
        var line = new byte[clear.Length + SealedForm.TagBytes];
        using (var aes = new AesGcm(_dataKey, SealedForm.TagBytes))
        {
            aes.Encrypt(SealedForm.Nonce(_number), clear, line.AsSpan(0, clear.Length), line.AsSpan(clear.Length), SealedForm.Authenticated(_head, _number, last));
        }
        CryptographicOperations.ZeroMemory(clear);
        await _file.WriteAsync($"{(last ? "last" : "more")} {Convert.ToBase64String(line)}\n".AsMemory(), ct);
        _batch.Clear();
        _number++;
    }
}

/// <summary>Opens a sealed file at the target. What it gives is authenticated; anything cut or changed is refused.</summary>
public sealed class SealedReader : IDisposable
{
    private readonly TextReader _file;
    private readonly string _head;
    private readonly byte[] _dataKey;

    private SealedReader(TextReader file, string head, byte[] keys)
    {
        _file = file;
        _head = head;
        _dataKey = keys[..SealedForm.KeyBytes];
        HashKey = keys[SealedForm.KeyBytes..];
        CryptographicOperations.ZeroMemory(keys);
    }

    public byte[] HashKey { get; }

    /// <summary>
    /// Refuses a file of another tenant, generation or stop, a rehearsal's file at a stop and the reverse, and a file
    /// for another pair, before OpenBao is asked to open anything.
    /// </summary>
    public static async Task<SealedReader> OpenAsync(TextReader file, ListHeader expected, MovePair pair, CancellationToken ct)
    {
        var line = await file.ReadLineAsync(ct) ?? throw new MoveRefusedException("the sealed file is empty");
        byte[] wrapped;
        SealedHead head;
        try
        {
            head = JsonSerializer.Deserialize<SealedHead>(line) ?? throw new JsonException();
            wrapped = Convert.FromBase64String(head.Keys ?? "");
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            throw new MoveRefusedException("the head of the sealed file cannot be read", e);
        }
        if (head.Version != 1 || new ListHeader(head.Tenant, head.Generation, head.Stop) != expected)
        {
            throw new MoveRefusedException($"the sealed file is not for {expected}");
        }
        var (key, sha256) = SealedForm.PublicKey(await pair.PublicKeyAsync(ct));
        key.Dispose();
        if (head.Pair != pair.Name || head.PublicKey != sha256)
        {
            throw new MoveRefusedException($"the sealed file is for another key pair than {pair.Name}");
        }
        var keys = await pair.OpenAsync(wrapped, ct);
        return keys.Length == 2 * SealedForm.KeyBytes ? new SealedReader(file, line, keys) : throw new MoveRefusedException("the sealed file holds other keys than two of 32 bytes");
    }

    /// <summary>Encrypts every field with <paramref name="keyName"/> of this side and writes it into its row.</summary>
    /// <returns>How many fields were encrypted again.</returns>
    public async Task<long> WriteBackAsync(IFieldCipher cipher, string keyName, IFieldWriter database, CancellationToken ct)
    {
        long written = 0;
        await foreach (var batch in BatchesAsync(ct))
        {
            foreach (var column in batch.Where(f => f.Value is not null).GroupBy(f => (f.Table, f.Column)))
            {
                var fields = column.ToList();
                var closed = await cipher.CloseAsync(keyName, [.. fields.Select(f => f.Value!)], ct);
                await database.WriteAsync(column.Key.Table, column.Key.Column, [.. fields.Zip(closed, (f, c) => new StoredField(f.Key, c))], ct);
                fields.ForEach(f => CryptographicOperations.ZeroMemory(f.Value));
                written += fields.Count;
            }
        }
        return written;
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_dataKey);
        CryptographicOperations.ZeroMemory(HashKey);
    }

    private async IAsyncEnumerable<List<ClearField>> BatchesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        for (var number = 0; ; number++)
        {
            var line = await _file.ReadLineAsync(ct) ?? throw new MoveRefusedException("the sealed file was cut: its last batch is missing");
            var last = line.StartsWith("last ", StringComparison.Ordinal);
            if (last && await _file.ReadLineAsync(ct) is not null)
            {
                throw new MoveRefusedException("the sealed file goes on after its last batch");
            }
            yield return Open(line, number, last);
            if (last)
            {
                yield break;
            }
        }
    }

    private List<ClearField> Open(string line, int number, bool last)
    {
        try
        {
            var data = Convert.FromBase64String(last || line.StartsWith("more ", StringComparison.Ordinal) ? line[5..] : throw new FormatException("line"));
            var clear = new byte[Math.Max(0, data.Length - SealedForm.TagBytes)];
            using (var aes = new AesGcm(_dataKey, SealedForm.TagBytes))
            {
                aes.Decrypt(SealedForm.Nonce(number), data.AsSpan(0, clear.Length), data.AsSpan(clear.Length), clear, SealedForm.Authenticated(_head, number, last));
            }
            var fields = JsonSerializer.Deserialize<List<ClearField>>(clear)!;
            CryptographicOperations.ZeroMemory(clear);
            return fields;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException or JsonException)
        {
            throw new MoveRefusedException($"batch {number + 1} of the sealed file is not whole, not in its place, or was changed", e);
        }
    }
}

/// <summary>
/// The key pair of one move in the target's OpenBao. The private half never leaves it. That OpenBao
/// opens OAEP with SHA-256, with "vault:v1:" before the bytes, is UNVERIFIED until the trial with two OpenBao.
/// </summary>
public sealed class MovePair(OpenBaoClient bao, string mount, string name)
{
    public string Name => name;

    /// <summary>Makes the pair if it is not there, and gives its public half, for the signed <c>arrival</c>.</summary>
    public async Task<string> EnsureAsync(CancellationToken ct)
    {
        if (await bao.ReadAsync($"{mount}/keys/{name}", ct) is null)
        {
            await bao.WriteAsync($"{mount}/keys/{name}", new { type = "rsa-4096", exportable = false }, ct);
        }
        return await PublicKeyAsync(ct);
    }

    public async Task<string> PublicKeyAsync(CancellationToken ct)
    {
        var answer = await bao.ReadAsync($"{mount}/keys/{name}", ct) ?? throw new MoveRefusedException($"key pair {name} does not exist");
        var data = answer.GetProperty("data");
        // A key that was turned has a second version, and the signed arrival names the first.
        return data.GetProperty("type").GetString() == "rsa-4096" && !data.GetProperty("exportable").GetBoolean() && data.GetProperty("latest_version").GetInt32() == 1
            ? data.GetProperty("keys").GetProperty("1").GetProperty("public_key").GetString()!
            : throw new MoveRefusedException($"key pair {name} is not a pair of a move: rsa-4096, not exportable, one version");
    }

    internal async Task<byte[]> OpenAsync(byte[] wrapped, CancellationToken ct)
    {
        var answer = await bao.PostAsync($"{mount}/decrypt/{name}", new { ciphertext = "vault:v1:" + Convert.ToBase64String(wrapped) }, ct);
        return Convert.FromBase64String(answer.GetProperty("data").GetProperty("plaintext").GetString()!);
    }
}

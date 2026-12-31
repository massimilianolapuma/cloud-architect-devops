using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TenantProvisioner.Moves;

/// <summary>
/// The dump, sealed as it is written: pieces of 1 MiB, each with its length before it, encrypted with AES-256-GCM. The
/// key is for this one file. The number of the piece is the nonce, and number and "last" are authenticated, so a piece
/// that is missing, moved or changed is refused. Who made it is shown by the hash in the signed result only.
/// </summary>
public static class SealedStream
{
    private const int Piece = 1024 * 1024;

    /// <returns>The SHA-256 of what was written.</returns>
    public static async Task<string> SealAsync(Stream clear, Stream file, byte[] key, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var aes = new AesGcm(key, SealedForm.TagBytes);
        var now = new byte[Piece];
        var next = new byte[Piece];
        var count = await clear.ReadAtLeastAsync(now, Piece, throwOnEndOfStream: false, ct);
        for (var number = 0; ; number++)
        {
            // One piece ahead, to know which is the last.
            var following = count == Piece ? await clear.ReadAtLeastAsync(next, Piece, throwOnEndOfStream: false, ct) : 0;
            var line = new byte[4 + count + SealedForm.TagBytes];
            BinaryPrimitives.WriteInt32BigEndian(line, count);
            aes.Encrypt(SealedForm.Nonce(number), now.AsSpan(0, count), line.AsSpan(4, count), line.AsSpan(4 + count), Authenticated(number, following == 0));
            hash.AppendData(line);
            await file.WriteAsync(line, ct);
            if (following == 0)
            {
                await file.FlushAsync(ct);
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            (now, next, count) = (next, now, following);
        }
    }

    /// <summary>Opens the file. It gives a piece only after it was checked, and fails if the last one is missing.</summary>
    public static async Task OpenAsync(Stream file, Stream clear, byte[] key, CancellationToken ct)
    {
        using var aes = new AesGcm(key, SealedForm.TagBytes);
        var length = new byte[4];
        var more = await file.ReadAtLeastAsync(length, 4, throwOnEndOfStream: false, ct);
        for (var number = 0; ; number++)
        {
            var count = more == 4 ? BinaryPrimitives.ReadInt32BigEndian(length) : -1;
            if (count is < 0 or > Piece)
            {
                throw new MoveRefusedException("the sealed dump was cut or changed");
            }
            var piece = new byte[count + SealedForm.TagBytes];
            if (await file.ReadAtLeastAsync(piece, piece.Length, throwOnEndOfStream: false, ct) != piece.Length)
            {
                throw new MoveRefusedException("the sealed dump was cut");
            }
            more = await file.ReadAtLeastAsync(length, 4, throwOnEndOfStream: false, ct);
            var data = new byte[count];
            try
            {
                aes.Decrypt(SealedForm.Nonce(number), piece.AsSpan(0, count), piece.AsSpan(count), data, Authenticated(number, more == 0));
            }
            catch (CryptographicException e)
            {
                throw new MoveRefusedException($"piece {number + 1} of the sealed dump is not in its place, or was changed", e);
            }
            await clear.WriteAsync(data, ct);
            if (more == 0)
            {
                await clear.FlushAsync(ct);
                return;
            }
        }
    }

    private static byte[] Authenticated(int number, bool last)
    {
        var data = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(data, number);
        data[4] = last ? (byte)1 : (byte)0;
        return data;
    }
}

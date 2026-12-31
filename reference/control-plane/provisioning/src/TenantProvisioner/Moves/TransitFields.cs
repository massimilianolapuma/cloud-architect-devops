using System.Text.Json;

namespace TenantProvisioner.Moves;

/// <summary>Encrypts and decrypts many fields with one key of this side's OpenBao.</summary>
public interface IFieldCipher
{
    Task<IReadOnlyList<byte[]>> OpenAsync(string key, IReadOnlyList<string> ciphertexts, CancellationToken ct);

    Task<IReadOnlyList<string>> CloseAsync(string key, IReadOnlyList<byte[]> plaintexts, CancellationToken ct);
}

/// <summary>
/// The fields through OpenBao's transit engine, in batches. OpenBao refused 500 in one request ("exceeded maximum
/// number of strings") and took 400 (trial T4). Each item has one property only: another one would be more strings.
/// One field that does not open fails the whole batch.
/// </summary>
public sealed class TransitFields(OpenBaoClient bao, string mount) : IFieldCipher
{
    public const int MostInOneRequest = 400;

    /// <summary>A request has a size limit too. Proposed, not measured.</summary>
    private const int MostCharactersInOneRequest = 8 * 1024 * 1024;

    public async Task<IReadOnlyList<byte[]>> OpenAsync(string key, IReadOnlyList<string> ciphertexts, CancellationToken ct) =>
        [.. (await SendAsync("decrypt", key, "ciphertext", "plaintext", ciphertexts, ct)).Select(Convert.FromBase64String)];

    public Task<IReadOnlyList<string>> CloseAsync(string key, IReadOnlyList<byte[]> plaintexts, CancellationToken ct) =>
        SendAsync("encrypt", key, "plaintext", "ciphertext", [.. plaintexts.Select(p => Convert.ToBase64String(p))], ct);

    private async Task<IReadOnlyList<string>> SendAsync(string operation, string key, string give, string take, IReadOnlyList<string> values, CancellationToken ct)
    {
        var path = $"{mount}/{operation}/{key}";
        var results = new List<string>(values.Count);
        for (var start = 0; start < values.Count;)
        {
            var (end, characters) = (start, 0L);
            do
            {
                characters += values[end++].Length;
            }
            while (end < values.Count && end - start < MostInOneRequest && characters + values[end].Length <= MostCharactersInOneRequest);

            var batch = values.Skip(start).Take(end - start).Select(v => new Dictionary<string, string> { [give] = v }).ToList();
            var answer = await bao.PostAsync(path, new { batch_input = batch }, ct);
            var items = answer.GetProperty("data").GetProperty("batch_results").EnumerateArray().ToList();
            if (items.Count != batch.Count)
            {
                throw new HttpRequestException($"OpenBao {path}: {items.Count} results for {batch.Count} fields");
            }
            foreach (var item in items)
            {
                results.Add(item.TryGetProperty(take, out var value) && value.ValueKind == JsonValueKind.String && !Failed(item)
                    ? value.GetString()!
                    : throw new HttpRequestException($"OpenBao {path}: a field was refused"));
            }
            start = end;
        }
        return results;
    }

    private static bool Failed(JsonElement item) =>
        item.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String && error.GetString()!.Length > 0;
}

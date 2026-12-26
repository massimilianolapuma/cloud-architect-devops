using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TenantProvisioner.Moves;

/// <summary>
/// The list of the people whose rows were erased (ADR 0016; the form of reference/tenant-recovery): <c>since</c>, and
/// <c>lines</c> with <c>at</c>, <c>table</c>, <c>column</c> and <c>value</c>. It travels with every move, or a restore
/// of an older moment at the other hub would bring them back. Its values are personal data: no message repeats one.
/// </summary>
public static class Erasures
{
    /// <summary>How many lines the list has. What is not such a list is refused, and so is an empty file: a tenant without erasures has a list without lines.</summary>
    public static int Count(byte[] list) => Lines(list).Count;

    /// <summary>Whether every line of the other hub's list is in this hub's.</summary>
    public static bool Covers(byte[] ours, byte[] theirs) => Lines(theirs).IsSubsetOf(Lines(ours));

    private static HashSet<(string At, string Table, string Column, string Value)> Lines(byte[] list)
    {
        try
        {
            using var json = JsonDocument.Parse(list);
            _ = json.RootElement.GetProperty("since").GetDateTimeOffset();
            return [.. json.RootElement.GetProperty("lines").EnumerateArray().Select(l => (Text(l, "at"), Text(l, "table"), Text(l, "column"), Text(l, "value")))];
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new MoveRefusedException("the list of erasures cannot be read"); // without the cause, which can hold a value
        }

        static string Text(JsonElement line, string name) => line.GetProperty(name).GetString() ?? throw new FormatException(name);
    }
}

/// <summary>
/// The source's erasures as <c>in</c> writes them out for this hub: the signed hash of the result that they came with, a
/// salt, and the list as it was. The run <c>erasures</c> has no key and cannot open the sealed file, and whoever carries
/// files can change this one. So both runs say its SHA-256, and the service compares the two. The salt is there because
/// a plain hash of a short list would tell its content to whoever can guess it; it comes from the hash key of the sealed
/// file, so a repeated <c>in</c> writes the same bytes.
/// </summary>
public sealed record SourceErasures(
    [property: JsonPropertyName("result"), JsonRequired] string Result,
    [property: JsonPropertyName("salt"), JsonRequired] string Salt,
    [property: JsonPropertyName("list"), JsonRequired] JsonElement List)
{
    public static SourceErasures Of(string resultHash, byte[] hashKey, byte[] list)
    {
        using var salt = new KeyedHash(hashKey, "salt of the erasures");
        using var json = JsonDocument.Parse(list);
        return new SourceErasures(resultHash, salt.Finish(), json.RootElement.Clone());
    }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this);

    public static string Sha256(byte[] file) => Convert.ToHexStringLower(SHA256.HashData(file));

    /// <summary>A method, because a property would be written into the file.</summary>
    public string HashOfFile() => Sha256(ToBytes());

    public override string ToString() => $"SourceErasures {{ Result = {Result} }}";

    public static SourceErasures Read(byte[] file)
    {
        try
        {
            return JsonSerializer.Deserialize<SourceErasures>(file) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new MoveRefusedException("the source's erasures cannot be read"); // without the cause, which can hold a value
        }
    }
}

/// <summary>
/// The run <c>erasures</c>, at the target after <c>in</c>: waits until this hub's own list has every line of the source's.
/// It has no login, no key and no lock, so nothing waits for it but the acceptance, and it can be made again at any time.
/// </summary>
public sealed class ErasuresJob(IErasureFiles files)
{
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    /// <returns>The SHA-256 of the source's file that was compared, and how many lines it has.</returns>
    public async Task<(string Sha256, int Lines)> RunAsync(string resultHash, CancellationToken ct)
    {
        byte[]? given;
        while ((given = await files.SourceErasuresAsync(ct)) is null)
        {
            await Task.Delay(Pause, ct);
        }
        var source = SourceErasures.Read(given);
        if (source.Result != resultHash)
        {
            throw new MoveRefusedException("the source's erasures are of another result than this Job's");
        }
        var lines = JsonSerializer.SerializeToUtf8Bytes(source.List);
        var count = Erasures.Count(lines);
        while (!Covered(await files.OwnErasuresAsync(ct), lines))
        {
            await Task.Delay(Pause, ct);
        }
        return (SourceErasures.Sha256(given), count);
    }

    /// <summary>The list that was here before the load has not the lines yet, and half a file is no answer.</summary>
    private static bool Covered(byte[]? ours, byte[] theirs)
    {
        try
        {
            return ours is not null && Erasures.Covers(ours, theirs);
        }
        catch (MoveRefusedException)
        {
            return false;
        }
    }
}

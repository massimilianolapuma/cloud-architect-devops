using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TenantProvisioner.Moves;

/// <summary>
/// The one line that the Job at the source ends with: the hash of its lists, of the sealed dump and of the sealed file
/// with keys, fields and erasures, and a keyed hash of the list of erasures. The version of pg_dump is in the lists.
/// It holds no data of a tenant.
/// <para>
/// The source's service signs <see cref="Hash"/> in <c>copied</c>. The target takes nothing from the other side before
/// <see cref="Checked"/> has compared the line with that signed hash. This program verifies no signature: that is the
/// target's service, which has the source's key.
/// </para>
/// </summary>
public sealed partial record SourceResult(ListHeader Header, string ListsSha256, string DumpSha256, string SealedSha256, string ErasuresHmac)
{
    public string Hash => Sha256(ToString());

    /// <summary>The names are those that the service knows: it takes `dump`, `lists`, `sealed` and `erasures`, each once.</summary>
    public override string ToString() =>
        $"move-result/1 {Header} dump-sha256={DumpSha256} erasures-sha256={ErasuresHmac} lists-sha256={ListsSha256} sealed-sha256={SealedSha256}";

    /// <summary>
    /// Reads the source's result and refuses it unless its hash is the signed one and it is for this Job. Never pass a
    /// hash that only came along with the files.
    /// </summary>
    public static SourceResult Checked(string text, string signedHash, ListHeader expected)
    {
        if (Sha256(text) != signedHash)
        {
            throw new MoveRefusedException("the source's result is not the signed one");
        }
        var result = Parse(text);
        return result.Header == expected ? result : throw new MoveRefusedException($"the source's result is for another purpose: {result.Header}");
    }

    public static SourceResult Parse(string text)
    {
        var m = Form().Match(text);
        if (m.Success && Number("generation") is { } generation && (!m.Groups["stop"].Success || Number("stop") is not null))
        {
            var result = new SourceResult(new ListHeader(m.Groups["tenant"].Value, generation, Number("stop")),
                m.Groups["lists"].Value, m.Groups["dump"].Value, m.Groups["sealed"].Value, m.Groups["erasures"].Value);
            if (result.ToString() == text)
            {
                return result;
            }
        }
        throw new MoveRefusedException("the source's result cannot be read");

        long? Number(string group) => long.TryParse(m.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex("^move-result/1 purpose=(rehearsal|stop:(?<stop>[0-9]+)) tenant=(?<tenant>[a-z0-9-]+) generation=(?<generation>[0-9]+) dump-sha256=(?<dump>[0-9a-f]{64}) erasures-sha256=(?<erasures>[0-9a-f]{64}) lists-sha256=(?<lists>[0-9a-f]{64}) sealed-sha256=(?<sealed>[0-9a-f]{64})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}

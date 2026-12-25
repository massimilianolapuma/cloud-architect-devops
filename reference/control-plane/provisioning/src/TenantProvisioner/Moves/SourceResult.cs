using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TenantProvisioner.Moves;

/// <summary>
/// What the Job at the source made: the hash of its lists (tables, sequences, large objects, schema, and the keyed hashes
/// of the encrypted columns) and the hash of the whole sealed file. It is one short line without a tenant's data, which
/// fits into the message that Kubernetes keeps of an ended container.
/// <para>
/// The source's service signs <see cref="Hash"/>. The target takes nothing from the other side before
/// <see cref="Checked"/> has compared the line with that signed hash. This program verifies no signature: that is the
/// target's service, which has the source's key.
/// </para>
/// </summary>
public sealed partial record SourceResult(ListHeader Header, string ListsSha256, string SealedSha256)
{
    public string Hash => Sha256(ToString());

    public override string ToString() => $"move-result/1 {Header} lists-sha256={ListsSha256} sealed-sha256={SealedSha256}";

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

    /// <summary>
    /// For the service at the source: the hash to sign in a <c>departure</c>, of a result made in this stop of this
    /// tenant. A rehearsal's result is refused whatever is in it.
    /// </summary>
    public static string HashForDeparture(string text, string tenant, long generation, long stop)
    {
        var result = Parse(text);
        if (result.Header.IsRehearsal)
        {
            throw new MoveRefusedException("a rehearsal's result never serves a departure");
        }
        return result.Header == new ListHeader(tenant, generation, stop) ? result.Hash : throw new MoveRefusedException($"the result is of another stop: {result.Header}");
    }

    public static SourceResult Parse(string text)
    {
        var m = Form().Match(text);
        if (m.Success && long.TryParse(m.Groups["generation"].Value, out var generation)
            && (!m.Groups["stop"].Success || long.TryParse(m.Groups["stop"].Value, out _)))
        {
            var header = new ListHeader(m.Groups["tenant"].Value, generation, m.Groups["stop"].Success ? long.Parse(m.Groups["stop"].Value, System.Globalization.CultureInfo.InvariantCulture) : null);
            var result = new SourceResult(header, m.Groups["lists"].Value, m.Groups["sealed"].Value);
            if (result.ToString() == text)
            {
                return result;
            }
        }
        throw new MoveRefusedException("the source's result cannot be read");
    }

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex("^move-result/1 purpose=(rehearsal|stop:(?<stop>[0-9]+)) tenant=(?<tenant>[a-z0-9-]+) generation=(?<generation>[0-9]+) lists-sha256=(?<lists>[0-9a-f]{64}) sealed-sha256=(?<sealed>[0-9a-f]{64})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}

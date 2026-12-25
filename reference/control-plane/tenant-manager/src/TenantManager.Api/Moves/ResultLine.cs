using System.Globalization;
using System.Text.RegularExpressions;

namespace TenantManager.Api.Moves;

/// <summary>
/// The one line that the Job at the source ends with (<c>SourceResult</c> of the provisioner). It says for which
/// tenant, generation and stop its files were made, and the hash of each of them. The hash of the whole line is
/// what <c>copied</c> and the departure carry. A line that does not name lists, sealed fields and dump is refused:
/// what it leaves out, nothing signed would cover. The list of erasures is in the sealed file, so its hash may stand
/// there too and does not have to.
/// </summary>
public sealed partial record ResultLine(string Tenant, int Generation, int? Stop, string Lists, string Hash)
{
    public static ResultLine? Read(string? line)
    {
        if (line is null || Form().Match(line) is not { Success: true } m)
        {
            return null;
        }
        var hashes = m.Groups["name"].Captures.Zip(m.Groups["hash"].Captures).ToLookup(h => h.First.Value, h => h.Second.Value);
        if (hashes.Any(h => h.Count() != 1) || !new[] { "dump", "lists", "sealed" }.All(hashes.Contains) || hashes.Any(h => h.Key is not ("dump" or "lists" or "sealed" or "erasures"))
            || Number(m.Groups["generation"].Value) is not { } generation || (m.Groups["stop"].Success && Number(m.Groups["stop"].Value) is null))
        {
            return null;
        }
        return new ResultLine(m.Groups["tenant"].Value, generation, m.Groups["stop"].Success ? Number(m.Groups["stop"].Value) : null,
            "sha256:" + hashes["lists"].Single(), MoveText.Digest(line));
    }

    private static int? Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && n.ToString(CultureInfo.InvariantCulture) == text ? n : null;

    [GeneratedRegex("^move-result/1 purpose=(rehearsal|stop:(?<stop>[0-9]+)) tenant=(?<tenant>[a-z0-9-]+) generation=(?<generation>[0-9]+)( (?<name>[a-z]+)-sha256=(?<hash>[0-9a-f]{64}))+\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}

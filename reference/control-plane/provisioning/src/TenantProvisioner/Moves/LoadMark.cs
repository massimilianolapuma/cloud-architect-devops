using System.Globalization;
using System.Text.RegularExpressions;

namespace TenantProvisioner.Moves;

/// <summary>
/// The mark of a load that is not accepted, a comment on the database:
/// <c>loading:stop:&lt;number&gt;:&lt;hash&gt;</c> or <c>loading:rehearsal:&lt;number&gt;:&lt;hash&gt;</c>. It names what is
/// being loaded, by the signed hash of the source's result, so that a late Job of a rehearsal cannot take the loaded
/// data of a stop for its own, and the acceptance sees that the database holds what is accepted.
/// </summary>
public sealed partial record LoadMark(bool IsRehearsal, long Number, string ResultHash)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"loading:{(IsRehearsal ? "rehearsal" : "stop")}:{Number}:{ResultHash}");

    /// <summary>Whether a comment says that it is the mark of a load, readable or not.</summary>
    public static bool Claims(string? comment) => comment?.StartsWith("loading", StringComparison.Ordinal) == true;

    public static LoadMark? Read(string? comment) =>
        comment is not null && Form().Match(comment) is { Success: true } m && long.TryParse(m.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && new LoadMark(m.Groups["kind"].Value == "rehearsal", number, m.Groups["hash"].Value) is var mark && mark.ToString() == comment ? mark : null;

    /// <summary>
    /// Why a load with this mark may not begin over what is there, or null. A rehearsal never touches a stop's load; an
    /// older number never a newer one; one number has one result. A comment that is no mark is somebody's.
    /// </summary>
    public string? WhyNotOver(ArrivalState there)
    {
        if (there.Comment is null)
        {
            return there.HasObjects ? "the database is not empty and has no mark of a load" : null;
        }
        return Read(there.Comment) is not { } mark ? "the comment on the database is not a mark that can be read"
            : IsRehearsal && !mark.IsRehearsal ? $"the database has the load of stop {mark.Number}, and this is rehearsal {Number}"
            : mark.Number > Number ? $"the database has the load of a newer number, {mark.Number}, and this is {Number}"
            : mark.Number == Number && mark != this ? $"the database has another load with the same number, {Number}"
            : null;
    }

    [GeneratedRegex("^loading:(?<kind>stop|rehearsal):(?<number>[1-9][0-9]*):(?<hash>[0-9a-f]{64})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}

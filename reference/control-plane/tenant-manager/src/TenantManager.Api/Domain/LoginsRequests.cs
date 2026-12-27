using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TenantManager.Api.Domain;

/// <summary>
/// Which request the lists of a tenant are of (ADR 0014): <c>loginsRequest</c> of its file. The tenant chart puts it into the name and into a
/// label of the provisioning Job, so the completed Job of an earlier request never speaks for a later one, also when both ask for the same
/// lists: in between another Job may have given or taken a right, and failed. The value is new whenever a list changes, whoever changes it;
/// only the second file, which drops <c>loginsLeave</c>, is of the same request. Made here and nowhere else.
/// </summary>
/// <param name="next">For a test: what comes next. Null: a cryptographic random source.</param>
public sealed partial class LoginsRequests(Func<string>? next = null)
{
    public string New() => next?.Invoke() ?? RandomNumberGenerator.GetHexString(8, lowercase: true);

    /// <summary>
    /// The value that a comparison after an incident gives to every list, changed or not: a request, and what its Job did, may have been lost.
    /// The same for the same incident, so a comparison that runs again changes nothing, and a list that was signed still fits.
    /// </summary>
    public static string OfIncident(string incident, string tenant, LoginList logins, LoginList? leave) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{incident}\n{tenant}\n{logins.InFile}\n{(leave ?? []).InFile}")))[..8];

    public static bool IsOne(string? value) => value is not null && Pattern().IsMatch(value);

    [GeneratedRegex(@"^[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

using System.Text.RegularExpressions;

namespace Dbrel;

/// <summary>
/// The name of the login of one release. The same rule as python/names.py and typescript/names.ts.
/// owner__r_release, as tenant_acme__r_1_6. The id of a tenant may end in digits but never has two hyphens in a
/// row, so no owner has "__", and no tenant's name can be another tenant's login. A login is recognised by its
/// whole name, never by how it begins: tenant_acme_corp is not a login of tenant_acme.
/// </summary>
public static partial class Names
{
    [GeneratedRegex(@"^tenant_[a-z][a-z0-9]*(_[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Owner();
    [GeneratedRegex(@"^(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    public static string Login(string owner, string release)
    {
        if (!Owner().IsMatch(owner)) { throw new ArgumentException($"not the owner of a tenant's database: {owner}"); }
        if (!Number().IsMatch(release)) { throw new ArgumentException($"not a release number: {release}"); }
        return $"{owner}__r_{release.Replace('.', '_')}";
    }

    /// <summary>The release that a login of this owner is for; null for every other name.</summary>
    public static string? Release(string owner, string name)
    {
        var begin = $"{owner}__r_";
        var release = Owner().IsMatch(owner) && name.StartsWith(begin, StringComparison.Ordinal) ? name[begin.Length..].Replace('_', '.') : "";
        return Number().IsMatch(release) && Login(owner, release) == name ? release : null;
    }
}

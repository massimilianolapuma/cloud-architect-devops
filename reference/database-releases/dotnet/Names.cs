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

    /// <summary>
    /// Who gets rights at the end of a run: the logins, and the releases that have none. Null when the login of the
    /// run's own release is missing: then nobody gets any, because its application would be left without rights. The
    /// release before may be without a login, and that is no error.
    /// </summary>
    public static (List<string> Give, List<string> Lacking)? Receivers(string owner, string own, IEnumerable<string> releases, ICollection<string> there)
    {
        if (!there.Contains(Login(owner, own))) { return null; }
        var has = releases.ToLookup(r => there.Contains(Login(owner, r)));
        return ([.. has[true].Select(r => Login(owner, r))], [.. has[false]]);
    }
}

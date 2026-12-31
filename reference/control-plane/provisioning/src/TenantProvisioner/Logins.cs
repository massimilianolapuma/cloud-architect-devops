using System.Text.RegularExpressions;

namespace TenantProvisioner;

/// <summary>
/// The name of the login of one release (ADR 0014): <c>tenant_acme__r_1_6</c>. The rule of the migrators
/// (reference/database-releases, Names). An id never has two hyphens in a row, so no tenant's role has "__" and no
/// tenant's login can be another's. A login is told by its whole name, never by how it begins: tenant_acme_corp is not
/// one of tenant_acme.
/// </summary>
public static partial class LoginNames
{
    public static bool IsRelease(string text) => Number().IsMatch(text);

    public static string Login(string owner, string release) => Owner().IsMatch(owner) && IsRelease(release)
        ? $"{owner}__r_{release.Replace('.', '_')}"
        : throw new ArgumentException($"no name of a login: {owner}, {release}");

    /// <summary>The release that a login of this owner is for; null for every other name.</summary>
    public static string? Release(string owner, string name)
    {
        var begin = $"{owner}__r_";
        var release = Owner().IsMatch(owner) && name.StartsWith(begin, StringComparison.Ordinal) ? name[begin.Length..].Replace('_', '.') : "";
        return IsRelease(release) && Login(owner, release) == name ? release : null;
    }

    /// <summary>The Secret with a login's name and password, beside the owner's.</summary>
    public static string Secret(string tenantId, string release) => $"tenant-{tenantId}--{Property(release)}-db";

    /// <summary>The property of the entry <c>logins</c> in OpenBao.</summary>
    public static string Property(string release) => IsRelease(release) ? $"r-{release.Replace('.', '-')}" : throw new ArgumentException($"not a release number: {release}");

    [GeneratedRegex("^tenant_[a-z][a-z0-9]*(_[a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Owner();

    [GeneratedRegex("^(0|[1-9][0-9]{0,3})\\.(0|[1-9][0-9]{0,3})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}

/// <summary>Who may log in as the application: releases, and the owner of the database for a tenant that still works as it.</summary>
public sealed record LoginList(IReadOnlyList<string> Releases, bool Owner)
{
    public const string Flag = "--logins";

    public static LoginList Parse(string text)
    {
        var entries = text.Split(',');
        if (entries.Distinct(StringComparer.Ordinal).Count() != entries.Length || entries.FirstOrDefault(e => e != "owner" && !LoginNames.IsRelease(e)) is not null)
        {
            throw new ArgumentException($"{Flag} is a list of release numbers and the word owner, each once");
        }
        return new LoginList([.. entries.Where(e => e != "owner")], entries.Contains("owner"));
    }

    /// <summary>The roles of the releases. The owner has the name of the database.</summary>
    public string[] Roles(string db) => [.. Releases.Select(r => LoginNames.Login(db, r))];

    public override string ToString() => string.Join(", ", Owner ? Releases.Append("owner") : Releases);
}

/// <summary>The list, with the credential of each of its releases in the same order.</summary>
public sealed record TenantLogins(LoginList List, IReadOnlyList<DbCredential> Credentials)
{
    /// <param name="read">Reads one Secret by its name.</param>
    public static async Task<TenantLogins?> ReadAsync(LoginList? list, TenantTarget tenant, Func<string, Task<DbCredential>> read)
    {
        if (list is null)
        {
            return null;
        }
        var credentials = new List<DbCredential>();
        foreach (var release in list.Releases)
        {
            var secret = LoginNames.Secret(tenant.Id, release);
            var credential = await read(secret);
            credentials.Add(credential.Username == LoginNames.Login(tenant.DbName, release)
                ? credential
                : throw new PostconditionException($"Secret {secret} is not of the login of {release}"));
        }
        return new TenantLogins(list, credentials);
    }
}

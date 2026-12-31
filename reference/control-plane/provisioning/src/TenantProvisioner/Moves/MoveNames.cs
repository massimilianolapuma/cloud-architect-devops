using System.Globalization;

namespace TenantProvisioner.Moves;

/// <summary>
/// The names of a move. An id has no two hyphens in a row, so what follows it starts with two
/// hyphens: <c>tenant-acme-move</c> can be another tenant, <c>tenant-acme--move-5</c> cannot.
/// </summary>
public static class MoveNames
{
    /// <summary>The tenant's own key, and the account of its Job.</summary>
    public static string Key(string id) => $"tenant-{Checked(id)}";

    /// <summary>The key pair of one arrival, by the generation that the tenant gets at the target.</summary>
    public static string Pair(string id, long generation) => string.Create(CultureInfo.InvariantCulture, $"{Key(id)}--move-{generation}");

    /// <summary>Where the password of the stop is, below the key-value mount.</summary>
    public static string PasswordEntry(string id) => $"moves/{Key(id)}";

    private static string Checked(string id) => TenantIds.IsValid(id) ? id : throw new ArgumentException($"invalid tenant id {id}", nameof(id));
}

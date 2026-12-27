namespace TenantManager.Api.Domain;

/// <summary>
/// Settings of the logins of the releases (ADR 0014), section <c>Logins</c>. Off by default. A tenant with a list can be closed only where the
/// product has an Application of its own, and where the tenant chart and the fence of this hub know the logins: nobody but the platform
/// team can say that. It is asked only when somebody wants a new list. A tenant that has one is closed, opened, moved out and purged as
/// any other, and a list that waits is settled, whatever this says.
/// </summary>
public sealed class LoginsOptions
{
    public bool Enabled { get; set; }

    /// <summary>With one Application for each tenant no login can be made: that is no setting to start with.</summary>
    public string? WhyNotStart(string? productsProject) => Enabled && string.IsNullOrEmpty(productsProject)
        ? "Logins:Enabled is true and Observer:ProductsProject is empty: with one Application for each tenant nobody can make the logins of the releases, nor close a tenant that has them. "
            + "Turn Logins:Enabled off, or change this hub over to two Applications first (reference/gitops/split)"
        : null;

    /// <summary>Why no list is taken; null where the setting is on.</summary>
    public string? WhyNoList => Enabled ? null
        : "this hub takes no logins of releases: the setting Logins:Enabled is off. The platform team turns it on once two Applications for each tenant, the tenant chart and the fence that know the logins are in place";
}

using TenantManager.Api.Registry;

namespace TenantManager.Api.Domain;

/// <summary>
/// Whether the product of a tenant has an Argo CD Application of its own (<c>Observer:ProductsProject</c>). Then an
/// opening takes two commits: the platform's part first, and the product once that is seen applied. With one
/// Application the waves of its sync keep that order, and no opening makes a product wait.
/// </summary>
public sealed record ProductLayout(bool Apart)
{
    /// <summary>
    /// With one Application nobody would let the product of such a row start: it was opened, or brought back, under the
    /// other setting. The phase of a tier change is another thing, and runs in both.
    /// </summary>
    public string? WhyNotStart(IReadOnlyList<Tenant> rows) =>
        Apart || rows.Where(r => r.ProductIsHeldBack && r.MovePhase is null).Select(r => r.Id).ToList() is not { Count: > 0 } waiting ? null
            : $"the product of {string.Join(", ", waiting)} waits to be opened, which only happens where it has an Application of its own, and Observer:ProductsProject is empty: "
                + "start the service with the project it had, and go on once no tenant file says productWaits";
}

/// <summary>The rules of a product that waits, and of the first phase of a tier change. The registries write the rows that they give.</summary>
public static partial class TenantRules
{
    /// <summary>
    /// The product of a tenant that is opened waits, whoever opens it: an onboarding, a resume, the acceptance of a move,
    /// a stop that is called off. A tier change that goes on has its own phase for that.
    /// </summary>
    public static Tenant WithProductBehind(Tenant? before, Tenant next, bool apart) =>
        apart && next is { State: TenantStates.Provisioning, MovePhase: null } && (before is null || before.State is TenantStates.Suspended or TenantStates.Deleted || TenantStates.IsOfMove(before.State))
            ? next with { ProductWaits = true }
            : next;

    /// <summary>The platform's part is applied: the product may start. The deadline begins again.</summary>
    public static Tenant ProductOpened(Tenant asRead, DateTimeOffset now) => asRead.ProductWaits
        ? asRead.MoveTo(TenantStates.Provisioning, null, now) with { ProductWaits = false }
        : throw new InvalidOperationException($"the product of {asRead.Id} does not wait");

    /// <summary>The door is shut and no product is behind it: only now the row gets the new tier and ring.</summary>
    public static Tenant CopyStarted(Tenant asRead, string tier, string ring, DateTimeOffset now) =>
        InClose(asRead).MoveTo(TenantStates.Migrating, MovePhases.Copy, now) with { Tier = tier, Ring = ring };

    /// <summary>Nothing was frozen and nothing copied; tier and ring never changed. The tenant opens as after any other opening.</summary>
    public static Tenant TierChangeCalledOff(Tenant asRead, DateTimeOffset now) =>
        InClose(asRead).MoveTo(TenantStates.Provisioning, null, now);

    /// <summary>No data is on its way yet, so the tenant can be closed like any other.</summary>
    private static bool IsInClose(Tenant tenant) => tenant is { State: TenantStates.Migrating, MovePhase: MovePhases.Close };

    private static Tenant InClose(Tenant tenant) => IsInClose(tenant) ? tenant
        : throw new InvalidOperationException($"{tenant.Id} is not in the first phase of a tier change: it is {tenant.State}, phase {tenant.MovePhase ?? "none"}");
}

namespace TenantManager.Api.Observer;

/// <summary>
/// The product a tenant has: the chart digest of its last sync that succeeded, read from the
/// Application. <paramref name="Placeholder"/>: the empty chart of a tenant without a release file, so
/// no product. <paramref name="Overdue"/>: a <c>ready</c> tenant that has had none for too long.
/// </summary>
public sealed record ProductView(string Chart, bool Placeholder, DateTimeOffset Since, bool Overdue);

/// <summary>
/// The products as the observer saw them in its last round, by tenant. In memory only: it is an
/// observation, not a fact of the registry, and one round after a start it is whole again.
/// </summary>
public sealed class ProductStatus
{
    private IReadOnlyDictionary<string, ProductView> _last = new Dictionary<string, ProductView>();

    public ProductView? Of(string tenantId) => Volatile.Read(ref _last).GetValueOrDefault(tenantId);

    public void Publish(IReadOnlyDictionary<string, ProductView> products) => Volatile.Write(ref _last, products);
}

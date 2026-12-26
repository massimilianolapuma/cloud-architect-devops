namespace TenantManager.Api.Observer;

/// <summary>
/// The product a tenant has: the chart digest, read from the Application that holds it (<see cref="ApplicationState.Product"/>). <paramref name="Placeholder"/>: the empty chart of a tenant without a release file, so
/// no product. <paramref name="Overdue"/>: a <c>ready</c> tenant that has had none for too long.
/// </summary>
public sealed record ProductView(string Chart, bool Placeholder, DateTimeOffset Since, bool Overdue);

/// <summary>
/// The products as the observer saw them in its last round, and the Pods that a purge waits for, by tenant. In memory
/// only: it is an observation, not a fact of the registry, and one round after a start it is whole again. Each is
/// published whole and never changed afterwards, so that a request sees one round and not two halves.
/// </summary>
public sealed class ProductStatus
{
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _pods = new Dictionary<string, IReadOnlyList<string>>();
    private IReadOnlyDictionary<string, ProductView> _last = new Dictionary<string, ProductView>();

    /// <summary>What the purge of the tenant waits for: the names of its Pods, or why nobody can tell; null when it waits for none.</summary>
    public IReadOnlyList<string>? PodsOf(string tenantId) => Volatile.Read(ref _pods).GetValueOrDefault(tenantId);

    public void PublishPods(IReadOnlyDictionary<string, IReadOnlyList<string>> pods) => Volatile.Write(ref _pods, pods);

    public ProductView? Of(string tenantId) => Volatile.Read(ref _last).GetValueOrDefault(tenantId);

    public void Publish(IReadOnlyDictionary<string, ProductView> products) => Volatile.Write(ref _last, products);
}

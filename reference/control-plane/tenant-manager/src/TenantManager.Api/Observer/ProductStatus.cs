namespace TenantManager.Api.Observer;

/// <summary>
/// The product a tenant has: the chart digest, read from the Application that holds it (<see cref="ApplicationState.Product"/>). <paramref name="Placeholder"/>: the empty chart of a tenant without a release file, so
/// no product. <paramref name="Overdue"/>: a <c>ready</c> tenant that has had none for too long.
/// </summary>
public sealed record ProductView(string Chart, bool Placeholder, DateTimeOffset Since, bool Overdue)
{
    /// <summary>The Application is in sync and healthy with the very chart that it is to have, nothing runs or failed, and Argo CD reports no error.</summary>
    public bool Applied { get; init; }
}

/// <summary>A move between hubs that is under way: since when, and whether it has passed the limit.</summary>
public sealed record MoveTime(DateTimeOffset Since, bool Late);

/// <summary>
/// The products as the observer saw them in its last round, the Pods that a purge waits for and the moves that are under way, by tenant. In memory
/// only: it is an observation, not a fact of the registry, and one round after a start it is whole again. Each is
/// published whole and never changed afterwards, so that a request sees one round and not two halves.
/// </summary>
public sealed class ProductStatus
{
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _pods = new Dictionary<string, IReadOnlyList<string>>();
    private IReadOnlyDictionary<string, MoveTime> _moves = new Dictionary<string, MoveTime>();
    private IReadOnlyDictionary<string, string> _loginsLate = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, ProductView> _last = new Dictionary<string, ProductView>();

    /// <summary>What the purge of the tenant waits for: the names of its Pods, or why nobody can tell; null when it waits for none.</summary>
    public IReadOnlyList<string>? PodsOf(string tenantId) => Volatile.Read(ref _pods).GetValueOrDefault(tenantId);

    public void PublishPods(IReadOnlyDictionary<string, IReadOnlyList<string>> pods) => Volatile.Write(ref _pods, pods);

    /// <summary>Since when the tenant moves, and whether that is too long; null when it is in no move.</summary>
    public MoveTime? MoveOf(string tenantId) => Volatile.Read(ref _moves).GetValueOrDefault(tenantId);

    public void PublishMoves(IReadOnlyDictionary<string, MoveTime> moves) => Volatile.Write(ref _moves, moves);

    /// <summary>Why the logins of the tenant wait for too long, or cannot be applied; null when they do not.</summary>
    public string? LoginsLateOf(string tenantId) => Volatile.Read(ref _loginsLate).GetValueOrDefault(tenantId);

    public void PublishLoginsLate(IReadOnlyDictionary<string, string> late) => Volatile.Write(ref _loginsLate, late);

    public ProductView? Of(string tenantId) => Volatile.Read(ref _last).GetValueOrDefault(tenantId);

    public void Publish(IReadOnlyDictionary<string, ProductView> products) => Volatile.Write(ref _last, products);
}

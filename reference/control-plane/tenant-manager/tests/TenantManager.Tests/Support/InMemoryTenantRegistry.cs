using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Support;

/// <summary>
/// A registry in memory for the HTTP contract tests. It applies the same
/// <see cref="TenantRules"/> as the PostgreSQL registry; it does not prove the
/// uniqueness constraint, which only the database tests do.
/// </summary>
public sealed class InMemoryTenantRegistry : ITenantRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Tenant> _tenants = new(StringComparer.Ordinal);
    private readonly List<RegistryEvent> _events = [];
    private readonly List<OutboxEntry> _outbox = [];

    public IReadOnlyList<OutboxEntry> Outbox
    {
        get { lock (_gate) { return _outbox.ToList(); } }
    }

    public IReadOnlyList<RegistryEvent> Events
    {
        get { lock (_gate) { return _events.ToList(); } }
    }

    public Task<RegistryResult> OnboardAsync(NewTenant tenant, Audit audit, CancellationToken ct)
    {
        lock (_gate)
        {
            var generation = 1;
            if (_tenants.TryGetValue(tenant.Id, out var existing))
            {
                if (existing.State != TenantStates.Deleted)
                {
                    return Task.FromResult(RegistryResult.Conflict("tenant id exists"));
                }
                generation = existing.Generation + 1;
            }
            var row = new Tenant(tenant.Id, tenant.DisplayName, tenant.Tier,
                TenantStates.Provisioning, generation, DateTimeOffset.UtcNow);
            _tenants[tenant.Id] = row;
            Record(row, EventKinds.Onboard, audit, OutboxKinds.Onboard);
            return Task.FromResult(RegistryResult.Accepted(row));
        }
    }

    public Task<Tenant?> GetAsync(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_tenants.GetValueOrDefault(id));
        }
    }

    public Task<IReadOnlyList<Tenant>> ListAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<Tenant> list = _tenants.Values.OrderBy(t => t.Id, StringComparer.Ordinal).ToList();
            return Task.FromResult(list);
        }
    }

    public Task<RegistryResult> ChangeTierAsync(string id, string tier, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.ChangeTier(t, tier), t => t with { Tier = tier });

    public Task<RegistryResult> RequestOffboardingAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.RequestOffboarding(
            t, TenantRules.OpenRequestSubject(History(t)), TenantRules.SuspendedByOperator(History(t))), t => t);

    public Task<RegistryResult> ApproveOffboardingAsync(string id, Audit audit, int graceDays, CancellationToken ct) =>
        Apply(id, audit,
            t => TenantRules.ApproveOffboarding(t, TenantRules.OpenRequestSubject(History(t)), audit.Subject, graceDays),
            t => t);

    public Task<RegistryResult> SuspendAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, TenantRules.Suspend, t => t);

    public Task<RegistryResult> ResumeAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.Resume(t, TenantRules.SuspendedByOperator(History(t))), t => t);

    /// <summary>Test seeding: puts a row as it would be after earlier lifecycle steps.</summary>
    public void Seed(Tenant tenant)
    {
        lock (_gate)
        {
            _tenants[tenant.Id] = tenant;
        }
    }

    private Task<RegistryResult> Apply(string id, Audit audit, Func<Tenant?, Decision> decide, Func<Tenant, Tenant> change)
    {
        lock (_gate)
        {
            var current = _tenants.GetValueOrDefault(id);
            var decision = decide(current);
            if (decision.Kind != ResultKind.Accepted)
            {
                return Task.FromResult(new RegistryResult(decision.Kind, current, decision.Reason));
            }
            var updated = change(current!) with
            {
                State = decision.NewState ?? current!.State,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            _tenants[id] = updated;
            Record(updated, decision.EventKind!, audit, decision.OutboxKind);
            return Task.FromResult(RegistryResult.Accepted(updated));
        }
    }

    private List<(string Kind, string Subject)> History(Tenant? t) =>
        t is null
            ? []
            : _events
                .Where(e => e.TenantId == t.Id && e.Generation == t.Generation)
                .Reverse()
                .Select(e => (e.Kind, e.Subject))
                .ToList();

    private void Record(Tenant t, string eventKind, Audit audit, string? outboxKind)
    {
        _events.Add(new RegistryEvent(t.Id, t.Generation, eventKind, audit.Subject, audit.RequestId));
        if (outboxKind is not null)
        {
            _outbox.Add(new OutboxEntry(t.Id, t.Generation, outboxKind));
        }
    }
}

public sealed record RegistryEvent(string TenantId, int Generation, string Kind, string Subject, string RequestId);

public sealed record OutboxEntry(string TenantId, int Generation, string Kind);

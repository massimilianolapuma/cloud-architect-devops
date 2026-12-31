using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Support;

/// <summary>
/// A registry in memory for the HTTP contract tests. It applies the same
/// <see cref="TenantRules"/> as the PostgreSQL registry; it does not prove the
/// uniqueness constraint, which only the database tests do.
/// </summary>
public sealed class InMemoryTenantRegistry : ITenantRegistry, ILifecycleStore, IRecoveryStore, IRepositoryHeads, IWriterLease, TenantManager.Api.Moves.IMovePapers
{
    private int _processedOutbox;

    /// <summary>The setting of the service: the product has an Application of its own.</summary>
    public bool ProductApart { get; set; }

    private readonly object _gate = new();
    private readonly Dictionary<string, Tenant> _tenants = new(StringComparer.Ordinal);
    private readonly List<TenantEvent> _events = [];
    private readonly List<OutboxEntry> _outbox = [];

    public IReadOnlyList<OutboxEntry> Outbox
    {
        get { lock (_gate) { return _outbox.ToList(); } }
    }

    public IReadOnlyList<TenantEvent> Events
    {
        get { lock (_gate) { return _events.ToList(); } }
    }

    public Task<RegistryResult> OnboardAsync(NewTenant tenant, Audit audit, CancellationToken ct)
    {
        lock (_gate)
        {
            var generation = 1;
            if (TenantRules.WhyNotInsert(_tenants.GetValueOrDefault(tenant.Id), tenant.IdListsSeen, _closing.Number) is { } why)
            {
                return Task.FromResult(RegistryResult.Conflict(why));
            }
            if (_tenants.TryGetValue(tenant.Id, out var existing))
            {
                if (existing.State != TenantStates.Deleted)
                {
                    return Task.FromResult(RegistryResult.Conflict("tenant id exists"));
                }
                generation = existing.Generation + 1;
            }
            var row = new Tenant(tenant.Id, tenant.DisplayName, tenant.Env, tenant.Tier, tenant.Cluster,
                TenantStates.Provisioning, generation, DateTimeOffset.UtcNow) { Class = tenant.Class, Ring = tenant.Ring, HubMove = HubMove.AfterOnboarding(existing?.HubMove) };
            row = TenantRules.WithProductBehind(existing, row, ProductApart);
            Put(row);
            Record(row, EventKinds.Onboard, audit, OutboxKinds.Onboard, null, tenant.EventDetail);
            return Task.FromResult(RegistryResult.Accepted(row));
        }
    }

    private OnboardingClosing _closing = new(0, null);

    public Task<OnboardingClosing> ClosingAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_closing);
        }
    }

    public Task<OnboardingClosing> CloseOnboardingAsync(int number, Func<IReadOnlyList<string>, string> paper, Audit audit, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closing.Number < number)
            {
                _closing = new OnboardingClosing(number, paper(_tenants.Keys.Order(StringComparer.Ordinal).ToList()));
                AddEventLocked("-", 0, EventKinds.OnboardingClosed, audit.Subject, null, new JsonObject { ["number"] = number });
            }
            return Task.FromResult(_closing);
        }
    }

    public Task<RegistryResult> MoveAsync(string id, Audit audit, Func<Tenant?, IReadOnlyList<(string Kind, string Subject)>, Decision> decide, CancellationToken ct) =>
        Apply(id, audit, t => decide(t, History(t)));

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

    public Task<RegistryResult> ChangeTierAsync(string id, string tier, string targetCluster, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.ChangeTier(t, tier, targetCluster));

    public Task<RegistryResult> ChangeRingAsync(string id, string ring, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.ChangeRing(t, ring));

    public Task<IReadOnlyList<TenantEvent>> EventsAsync(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<TenantEvent> list = _events.Where(e => e.TenantId == id).ToList();
            return Task.FromResult(list);
        }
    }

    public Task<RegistryResult> RequestOffboardingAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.RequestOffboarding(
            t, TenantRules.OpenRequestSubject(t, History(t)), TenantRules.SuspendedByOperator(History(t))));

    public Task<RegistryResult> ApproveOffboardingAsync(string id, Audit audit, int graceDays, CancellationToken ct) =>
        Apply(id, audit,
            t => TenantRules.ApproveOffboarding(t, TenantRules.OpenRequestSubject(t, History(t)), audit.Subject, graceDays, DateTimeOffset.UtcNow));

    public Task<RegistryResult> SuspendAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, TenantRules.Suspend);

    public Task<RegistryResult> ResumeAsync(string id, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.Resume(t, History(t), audit.Subject));

    public Task<RegistryResult> ConfirmPurgeAsync(string id, int generation, int graceDays, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.ConfirmPurge(t, generation, History(t), graceDays, DateTimeOffset.UtcNow));

    public Task<RegistryResult> RequestPurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.RequestPurgeWithdrawal(t, generation, History(t), audit.Subject));

    public Task<RegistryResult> RefusePurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.RefusePurgeWithdrawal(t, generation, History(t), audit.Subject));

    public Task<RegistryResult> ApprovePurgeWithdrawalAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.ApprovePurgeWithdrawal(t, generation, History(t), audit.Subject));

    /// <summary>Test seam: runs once between the observer's read and its next transition.</summary>
    public Func<Task>? BeforeNextTransition { get; set; }

    public Task<bool> TransitionAsync(Tenant from, string toState, string? toMovePhase, string eventKind, string? outboxKind,
        string? commitSha, JsonObject? detail, CancellationToken ct) =>
        ChangeAsync(from, t => t.MoveTo(toState, toMovePhase, DateTimeOffset.UtcNow), eventKind, outboxKind, commitSha, detail);

    public Task<bool> OpenProductAsync(Tenant asRead, JsonObject detail, CancellationToken ct) =>
        ChangeAsync(asRead, t => TenantRules.ProductOpened(t, DateTimeOffset.UtcNow), EventKinds.ProductOpened, OutboxKinds.OpenProduct, null, detail);

    public Task<bool> StartCopyAsync(Tenant asRead, string tier, string ring, JsonObject detail, CancellationToken ct) =>
        ChangeAsync(asRead, t => TenantRules.CopyStarted(t, tier, ring, DateTimeOffset.UtcNow), EventKinds.ChangeTier, OutboxKinds.ChangeTier, null, detail);

    public Task<bool> CallOffTierChangeAsync(Tenant asRead, string reason, CancellationToken ct) =>
        ChangeAsync(asRead, t => TenantRules.TierChangeCalledOff(t, DateTimeOffset.UtcNow), EventKinds.TierChangeCalledOff, OutboxKinds.OpenProduct, null, new JsonObject { ["reason"] = reason });

    public Task<bool> SettleLoginsAsync(Tenant asRead, JsonObject detail, CancellationToken ct)
    {
        var (eventKind, outboxKind) = TenantRules.OfSettling(asRead);
        return ChangeAsync(asRead, t => TenantRules.LoginsSettled(t) with { UpdatedAt = DateTimeOffset.UtcNow }, eventKind, outboxKind, null, detail);
    }

    private async Task<bool> ChangeAsync(Tenant from, Func<Tenant, Tenant> change, string eventKind, string? outboxKind, string? commitSha, JsonObject? detail)
    {
        if (BeforeNextTransition is { } first)
        {
            BeforeNextTransition = null;
            await first();
        }
        lock (_gate)
        {
            if (!_tenants.TryGetValue(from.Id, out var current) || current.Version != from.Version)
            {
                return false;
            }
            var updated = change(current);
            Put(updated);
            Record(updated, eventKind, new Audit("tenant-manager", "observer"), outboxKind, commitSha, detail);
            return true;
        }
    }

    public Task<bool> SuspensionAppliedAsync(Tenant asRead, JsonObject detail, CancellationToken ct) =>
        Observe(asRead, t => t with { SuspensionAppliedAt = DateTimeOffset.UtcNow, HeldSince = null, HeldReason = null }, EventKinds.SuspensionApplied, detail);

    public Task<bool> HoldAsync(Tenant asRead, string? reason, CancellationToken ct) => reason is null
        ? Observe(asRead, t => t with { HeldSince = null, HeldReason = null, UpdatedAt = DateTimeOffset.UtcNow }, EventKinds.HoldEnded, null)
        : Observe(asRead, t => t with { HeldSince = DateTimeOffset.UtcNow, HeldReason = reason }, EventKinds.Held, null);

    private Task<bool> Observe(Tenant asRead, Func<Tenant, Tenant> change, string kind, JsonObject? detail)
    {
        lock (_gate)
        {
            if (_tenants.GetValueOrDefault(asRead.Id) is not { } current || current.Version != asRead.Version)
            {
                return Task.FromResult(false);
            }
            Put(change(current));
            AddEventLocked(asRead.Id, asRead.Generation, kind, "tenant-manager", null, detail);
            return Task.FromResult(true);
        }
    }

    public Task<long> RecordEventAsync(string tenantId, int generation, string kind, string? commitSha, JsonObject? detail, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(AddEventLocked(tenantId, generation, kind, "tenant-manager", commitSha, detail));
        }
    }

    public Task<IReadOnlySet<string>> TenantsWithPendingOutboxAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlySet<string> set = _outbox.Where((_, i) => i >= _processedOutbox && !_closedOutbox.Contains(i)).Select(e => e.TenantId).ToHashSet(StringComparer.Ordinal);
            return Task.FromResult(set);
        }
    }

    public Task<RegistryResult> RecordDataRestoreAsync(string id, int generation, Audit audit, CancellationToken ct) =>
        Apply(id, audit, t => TenantRules.RecordDataRestore(t, generation));

    public Task<IReadOnlyList<RegistryResult>> RecordDataRestoresAsync(IReadOnlyList<(string Id, int Generation)> tenants, Audit audit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RegistryResult> refusals = tenants.Select(t => (Row: _tenants.GetValueOrDefault(t.Id), t.Generation))
                .Select(t => (t.Row, Decision: TenantRules.RecordDataRestore(t.Row, t.Generation)))
                .Select(t => new RegistryResult(t.Decision.Kind, t.Row, t.Decision.Reason)).ToList();
            return refusals.Any(r => r.Kind != ResultKind.Accepted)
                ? Task.FromResult(refusals)
                : Task.FromResult<IReadOnlyList<RegistryResult>>(tenants.Select(t => RecordDataRestoreAsync(t.Id, t.Generation, audit, ct).Result).ToList());
        }
    }

    /// <summary>The version is looked at, as in PostgreSQL; the lock that holds it there is proved by the database tests.</summary>
    public async Task<bool> WhileUnchangedAsync(Tenant asRead, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        if ((await GetAsync(asRead.Id, ct))?.Version != asRead.Version)
        {
            return false;
        }
        await action(ct);
        return true;
    }

    private readonly HashSet<long> _closedOutbox = [];

    public Task<IReadOnlyList<RegistryRow>> SnapshotAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RegistryRow> rows = _tenants.Values.OrderBy(t => t.Id, StringComparer.Ordinal).Select(ReadRow).ToList();
            return Task.FromResult(rows);
        }
    }

    private RegistryRow ReadRow(Tenant t) => new(t, TenantRules.OriginOf(t, History(t)), Waiting(t.Id),
        _events.LastOrDefault(e => e.TenantId == t.Id)?.Id ?? 0,
        _events.Where(e => e.TenantId == t.Id && e.Detail?["oldKeysOfGeneration"] is not null)
            .Select(e => (e.Detail!["incident"]!.GetValue<string>(), e.Detail["oldKeysOfGeneration"]!.GetValue<int>())).ToList())
    {
        Data = DataRecord.Of(_events.Where(e => e.TenantId == t.Id && e.Generation == t.Generation)
            .Select(e => (e.Kind, e.Detail?["incident"]?.GetValue<string>(), e.Detail?["data"] is not null, e.At))) with { RestoredBy = TenantRules.RestoredBy(History(t)) },
    };

    private List<long> Waiting(string id) => Enumerable.Range(0, _outbox.Count)
        .Where(i => i >= _processedOutbox && !_closedOutbox.Contains(i) && _outbox[i].TenantId == id).Select(i => (long)i).ToList();

    public Task<bool> WriteAsync(RegistryRow? asRead, RowChange change, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = _tenants.TryGetValue(change.Wanted.Id, out var row) ? ReadRow(row) : null;
            if (now?.Fingerprint != asRead?.Fingerprint)
            {
                return Task.FromResult(false);
            }
            _closedOutbox.UnionWith(Waiting(change.Wanted.Id));
            Put(change.Wanted with { UpdatedAt = DateTimeOffset.UtcNow });
            AddEventLocked(change.Wanted.Id, change.Wanted.Generation, change.EventKind, "tenant-manager", null, change.Detail);
            return Task.FromResult(true);
        }
    }

    /// <summary>The one row of the table <c>repository_head</c>.</summary>
    public RecordedHead? Recorded { get; set; }

    private (string Head, string By)? _asked;

    public Task<string?> WhyNotAsync(string? head, CancellationToken ct) => Task.FromResult(RecordedHead.WhyNot(Recorded, Events.Any(e => e.CommitSha is not null), head));

    public async Task<bool> AboutToPushAsync(string? head, string commit, CancellationToken ct)
    {
        if (await WhyNotAsync(head, ct) is not null)
        {
            return false;
        }
        _asked = null;
        Recorded = new RecordedHead(head, Recorded is { } row && row.Last == head ? [.. row.Pending, commit] : [commit]);
        return true;
    }

    public Task<bool> ConfirmAsync(string head, Audit audit, CancellationToken ct)
    {
        var confirmed = _asked is { } asked && asked.Head == head && asked.By != audit.Subject;
        _asked = confirmed ? null : (head, audit.Subject);
        Recorded = confirmed ? new RecordedHead(head, []) : Recorded;
        AddEvent("-", 0, confirmed ? EventKinds.HeadConfirmed : EventKinds.HeadConfirmationAsked, audit.Subject, head);
        return Task.FromResult(confirmed);
    }

    public string? RecordStoreHead { get; set; }

    public Dictionary<string, string> Papers { get; } = [];

    public Task KeepAsync(string name, string file, CancellationToken ct)
    {
        Papers.TryAdd(name, file);
        return Task.CompletedTask;
    }

    public Task<IReadOnlySet<string>> ClosedIdsAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(Events.Where(e => e.Kind == EventKinds.IdClosed).Select(e => e.TenantId).ToHashSet());

    public Task CloseIdAsync(string id, Audit audit, CancellationToken ct)
    {
        AddEvent(id, 0, EventKinds.IdClosed, audit.Subject);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> PapersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(Papers);

    public Task<string?> RecordStoreHeadAsync(CancellationToken ct) => Task.FromResult(RecordStoreHead);

    public Task AcceptRecordStoreHeadAsync(string? head, CancellationToken ct)
    {
        RecordStoreHead = head;
        return Task.CompletedTask;
    }

    public Task AcceptHeadAsync(string? head, CancellationToken ct)
    {
        Recorded = new RecordedHead(head, []);
        return Task.CompletedTask;
    }

    /// <summary>An instance in normal mode runs on this registry.</summary>
    public bool NormalInstanceRuns { get; set; }

    public bool CommandRuns { get; private set; }

    public Task<bool> HeldAsync(CancellationToken ct) => Task.FromResult(!CommandRuns);

    public Task<IAsyncDisposable?> WithoutWritersAsync(CancellationToken ct)
    {
        if (NormalInstanceRuns)
        {
            return Task.FromResult<IAsyncDisposable?>(null);
        }
        CommandRuns = true;
        return Task.FromResult<IAsyncDisposable?>(new Release(() => CommandRuns = false));
    }

    private sealed class Release(Action done) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            done();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Test seeding: every outbox entry so far counts as committed.</summary>
    public void CompleteOutbox()
    {
        lock (_gate)
        {
            _processedOutbox = _outbox.Count;
        }
    }

    /// <summary>Test seeding: an event as an earlier request or round would have written it.</summary>
    public long AddEvent(string tenantId, int generation, string kind, string subject, string? commitSha = null, JsonObject? detail = null)
    {
        lock (_gate)
        {
            return AddEventLocked(tenantId, generation, kind, subject, commitSha, detail);
        }
    }

    private long AddEventLocked(string tenantId, int generation, string kind, string subject, string? commitSha, JsonObject? detail)
    {
        var id = _events.Count + 1;
        _events.Add(new TenantEvent(id, tenantId, generation, kind, subject, "seed", DateTimeOffset.UtcNow, commitSha, "accepted", detail));
        return id;
    }

    /// <summary>Test seeding: puts a row as it would be after earlier lifecycle steps.</summary>
    public void Seed(Tenant tenant)
    {
        lock (_gate)
        {
            Put(tenant);
        }
    }

    /// <summary>What a backup of now brings back: rows, events and the head it recorded; every outbox entry was done.</summary>
    public InMemoryTenantRegistry Copy()
    {
        var copy = new InMemoryTenantRegistry();
        lock (_gate)
        {
            foreach (var (id, row) in _tenants)
            {
                copy._tenants[id] = row;
            }
            copy._events.AddRange(_events);
            copy.Recorded = Recorded;
            copy._closing = _closing;
        }
        return copy;
    }

    /// <summary>Test seeding: the tenant and its events, as in a registry restored from before it existed.</summary>
    public void Forget(string id)
    {
        lock (_gate)
        {
            _tenants.Remove(id);
        }
    }

    /// <summary>Every write of a row goes through here and raises its version, as the trigger does in PostgreSQL.</summary>
    private void Put(Tenant row) =>
        _tenants[row.Id] = _tenants.TryGetValue(row.Id, out var before) ? row with { Version = before.Version + 1 } : row with { Version = 1 };

    private Task<RegistryResult> Apply(string id, Audit audit, Func<Tenant?, Decision> decide)
    {
        lock (_gate)
        {
            var current = _tenants.GetValueOrDefault(id);
            var decision = decide(current);
            if (!decision.Writes)
            {
                return Task.FromResult(new RegistryResult(decision.Kind, current, decision.Reason));
            }
            var updated = decision.NewRow ?? TenantRules.Apply(current!, decision, DateTimeOffset.UtcNow, ProductApart);
            if (HubMove.WouldDrop(current?.HubMove, updated.HubMove) is { } lost)
            {
                return Task.FromResult(RegistryResult.Conflict(lost));
            }
            Put(updated);
            Record(updated, decision.EventKind!, audit, decision.OutboxKind, null, decision.Detail);
            return Task.FromResult(new RegistryResult(decision.Kind, updated, decision.Reason));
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

    private void Record(Tenant t, string eventKind, Audit audit, string? outboxKind, string? commitSha = null, JsonObject? detail = null)
    {
        _events.Add(new TenantEvent(_events.Count + 1, t.Id, t.Generation, eventKind, audit.Subject, audit.RequestId,
            DateTimeOffset.UtcNow, commitSha, "accepted", detail));
        if (outboxKind is not null)
        {
            _outbox.Add(new OutboxEntry(t.Id, t.Generation, outboxKind));
        }
    }
}

public sealed record OutboxEntry(string TenantId, int Generation, string Kind);

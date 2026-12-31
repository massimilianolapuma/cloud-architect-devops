using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Api.GitOps;

/// <summary>Settings of the reconciler, section <c>Reconciler</c>.</summary>
public sealed class ReconcilerOptions
{
    /// <summary>Design D3 proposes 30 s; the proof sets 150 s (see the control-plane README).</summary>
    public int PeriodSeconds { get; set; } = 30;

    /// <summary>Rounds in a row that must see the same difference before a file is written back.</summary>
    public int Confirmations { get; set; } = 2;
}

/// <summary>
/// The reconciler of design D3. It compares the registry with the head of the tenants
/// repository and repairs in one direction only, by adding: a live tenant (any state but
/// <c>deleted</c> and <c>deleting</c>) whose file is missing or differs gets its file written
/// back, once the same difference was seen in <see cref="ReconcilerOptions.Confirmations"/>
/// rounds in a row, so that a write in flight is not mistaken for a loss. A tenant with an
/// outbox entry not yet processed is left to the worker. A file without a live registry
/// row is reported for a person to decide; the reconciler never removes a file and never
/// purges, so an empty or restored registry offboards no one. On a head that the service
/// did not sign, or that the registry did not record (<see cref="IRepositoryHeads"/>),
/// it writes nothing and reports why.
/// </summary>
public sealed partial class TenantReconciler(
    ITenantRegistry registry,
    ILifecycleStore store,
    ITenantRepository repository,
    IGitOpsWriter writer,
    ReconcilerOptions options,
    ReconciliationStatus status,
    ILogger<TenantReconciler> logger,
    IRepositoryHeads? heads = null)
{
    private Dictionary<string, (string? Actual, int Rounds)> _seen = new(StringComparer.Ordinal);

    public async Task<ReconciliationReport> ReconcileOnceAsync(CancellationToken ct)
    {
        var head = await repository.ReadHeadAsync(ct);
        var rows = await registry.ListAsync(ct);
        var pending = await store.TenantsWithPendingOutboxAsync(ct);

        var live = rows.Where(r => r.State != TenantStates.Deleted).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var orphans = head.Files.Keys
            .Where(p => IdOf(p) is not { } id || !live.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToList();

        var differing = new List<Tenant>();
        foreach (var row in rows.Where(r => Restorable(r) && !pending.Contains(r.Id)))
        {
            var actual = head.Files.GetValueOrDefault(PathOf(row.Id));
            if (actual != GitCliWriter.Render(OutboxProcessor.SpecOf(row)))
            {
                differing.Add(row);
            }
        }

        var seen = new Dictionary<string, (string? Actual, int Rounds)>(StringComparer.Ordinal);
        var due = new List<Tenant>();
        foreach (var row in differing)
        {
            var actual = head.Files.GetValueOrDefault(PathOf(row.Id));
            var rounds = _seen.TryGetValue(row.Id, out var before) && before.Actual == actual ? before.Rounds + 1 : 1;
            seen[row.Id] = (actual, rounds);
            if (rounds >= options.Confirmations)
            {
                due.Add(row);
            }
        }
        _seen = seen;

        var restored = new List<RestoredFile>();
        string? blocked = null;
        if (!head.SignedByService)
        {
            blocked = $"head {head.Sha} is not signed by the service key: nothing written";
        }
        else if (heads is not null && await heads.WhyNotAsync(head.Sha, ct) is { } why)
        {
            blocked = why;
        }
        else
        {
            foreach (var row in due)
            {
                if (heads is not null && await heads.WhyNotAsync(head.Sha, row.Id, ct) is { } doubt)
                {
                    logger.LogWarning("reconciler: the file of {Tenant} stays as it is: {Reason}", row.Id, doubt);
                }
                else if (await RestoreAsync(row, head, ct) is { } file)
                {
                    restored.Add(file);
                    _seen.Remove(row.Id);
                }
            }
        }

        var report = new ReconciliationReport(DateTimeOffset.UtcNow, head.Sha, head.SignedByService, orphans,
            differing.Select(r => r.Id).ToList(), restored, blocked);
        status.Publish(report);
        if (orphans.Count > 0)
        {
            logger.LogWarning("reconciler: files without a registry row, reported and kept: {Files}", string.Join(", ", orphans));
        }
        if (blocked is not null)
        {
            logger.LogWarning("reconciler: {Blocked}; differing: {Differing}", blocked, string.Join(", ", report.Differing));
        }
        return report;
    }

    private async Task<RestoredFile?> RestoreAsync(Tenant seen, RepositoryHead head, CancellationToken ct)
    {
        // The row and the outbox again, just before writing: a request may have changed them.
        var row = await registry.GetAsync(seen.Id, ct);
        if (row is null || row.State != seen.State || row.Generation != seen.Generation || row.MovePhase != seen.MovePhase
            || row.Tier != seen.Tier || row.Ring != seen.Ring || row.HubMove != seen.HubMove || row.ProductWaits != seen.ProductWaits || row.Logins != seen.Logins || row.LoginsLeave != seen.LoginsLeave || row.LoginsRequest != seen.LoginsRequest || (await store.TenantsWithPendingOutboxAsync(ct)).Contains(row.Id))
        {
            return null;
        }
        var reason = head.Files.ContainsKey(PathOf(row.Id)) ? "differs" : "missing";
        string? sha;
        try
        {
            sha = await writer.RestoreTenantAsync(OutboxProcessor.SpecOf(row), ct, (push, c) => registry.WhileUnchangedAsync(row, push, c));
        }
        catch (RowChangedException)
        {
            return null; // a request came first: its outbox entry writes the file
        }
        if (sha is null)
        {
            return null;
        }
        var detail = new JsonObject { ["reason"] = reason, ["head"] = head.Sha, ["stateBefore"] = row.State };
        // A tenant counted as applied must be seen applied again from the restored file.
        if (row.State is TenantStates.Ready or TenantStates.Failed)
        {
            await store.TransitionAsync(row, TenantStates.Provisioning, row.MovePhase, EventKinds.Restored, null, sha, detail, ct);
        }
        else
        {
            await store.RecordEventAsync(row.Id, row.Generation, EventKinds.Restored, sha, detail, ct);
        }
        logger.LogWarning("reconciler: tenants/{Tenant}.yaml {Reason}: restored in {Sha}", row.Id, reason, sha);
        return new RestoredFile(row.Id, sha, reason);
    }

    /// <summary>The states of a move between hubs too: a file that says `active` again would open a tenant that has left.</summary>
    private static bool Restorable(Tenant row) => row.State is TenantStates.Provisioning or TenantStates.Ready
        or TenantStates.Migrating or TenantStates.Suspended or TenantStates.Failed
        || TenantStates.IsOfMove(row.State);

    private static string PathOf(string id) => $"tenants/{id}.yaml";

    private static string? IdOf(string path) => FilePattern().Match(path) is { Success: true } m && TenantIds.IsValid(m.Groups[1].Value)
        ? m.Groups[1].Value
        : null;

    [GeneratedRegex("^tenants/([^/]+)\\.yaml\\z", RegexOptions.CultureInvariant)]
    private static partial Regex FilePattern();
}

/// <summary>Runs the reconciler every <c>Reconciler:PeriodSeconds</c>.</summary>
public sealed class ReconcilerWorker(TenantReconciler reconciler, ReconcilerOptions options, ILogger<ReconcilerWorker> logger, IWriterLease lease) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.PeriodSeconds));
        do
        {
            try
            {
                if (!await lease.HeldAsync(stoppingToken))
                {
                    logger.LogWarning("reconciler: a recovery command holds the registry: nothing is done this round");
                    continue;
                }
                await reconciler.ReconcileOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "reconciler: round failed, retrying next round");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

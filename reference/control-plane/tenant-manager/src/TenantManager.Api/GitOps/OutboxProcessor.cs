using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Api.GitOps;

public sealed record OutboxItem(long Id, string TenantId, int Generation, string Kind);

/// <summary>The outbox as the worker sees it.</summary>
public interface IOutboxStore
{
    /// <summary>Entries not yet completed, oldest first.</summary>
    Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct);

    /// <summary>Marks the entry processed and appends the commit SHA to the tenant's events, in one transaction; null: no file was to be written.</summary>
    Task CompleteAsync(OutboxItem item, string? commitSha, CancellationToken ct);
}

/// <summary>
/// Turns outbox entries into commits, oldest first. The file is built from the
/// tenant's current row, so an entry redone after a crash between push and
/// completion finds the same file on the head and writes no second commit. An
/// entry that fails stays pending and stops the batch, keeping the order. The push
/// is bound to the row that was read: if the row changed, it is read again and the
/// file is made again, so that an older opening never overtakes a closing.
/// </summary>
public sealed class OutboxProcessor(
    ITenantRegistry registry, IOutboxStore outbox, IGitOpsWriter writer)
{
    /// <summary>After these the entry waits for the next round.</summary>
    private const int MaxReadings = 3;

    public async Task<int> ProcessPendingAsync(CancellationToken ct, int max = 50)
    {
        var done = 0;
        foreach (var item in await outbox.PendingAsync(max, ct))
        {
            await outbox.CompleteAsync(item, await WriteAsync(item, ct), ct);
            done++;
        }
        return done;
    }

    private async Task<string?> WriteAsync(OutboxItem item, CancellationToken ct)
    {
        for (var reading = 1; ; reading++)
        {
            var tenant = await registry.GetAsync(item.TenantId, ct)
                ?? throw new InvalidOperationException($"outbox entry {item.Id}: tenant {item.TenantId} not in the registry");
            if (tenant.State == TenantStates.Deleted)
            {
                return null; // its file is gone, and an entry that is left of it brings none back
            }
            try
            {
                return await writer.WriteTenantAsync(SpecOf(tenant), ct, (push, c) => registry.WhileUnchangedAsync(tenant, push, c));
            }
            catch (RowChangedException) when (reading < MaxReadings)
            {
                // Read again, and decide again.
            }
        }
    }

    /// <summary>The tenant file as a function of the registry row and of nothing else (ADR 0006). A deleted tenant has none.</summary>
    public static TenantSpec SpecOf(Tenant tenant)
    {
        if (TenantStates.IsOfMove(tenant.State))
        {
            // Closed in every one of them, also for a chart that would not know the word.
            var move = tenant.HubMove ?? throw new ArgumentException($"the row of {tenant.Id} says nothing of its move", nameof(tenant));
            var arriving = tenant.State == TenantStates.Arriving;
            return new TenantSpec(tenant.Id, tenant.Env, tenant.Generation, tenant.Tier, tenant.Class, tenant.Cluster, tenant.Ring, Lifecycle.Suspended, TenantRules.FileWord(tenant),
                Stop: tenant.State is TenantStates.Departing or TenantStates.Departed ? move.Stop : null,
                Chart: arriving ? move.Build : null,
                Files: arriving && move.Left is { } left ? new SourceFiles(left, move.Copied, move.CopiedStop, move.RehearsalCopied, move.RehearsalRun) : null);
        }
        var lifecycle = tenant.State switch
        {
            TenantStates.Suspended => Lifecycle.Suspended,
            TenantStates.Deleting => Lifecycle.Purge,
            TenantStates.Provisioning or TenantStates.Ready or TenantStates.Migrating or TenantStates.Failed => Lifecycle.Active,
            _ => throw new ArgumentException($"a tenant in state {tenant.State} has no file", nameof(tenant)),
        };
        // During a tier change the row already holds the target tier, and the phase says
        // which commit of the move the file is (design D10). Only standard to premium is built.
        var tierMove = tenant.MovePhase switch
        {
            MovePhases.Copy => "standard-to-premium",
            MovePhases.Retire => "standard-to-premium-retire",
            _ => null,
        };
        return new TenantSpec(tenant.Id, tenant.Env, tenant.Generation, tenant.Tier, tenant.Class, tenant.Cluster, tenant.Ring, lifecycle, tierMove,
            RehearsalRun: lifecycle != Lifecycle.Purge && tierMove is null && tenant is { PurgeAfter: null, HeldPurge: null, HubMove: { Rehearsing: true } rehearsed } ? rehearsed.Rehearsal : null);
    }
}

/// <summary>Runs the processor every few seconds; a failure is logged and the entry retried on the next round.</summary>
public sealed class OutboxWorker(OutboxProcessor processor, ILogger<OutboxWorker> logger, IConfiguration config, IWriterLease lease) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var period = TimeSpan.FromSeconds(config.GetValue("GitOps:PollSeconds", 5));
        using var timer = new PeriodicTimer(period);
        do
        {
            try
            {
                if (!await lease.HeldAsync(stoppingToken))
                {
                    logger.LogWarning("outbox: a recovery command holds the registry: nothing is done this round");
                    continue;
                }
                var n = await processor.ProcessPendingAsync(stoppingToken);
                if (n > 0)
                {
                    logger.LogInformation("outbox: {Count} entries committed", n);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "outbox: processing stopped, retrying next round");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

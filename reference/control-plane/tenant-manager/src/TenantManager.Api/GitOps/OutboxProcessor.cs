using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Api.GitOps;

public sealed record OutboxItem(long Id, string TenantId, int Generation, string Kind);

/// <summary>The outbox as the worker sees it.</summary>
public interface IOutboxStore
{
    /// <summary>Entries not yet completed, oldest first.</summary>
    Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct);

    /// <summary>Marks the entry processed and appends the commit SHA to the tenant's events, in one transaction.</summary>
    Task CompleteAsync(OutboxItem item, string commitSha, CancellationToken ct);
}

/// <summary>
/// Turns outbox entries into commits, oldest first. The file is built from the
/// tenant's current row, so an entry redone after a crash between push and
/// completion finds the same file on the head and writes no second commit. An
/// entry that fails stays pending and stops the batch, keeping the order.
/// </summary>
public sealed class OutboxProcessor(
    ITenantRegistry registry, IOutboxStore outbox, IGitOpsWriter writer, PlacementOptions placement)
{
    public async Task<int> ProcessPendingAsync(CancellationToken ct, int max = 50)
    {
        var done = 0;
        foreach (var item in await outbox.PendingAsync(max, ct))
        {
            var tenant = await registry.GetAsync(item.TenantId, ct)
                ?? throw new InvalidOperationException($"outbox entry {item.Id}: tenant {item.TenantId} not in the registry");
            var sha = await writer.WriteTenantAsync(SpecOf(tenant, placement), ct);
            await outbox.CompleteAsync(item, sha, ct);
            done++;
        }
        return done;
    }

    /// <summary>The tenant file as a function of the registry row (ADR 0006).</summary>
    public static TenantSpec SpecOf(Tenant tenant, PlacementOptions placement)
    {
        var lifecycle = tenant.State switch
        {
            TenantStates.Suspended => Lifecycle.Suspended,
            TenantStates.Deleting => Lifecycle.Purge,
            _ => Lifecycle.Active,
        };
        // During a tier change the row already holds the target tier, and the phase says
        // which commit of the move the file is (design D10). Only standard to premium is built.
        var move = tenant.MovePhase switch
        {
            MovePhases.Copy => "standard-to-premium",
            MovePhases.Retire => "standard-to-premium-retire",
            _ => null,
        };
        var cluster = tenant.Tier == Tiers.Premium
            ? placement.PremiumCluster.Replace("{id}", tenant.Id, StringComparison.Ordinal)
            : placement.StandardCluster;
        // The API does not take a class yet: every tenant is a customer until
        // internal units are onboarded through it.
        return new TenantSpec(tenant.Id, tenant.Generation, tenant.Tier, "customer", cluster, lifecycle, move);
    }
}

/// <summary>Runs the processor every few seconds; a failure is logged and the entry retried on the next round.</summary>
public sealed class OutboxWorker(OutboxProcessor processor, ILogger<OutboxWorker> logger, IConfiguration config) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var period = TimeSpan.FromSeconds(config.GetValue("GitOps:PollSeconds", 5));
        using var timer = new PeriodicTimer(period);
        do
        {
            try
            {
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

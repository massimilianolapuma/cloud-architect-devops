using TenantManager.Api.Domain;
using TenantManager.Api.Registry;

namespace TenantManager.Api.GitOps;

public sealed record OutboxItem(long Id, string TenantId, int Generation, string Kind);

/// <summary>The outbox as the worker sees it.</summary>
public interface IOutboxStore
{
    /// <summary>Entries not yet completed, oldest first, that come after this one.</summary>
    Task<IReadOnlyList<OutboxItem>> PendingAsync(int max, CancellationToken ct, long after = 0);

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
        UnknownHeadException? stopped = null;
        var waits = new HashSet<string>(StringComparer.Ordinal);
        // To the last one, page by page: however many wait, none of them keeps an order that closes from being read.
        for (var page = await outbox.PendingAsync(max, ct); page.Count > 0; page = page.Count < max ? [] : await outbox.PendingAsync(max, ct, page[^1].Id))
        {
            foreach (var item in page.Where(i => !waits.Contains(i.TenantId)))
            {
                try
                {
                    await outbox.CompleteAsync(item, await WriteAsync(item, ct), ct);
                    done++;
                }
                catch (UnknownHeadException e)
                {
                    // It waits, and with it every other one of this tenant: they all write the same file, of the same row.
                    waits.Add(item.TenantId);
                    stopped ??= e;
                }
            }
        }
        return stopped is null ? done : throw stopped;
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
        var spec = WithoutLogins(tenant);
        var (logins, leave, request) = TenantRules.LoginsInFile(tenant);
        return spec with { Logins = logins, LoginsLeave = leave is { Count: > 0 } ? leave : null, LoginsRequest = request };
    }

    private static TenantSpec WithoutLogins(Tenant tenant)
    {
        if (TenantStates.IsOfMove(tenant.State))
        {
            var move = tenant.HubMove ?? throw new ArgumentException($"the row of {tenant.Id} says nothing of its move", nameof(tenant));
            // Every one of these words closes the tenant by itself. `suspended` besides says that it is to stay closed.
            var closed = move.Mark != ClosedMarks.None || TenantRules.FileWord(tenant) is TenantStates.Departed or TenantStates.Refused;
            return new TenantSpec(tenant.Id, tenant.Env, tenant.Generation, tenant.Tier, tenant.Class, tenant.Cluster, tenant.Ring,
                closed ? Lifecycle.Suspended : Lifecycle.Active, TenantRules.FileWord(tenant), OfHubs(tenant, move));
        }
        var lifecycle = tenant.State switch
        {
            TenantStates.Suspended => Lifecycle.Suspended,
            TenantStates.Deleting => Lifecycle.Purge,
            TenantStates.Provisioning or TenantStates.Ready or TenantStates.Migrating or TenantStates.Failed => Lifecycle.Active,
            _ => throw new ArgumentException($"a tenant in state {tenant.State} has no file", nameof(tenant)),
        };
        // During a tier change the phase says which commit of the move the file is (design D10); from the copy on the
        // row holds the target tier. The first phase has no word: only the product waits. Only standard to premium is built.
        var tierMove = tenant.MovePhase switch
        {
            MovePhases.Copy => "standard-to-premium",
            MovePhases.Retire => "standard-to-premium-retire",
            _ => null,
        };
        return new TenantSpec(tenant.Id, tenant.Env, tenant.Generation, tenant.Tier, tenant.Class, tenant.Cluster, tenant.Ring, lifecycle,
            // The ordinary purge of a tenant that is at the other hub: the file goes on saying so.
            tierMove ?? (lifecycle == Lifecycle.Purge && tenant.HubMove is { HasDeparted: true } ? TenantStates.Departed : null),
            tenant.HubMove is { } rest ? OfHubs(tenant, rest) : null)
        {
            ProductWaits = tenant.ProductIsHeldBack,
        };
    }

    private static HubFields? OfHubs(Tenant tenant, HubMove move)
    {
        // Only a tenant that works is rehearsed at the source; an order has ended it in the same decision.
        var rehearsing = move.Rehearsing && tenant is { State: TenantStates.Ready, MovePhase: null };
        var word = TenantStates.IsOfMove(tenant.State) ? TenantRules.FileWord(tenant) : null;
        var arriving = word == TenantStates.Arriving;
        // The files with which this generation came stay, like the build: the acceptance names them, and it may run late.
        var named = word is null or TenantStates.Arriving or TenantStates.Departing or TenantStates.Departed;
        static string Hex(string hash) => hash["sha256:".Length..];
        var fields = new HubFields(
            Stop: move.Stop > 0 ? move.Stop : null,
            Arrival: (word == TenantStates.Departing || rehearsing) && move is { ArrivalGeneration: { } generation, ArrivalKey: { } key } ? new ArrivalKey(generation, key) : null,
            ArrivalChart: word == TenantRules.Prepared ? null : move.Build,
            Copied: named && move is { Copied: { } copied, Left: { } left, CopiedStop: { } stop } ? new SourceFiles(Hex(copied), left, stop) : null,
            Rehearsal: arriving && move is { RehearsalCopied: { } rehearsed, Left: { } from, RehearsalRun: { } run } ? new SourceFiles(Hex(rehearsed), from, run)
                : rehearsing ? new SourceFiles(null, null, move.Rehearsal) : null,
            EncryptedColumns: (word is TenantStates.Departing or TenantStates.Arriving || rehearsing) && move.EncryptedColumns is { Length: > 0 } columns ? columns : null);
        fields = fields with { OldCopy = move.OldCopy && word is (TenantRules.Prepared or TenantStates.Refused), Accepting = move.Accepting && word is null && fields.Copied is not null && tenant.State != TenantStates.Deleting };
        if (fields.OldCopy)
        {
            // The last stop here: its entry in OpenBao goes with the copy. A refused arrival that never was here before has none;
            // then it is the stop whose files came, if any did.
            fields = fields with { Stop = move.Before?.Stop ?? (move.Build is not null && word == TenantStates.Refused ? move.CopiedStop : null) };
        }
        return fields == new HubFields() ? null : fields;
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

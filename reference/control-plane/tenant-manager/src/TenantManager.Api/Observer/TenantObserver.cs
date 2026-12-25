using System.Globalization;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Observer;

public enum ObservationKind
{
    Pending,
    Applied,
    Failed,
}

public sealed record Observation(ObservationKind Kind, string Reason)
{
    public static Observation Pending(string reason) => new(ObservationKind.Pending, reason);
}

/// <summary>
/// When the tenant's desired state counts as applied (design D7), as a pure function of
/// what the cluster shows. <b>Applied</b>: the Application is synced and healthy, and no operation
/// is asked for, runs or has failed; and the provisioning Job rendered from the current tenant file
/// (labels: generation, tier, lifecycle, move; one Job per state) completed after the
/// Application was created.
/// The Job exits 0 only when every postcondition it checks holds, so its completion is the
/// verification result, read by the service without the Job holding a registry credential.
/// While the tenant is suspended no Job is rendered: what shows that Argo CD applied the suspension,
/// and not the state before it, is the commit it compared, whose file must be the suspended one.
/// That is what the service can see. It does not say that every Pod has ended: a terminating Pod
/// does not count for the health of its Deployment, and reading Pods would need a right in every
/// tenant cluster (ADR 0012). <b>Failed</b> at once: that Job failed,
/// or a sync operation that finished after the registry changed failed (Argo CD reports
/// <c>Failed</c> only once its retries are spent).
/// </summary>
public static class ObserverRules
{
    public static Observation Evaluate(Tenant tenant, TenantSpec expected, ApplicationState? app, IReadOnlyList<JobState> jobs, string? comparedFile = null)
    {
        var job = JobOf(expected, jobs);
        if (app is null)
        {
            return Observation.Pending("no Application yet");
        }
        if (app.Deleting)
        {
            return Observation.Pending("the Application is being deleted");
        }
        var jobOfThisState = job is not null;
        if (jobOfThisState && job!.Failed)
        {
            return new Observation(ObservationKind.Failed, $"Job {job.Name} of generation {expected.Generation} failed");
        }
        if (app.OperationPhase is "Failed" or "Error" && app.OperationFinishedAt > tenant.UpdatedAt
            && app.SyncStatus != "Synced" && app.OperationRevisions.SequenceEqual(app.SyncRevisions))
        {
            return new Observation(ObservationKind.Failed,
                $"sync {app.OperationPhase} at {string.Join(",", app.OperationRevisions)}: {app.OperationMessage}");
        }
        // No operation at all is settled too: an Application made new over living objects that are as Git says
        // has nothing to do (seen in T2 on 2026-12-24). What was applied is told by the file and the Job below.
        if (app.SyncStatus != "Synced" || app.Health != "Healthy" || app.OperationRunning || app.OperationPhase is not (null or "Succeeded"))
        {
            return Observation.Pending($"Application {app.SyncStatus}/{app.Health}/{(app.OperationRequested ? "requested" : app.OperationPhase ?? "no operation")}");
        }
        if (expected.Lifecycle == Lifecycle.Suspended || (expected.Lifecycle != Lifecycle.Purge && TenantRules.IsFileWord(expected.Move)))
        {
            return comparedFile == GitCliWriter.Render(expected)
                ? new Observation(ObservationKind.Applied, $"synced and healthy at {app.TenantsRevision}, whose tenant file is the suspended one")
                : Observation.Pending("Argo CD has not compared the suspended tenant file yet");
        }
        if (!jobOfThisState)
        {
            return Observation.Pending(jobs.Count == 0 ? "no provisioning Job" : "no provisioning Job of the current tenant file");
        }
        if (!job!.Succeeded || job.CompletedAt is not { } done || done < app.CreatedAt)
        {
            return Observation.Pending($"Job {job.Name} has not completed for this Application");
        }
        return new Observation(ObservationKind.Applied, $"synced, healthy, Job {job.Name} succeeded");
    }

    /// <summary>The Job of the current state; if a state recurs (a file removed and restored), the newest.</summary>
    public static JobState? JobOf(TenantSpec expected, IReadOnlyList<JobState> jobs) =>
        jobs.Where(j => Matches(j, expected)).OrderByDescending(j => j.CompletedAt ?? DateTimeOffset.MaxValue).FirstOrDefault();

    public static bool Matches(JobState job, TenantSpec expected) =>
        Label(job, "generation") == expected.Generation.ToString(CultureInfo.InvariantCulture)
        && Label(job, "tier") == expected.Tier
        && Label(job, "lifecycle") == LifecycleNames.Of(expected.Lifecycle)
        && Label(job, "move") == (expected.Move ?? "none");

    private static string? Label(JobState job, string name) => job.Labels.GetValueOrDefault($"tenant.cad/{name}");
}

/// <summary>
/// The observer of design D7, D9 and D10. Every round it looks at the tenants whose state
/// waits for the cluster and moves them on:
/// <list type="bullet">
/// <item><c>provisioning</c>, <c>failed</c>, <c>migrating</c>: to <c>ready</c> when applied, or to
/// the next phase of a tier change (one more commit); to <c>failed</c> at once on a failure
/// or after the deadline (D7, CP-D18).</item>
/// <item><c>suspended</c>: records when the suspension is applied; for an approved offboarding,
/// starts the purge once it is applied and the grace period is over (ADR 0006).</item>
/// <item>any of these, while a closed sync window is what they wait for: held, without a deadline
/// (TR-D25). For a suspension or a purge the service starts the sync itself (PG-D11).</item>
/// <item><c>arriving</c>, of a return: sees the old copy gone, so that the key pair may be made (ADR 0018).</item>
/// <item><c>departed</c>: starts the purge of the copy that is left here (ADR 0018).</item>
/// <item><c>deleting</c>: when the purge is applied, records the <c>purge-verified</c> event
/// and removes the tenant file naming it; once the Application, the namespace and every
/// volume claimed there are gone, <c>deleted</c> with the evidence record (D9).</item>
/// </list>
/// It starts a purge or a sync only while the head of the tenants repository, read for it, is one that the
/// registry recorded (<see cref="IRepositoryHeads"/>): an old row may have a purge that was withdrawn since.
/// It also publishes the product of every tenant (<see cref="ProductStatus"/>). It writes the registry
/// and, through the writer, the tenants repository; on the cluster only a <see cref="LimitedSync"/>.
/// </summary>
public sealed class TenantObserver(
    ITenantRegistry registry,
    ILifecycleStore store,
    IClusterReader cluster,
    ITenantRepository repository,
    IGitOpsWriter writer,
    IApplicationSyncer syncer,
    ProductStatus products,
    ObserverOptions options,
    TimeProvider clock,
    ILogger<TenantObserver> logger,
    IRepositoryHeads? heads = null,
    MoveService? moves = null,
    MoveGuard? guard = null)
{
    /// <summary>A window in the way of a sync that Argo CD would start now; <c>Manual</c>: a manual one may pass.</summary>
    private sealed record ClosedWindow(string Reason, bool Manual);

    private readonly HashSet<(string, int)> _withoutProduct = [];

    private TimeSpan Deadline => TimeSpan.FromMinutes(options.FailedAfterMinutes);

    public async Task ObserveOnceAsync(CancellationToken ct)
    {
        var (why, doubts) = guard is null ? default : await guard.LookAsync(ct);
        if (why is not null)
        {
            logger.LogError("observer: ALERT: this round changes nothing: {Reason}", why);
            return;
        }
        var tenants = await registry.ListAsync(ct);
        foreach (var tenant in tenants)
        {
            if (doubts?.TryGetValue(tenant.Id, out var doubt) == true)
            {
                logger.LogError("observer: ALERT: this round changes nothing of {Tenant}: {Reason}", tenant.Id, doubt.Why);
                continue;
            }
            try
            {
                switch (tenant.State)
                {
                    case TenantStates.Provisioning or TenantStates.Migrating or TenantStates.Failed:
                        await ObserveApplyAsync(tenant, ct);
                        break;
                    case TenantStates.Suspended:
                        await ObserveSuspensionAsync(tenant, ct);
                        break;
                    case TenantStates.Departed:
                        await ObserveCopyAsync(tenant, ct);
                        break;
                    case TenantStates.Arriving or TenantStates.Refused when moves is not null && tenant.HubMove is { OldCopy: true }:
                        await moves.LookForOldCopyAsync(tenant, new Audit("tenant-manager", "observer"), ct);
                        break;
                    case TenantStates.Deleting:
                        await ObserveDeletionAsync(tenant, ct);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "observer: tenant {Tenant} not observed this round", tenant.Id);
            }
        }
        await ObserveProductsAsync(tenants, ct);
    }

    private async Task<bool> MayStartAsync(string what, Tenant tenant, CancellationToken ct)
    {
        if (heads is null || await heads.WhyNotAsync((await repository.ReadHeadAsync(ct)).Sha, tenant.Id, ct) is not { } why)
        {
            return true;
        }
        logger.LogWarning("observer: the {What} of {Tenant} is not started: {Reason}", what, tenant.Id, why);
        return false;
    }

    /// <summary>
    /// The copy that a taken tenant left here: its purge starts once two offboarders have fixed the date, it has come,
    /// and the closed file is seen applied. Then it goes the way of every purge, and ends in <c>deleted</c>.
    /// </summary>
    private async Task ObserveCopyAsync(Tenant tenant, CancellationToken ct)
    {
        var decision = TenantRules.StartPurgeAfterMove(tenant, clock.GetUtcNow());
        if (decision.Kind != ResultKind.Accepted)
        {
            return;
        }
        var app = await cluster.GetApplicationAsync($"tenant-{tenant.Id}", ct);
        var file = await ComparedFileAsync(app, tenant.Id, ct);
        if (ObserverRules.Evaluate(tenant, OutboxProcessor.SpecOf(tenant), app, [], file).Kind == ObservationKind.Applied
            && await MayStartAsync("purge of the copy", tenant, ct)
            && await store.TransitionAsync(tenant, decision.NewState!, null, decision.EventKind!, decision.OutboxKind, null, decision.Detail, ct))
        {
            logger.LogInformation("observer: the copy that {Tenant} left here is purged", tenant.Id);
        }
    }

    private async Task ObserveSuspensionAsync(Tenant tenant, CancellationToken ct)
    {
        if (tenant.SuspensionAppliedAt is { } applied)
        {
            if (tenant is { HeldPurge: null, PurgeWithdrawalBy: null } && tenant.PurgeAfter is { } from && clock.GetUtcNow() >= from
                && await MayStartAsync("purge", tenant, ct)
                && await store.TransitionAsync(tenant, TenantStates.Deleting, tenant.MovePhase, EventKinds.PurgeStarted, OutboxKinds.Purge, null,
                    new JsonObject { ["suspensionAppliedAt"] = Text(applied), ["purgeAfter"] = Text(from) }, ct))
            {
                logger.LogInformation("observer: {Tenant} suspension applied and grace period over: purge queued", tenant.Id);
            }
            return;
        }

        var app = await cluster.GetApplicationAsync($"tenant-{tenant.Id}", ct);
        var file = await ComparedFileAsync(app, tenant.Id, ct);
        var seen = ObserverRules.Evaluate(tenant, OutboxProcessor.SpecOf(tenant), app, [], file);
        if (seen.Kind == ObservationKind.Applied)
        {
            var detail = new JsonObject { ["reason"] = seen.Reason, ["tenantsRevision"] = app!.TenantsRevision };
            if (await store.SuspensionAppliedAsync(tenant, detail, ct))
            {
                logger.LogInformation("observer: {Tenant} suspension applied ({Reason})", tenant.Id, seen.Reason);
            }
            return;
        }

        // Never `failed`: its file would be written back as active. The tenant stays suspended and says so once.
        if (clock.GetUtcNow() - tenant.UpdatedAt >= Deadline)
        {
            var since = (await store.EventsAsync(tenant.Id, ct))
                .Where(e => e.Generation == tenant.Generation)
                .Reverse()
                .TakeWhile(e => e.Kind is not (EventKinds.Suspended or EventKinds.OffboardingApproved or EventKinds.PurgeHeld or EventKinds.PurgeConfirmed or EventKinds.PurgeWithdrawn));
            if (!since.Any(e => e.Kind == EventKinds.SuspensionLate))
            {
                await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.SuspensionLate, null, new JsonObject { ["reason"] = seen.Reason }, ct);
                logger.LogWarning("observer: {Tenant} is still not suspended after {Minutes} minutes: {Reason}", tenant.Id, options.FailedAfterMinutes, seen.Reason);
            }
        }
        await WaitForWindowAsync(tenant, app, file, ct);
    }

    /// <summary>
    /// Whether a closed window is what the tenant waits for; if so it is held. For a suspension or a
    /// purge, and for nothing else, the service then starts the sync itself if the window lets a
    /// manual one pass: <see cref="LimitedSync"/> is the limit.
    /// </summary>
    private async Task<bool> WaitForWindowAsync(Tenant tenant, ApplicationState? app, string? file, CancellationToken ct)
    {
        var window = await ClosedWindowAsync(app, ct);
        if (window is null)
        {
            if (tenant.HeldSince is not null && await store.HoldAsync(tenant, null, ct))
            {
                logger.LogInformation("observer: {Tenant} is no longer held", tenant.Id);
                return true; // the row changed: the next round reads it again
            }
            return false;
        }
        if (tenant.HeldSince is null && await store.HoldAsync(tenant, window.Reason, ct))
        {
            logger.LogInformation("observer: {Tenant} held: {Reason}", tenant.Id, window.Reason);
        }
        if (window.Manual && LimitedSync.For(tenant, app!, file) is { } sync && await MayStartAsync("sync", tenant, ct) && await syncer.StartAsync(sync, ct))
        {
            await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.SyncStarted, null, new JsonObject
            {
                ["reason"] = sync.Reason,
                ["window"] = window.Reason,
                ["revisions"] = new JsonArray(sync.Revisions.Select(r => (JsonNode?)r).ToArray()),
            }, ct);
            logger.LogWarning("observer: {Tenant} sync started in a closed window, for a {Reason}", tenant.Id, sync.Reason);
        }
        return true;
    }

    /// <summary>
    /// Null when no window is in the way: nothing to apply, a sync that runs, or an open window. The
    /// Application does not say that a window stopped it, so the windows of the project are evaluated
    /// (<see cref="SyncWindows"/>); the exception is a sync that a window stopped halfway.
    /// </summary>
    private async Task<ClosedWindow?> ClosedWindowAsync(ApplicationState? app, CancellationToken ct)
    {
        if (app is null || app.Deleting)
        {
            return null;
        }
        if (app.BlockedByWindow)
        {
            return new ClosedWindow($"a sync of {app.Name} began before its sync window closed and waits for the window", Manual: false);
        }
        if (app.SyncStatus != "OutOfSync" || app.OperationRunning)
        {
            return null;
        }
        var windows = await cluster.SyncWindowsAsync(ct);
        var now = clock.GetUtcNow();
        return windows.CanSync(app, manual: false, now)
            ? null
            : new ClosedWindow($"a sync window of project {options.Project} is closed for {app.Name}", windows.CanSync(app, manual: true, now));
    }

    private async Task<string?> ComparedFileAsync(ApplicationState? app, string tenantId, CancellationToken ct) =>
        app?.TenantsRevision is { } commit ? await repository.FileAtAsync(commit, tenantId, ct) : null;

    /// <summary>The product of every tenant that has an Application, and a warning, once, for a ready tenant without one for too long.</summary>
    private async Task ObserveProductsAsync(IReadOnlyList<Tenant> tenants, CancellationToken ct)
    {
        var apps = (await cluster.TenantApplicationsAsync(ct)).ToDictionary(a => a.Name, StringComparer.Ordinal);
        var seen = new Dictionary<string, ProductView>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            if (tenant.State == TenantStates.Deleted || apps.GetValueOrDefault($"tenant-{tenant.Id}")?.Product is not { } product)
            {
                continue;
            }
            var placeholder = product.Chart == options.PlaceholderChart;
            var since = tenant.UpdatedAt > product.DeployedAt ? tenant.UpdatedAt : product.DeployedAt;
            var overdue = placeholder && tenant.State == TenantStates.Ready
                && clock.GetUtcNow() - since >= TimeSpan.FromMinutes(options.PlaceholderAfterMinutes);
            seen[tenant.Id] = new ProductView(product.Chart, placeholder, product.DeployedAt, overdue);
            if (!overdue)
            {
                _withoutProduct.Remove((tenant.Id, tenant.Generation));
            }
            else if (_withoutProduct.Add((tenant.Id, tenant.Generation)))
            {
                logger.LogWarning("observer: {Tenant} is ready and has had no product since {Since:O}: no release file", tenant.Id, since);
            }
        }
        products.Publish(seen);
    }

    private async Task ObserveApplyAsync(Tenant tenant, CancellationToken ct)
    {
        var spec = OutboxProcessor.SpecOf(tenant);
        var app = await cluster.GetApplicationAsync($"tenant-{tenant.Id}", ct);
        var jobs = await cluster.ProvisioningJobsAsync(tenant.Id, ct);
        var seen = ObserverRules.Evaluate(tenant, spec, app, jobs);
        var job = ObserverRules.JobOf(spec, jobs);

        if (seen.Kind == ObservationKind.Applied)
        {
            var (state, phase, kind, outbox) = tenant.MovePhase switch
            {
                MovePhases.Copy => (TenantStates.Migrating, MovePhases.Retire, EventKinds.MoveCopied, OutboxKinds.ChangeTier),
                MovePhases.Retire => (TenantStates.Migrating, (string?)null, EventKinds.MoveRetired, OutboxKinds.ChangeTier),
                // The Job of an acceptance has succeeded: the file stops saying `accepting`.
                null => (TenantStates.Ready, (string?)null, EventKinds.Ready, tenant.HubMove is { Accepting: true } ? OutboxKinds.Move : null),
                _ => throw new InvalidOperationException($"unknown phase {tenant.MovePhase}"),
            };
            if (await store.TransitionAsync(tenant, state, phase, kind, outbox, null, Detail(seen, app, job), ct))
            {
                logger.LogInformation("observer: {Tenant} {Event} ({Reason})", tenant.Id, kind, seen.Reason);
            }
            return;
        }
        if (tenant.State == TenantStates.Failed)
        {
            return;
        }
        if (seen.Kind == ObservationKind.Pending && await WaitForWindowAsync(tenant, app, null, ct))
        {
            return;
        }
        var reason = seen.Kind == ObservationKind.Failed
            ? seen.Reason
            : clock.GetUtcNow() - tenant.UpdatedAt >= Deadline
                ? $"not applied {options.FailedAfterMinutes} minutes after the change: {seen.Reason}"
                : null;
        if (reason is not null
            && await store.TransitionAsync(tenant, TenantStates.Failed, tenant.MovePhase, EventKinds.Failed, null, null,
                new JsonObject { ["reason"] = reason, ["from"] = tenant.State }, ct))
        {
            logger.LogWarning("observer: {Tenant} failed: {Reason}", tenant.Id, reason);
        }
    }

    private async Task ObserveDeletionAsync(Tenant tenant, CancellationToken ct)
    {
        var events = (await store.EventsAsync(tenant.Id, ct)).Where(e => e.Generation == tenant.Generation).ToList();
        var name = $"tenant-{tenant.Id}";
        // A purge may start twice in one generation: held after a disaster, then confirmed. What was
        // verified and removed before the last start is not this purge's.
        var thisPurge = events.Skip(events.FindLastIndex(e => e.Kind == EventKinds.PurgeStarted) + 1).ToList();
        var purge = thisPurge.LastOrDefault(e => e.Kind == EventKinds.PurgeVerified);
        long purgeId;
        if (purge is null)
        {
            var app = await cluster.GetApplicationAsync(name, ct);
            var spec = OutboxProcessor.SpecOf(tenant);
            var jobs = await cluster.ProvisioningJobsAsync(tenant.Id, ct);
            var seen = ObserverRules.Evaluate(tenant, spec, app, jobs);
            var job = ObserverRules.JobOf(spec, jobs);
            if (seen.Kind != ObservationKind.Applied)
            {
                await WaitForWindowAsync(tenant, app, await ComparedFileAsync(app, tenant.Id, ct), ct);
                return;
            }
            purgeId = await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.PurgeVerified, null, Detail(seen, app, job), ct);
            logger.LogInformation("observer: {Tenant} purge verified ({Reason})", tenant.Id, seen.Reason);
        }
        else
        {
            purgeId = purge.Id;
        }

        var removed = thisPurge.LastOrDefault(e => e.Kind == EventKinds.FileRemoved);
        if (removed is null)
        {
            var sha = await writer.RemoveTenantAsync(tenant.Id, new PurgeVerified(purgeId), ct);
            await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.FileRemoved, sha, null, ct);
            logger.LogInformation("observer: {Tenant} file removed in {Sha}", tenant.Id, sha);
            return;
        }

        if (await cluster.GetApplicationAsync(name, ct) is not null || await cluster.NamespaceExistsAsync(name, ct))
        {
            return;
        }
        var volumes = await cluster.VolumesClaimedInAsync(name, ct);
        if (volumes.Count > 0)
        {
            logger.LogInformation("observer: {Tenant} waits for the explicit purge of {Count} retained volume(s)", tenant.Id, volumes.Count);
            return;
        }

        var approval = events.LastOrDefault(e => e.Kind == EventKinds.OffboardingApproved);
        var started = events.LastOrDefault(e => e.Kind == EventKinds.PurgeStarted);
        var evidence = new JsonObject
        {
            ["requestedBy"] = events.LastOrDefault(e => e.Kind == EventKinds.OffboardingRequested)?.Subject,
            ["approvedBy"] = approval?.Subject,
            ["suspensionAppliedAt"] = events.LastOrDefault(e => e.Kind == EventKinds.SuspensionApplied) is { } suspended ? Text(suspended.At) : null,
            ["purgeCommit"] = events.FirstOrDefault(e => e.Kind == EventKinds.Committed && started is not null && e.Id > started.Id)?.CommitSha,
            ["purgeVerifiedEvent"] = purgeId,
            ["purgeVerification"] = (purge?.Detail ?? events.FirstOrDefault(e => e.Id == purgeId)?.Detail)?.DeepClone(),
            ["fileRemovedCommit"] = removed.CommitSha,
            ["verified"] = new JsonArray(
                $"Application {name} absent",
                $"namespace {name} absent",
                $"no PersistentVolume claimed in {name}"),
            ["deletedAt"] = Text(clock.GetUtcNow()),
            ["backupsExpireAt"] = null,
            ["backups"] = "no backup is configured in the proof",
        };
        if (events.LastOrDefault(e => e.Kind == EventKinds.PurgeConfirmed) is { } confirmed)
        {
            evidence["confirmedAfterRecoveryBy"] = confirmed.Subject;
        }
        if (await store.TransitionAsync(tenant, TenantStates.Deleted, null, EventKinds.Deleted, null, removed.CommitSha, evidence, ct))
        {
            logger.LogInformation("observer: {Tenant} deleted", tenant.Id);
        }
    }

    private static string Text(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    private static JsonObject Detail(Observation seen, ApplicationState? app, JobState? job) => new()
    {
        ["reason"] = seen.Reason,
        ["revisions"] = new JsonArray((app?.SyncRevisions ?? []).Select(r => (JsonNode?)r).ToArray()),
        ["job"] = job?.Name,
        ["jobUid"] = job?.Uid,
        ["jobCompletedAt"] = job?.CompletedAt?.ToString("O", CultureInfo.InvariantCulture),
    };
}

/// <summary>Runs the observer every <c>Observer:PollSeconds</c>.</summary>
public sealed class ObserverWorker(TenantObserver observer, ObserverOptions options, ILogger<ObserverWorker> logger, IWriterLease lease) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.PollSeconds));
        do
        {
            try
            {
                if (!await lease.HeldAsync(stoppingToken))
                {
                    logger.LogWarning("observer: a recovery command holds the registry: nothing is done this round");
                    continue;
                }
                await observer.ObserveOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "observer: round failed, retrying next round");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

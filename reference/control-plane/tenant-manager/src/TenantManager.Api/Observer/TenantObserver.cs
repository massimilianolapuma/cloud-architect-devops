using System.Globalization;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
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
/// what the cluster shows. <b>Applied</b>: the Application is synced, healthy and its last
/// operation succeeded; and the provisioning Job rendered from the current tenant file
/// (labels: generation, tier, lifecycle, move; one Job per state) completed after the
/// Application was created.
/// The Job exits 0 only when every postcondition it checks holds, so its completion is the
/// verification result, read by the service without the Job holding a registry credential.
/// While the tenant is suspended no Job is rendered. <b>Failed</b> at once: that Job failed,
/// or a sync operation that finished after the registry changed failed (Argo CD reports
/// <c>Failed</c> only once its retries are spent).
/// </summary>
public static class ObserverRules
{
    public static Observation Evaluate(Tenant tenant, TenantSpec expected, ApplicationState? app, IReadOnlyList<JobState> jobs)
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
        if (app.SyncStatus != "Synced" || app.Health != "Healthy" || app.OperationPhase != "Succeeded")
        {
            return Observation.Pending($"Application {app.SyncStatus}/{app.Health}/{app.OperationPhase}");
        }
        if (expected.Lifecycle == Lifecycle.Suspended)
        {
            return new Observation(ObservationKind.Applied, "synced and healthy; no Job while suspended");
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
/// <item><c>deleting</c>: when the purge is applied, records the <c>purge-verified</c> event
/// and removes the tenant file naming it; once the Application, the namespace and every
/// volume claimed there are gone, <c>deleted</c> with the evidence record (D9).</item>
/// </list>
/// Read-only on the cluster; writes the registry and, through the writer, the tenants
/// repository.
/// </summary>
public sealed class TenantObserver(
    ITenantRegistry registry,
    ILifecycleStore store,
    IClusterReader cluster,
    IGitOpsWriter writer,
    PlacementOptions placement,
    ObserverOptions options,
    TimeProvider clock,
    ILogger<TenantObserver> logger)
{
    public async Task ObserveOnceAsync(CancellationToken ct)
    {
        foreach (var tenant in await registry.ListAsync(ct))
        {
            try
            {
                switch (tenant.State)
                {
                    case TenantStates.Provisioning or TenantStates.Migrating or TenantStates.Failed:
                        await ObserveApplyAsync(tenant, ct);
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
    }

    private async Task ObserveApplyAsync(Tenant tenant, CancellationToken ct)
    {
        var spec = OutboxProcessor.SpecOf(tenant, placement);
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
                _ => (TenantStates.Ready, (string?)null, EventKinds.Ready, (string?)null),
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
        var deadline = TimeSpan.FromMinutes(options.FailedAfterMinutes);
        var reason = seen.Kind == ObservationKind.Failed
            ? seen.Reason
            : clock.GetUtcNow() - tenant.UpdatedAt >= deadline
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
        var purge = events.LastOrDefault(e => e.Kind == EventKinds.PurgeVerified);
        long purgeId;
        if (purge is null)
        {
            var app = await cluster.GetApplicationAsync(name, ct);
            var spec = OutboxProcessor.SpecOf(tenant, placement);
            var jobs = await cluster.ProvisioningJobsAsync(tenant.Id, ct);
            var seen = ObserverRules.Evaluate(tenant, spec, app, jobs);
            var job = ObserverRules.JobOf(spec, jobs);
            if (seen.Kind != ObservationKind.Applied)
            {
                return;
            }
            purgeId = await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.PurgeVerified, null, Detail(seen, app, job), ct);
            logger.LogInformation("observer: {Tenant} purge verified ({Reason})", tenant.Id, seen.Reason);
        }
        else
        {
            purgeId = purge.Id;
        }

        var removed = events.LastOrDefault(e => e.Kind == EventKinds.FileRemoved);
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
        var evidence = new JsonObject
        {
            ["requestedBy"] = events.LastOrDefault(e => e.Kind == EventKinds.OffboardingRequested)?.Subject,
            ["approvedBy"] = approval?.Subject,
            ["purgeCommit"] = events.FirstOrDefault(e => e.Kind == EventKinds.Committed && approval is not null && e.Id > approval.Id)?.CommitSha,
            ["purgeVerifiedEvent"] = purgeId,
            ["purgeVerification"] = (purge?.Detail ?? events.FirstOrDefault(e => e.Id == purgeId)?.Detail)?.DeepClone(),
            ["fileRemovedCommit"] = removed.CommitSha,
            ["verified"] = new JsonArray(
                $"Application {name} absent",
                $"namespace {name} absent",
                $"no PersistentVolume claimed in {name}"),
            ["deletedAt"] = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            ["backupsExpireAt"] = null,
            ["backups"] = "no backup is configured in the proof",
        };
        if (await store.TransitionAsync(tenant, TenantStates.Deleted, null, EventKinds.Deleted, null, removed.CommitSha, evidence, ct))
        {
            logger.LogInformation("observer: {Tenant} deleted", tenant.Id);
        }
    }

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
public sealed class ObserverWorker(TenantObserver observer, ObserverOptions options, ILogger<ObserverWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.PollSeconds));
        do
        {
            try
            {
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

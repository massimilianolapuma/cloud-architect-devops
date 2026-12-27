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
/// what the cluster shows. It has two parts, and applied means both (<see cref="TenantParts"/>).
/// <para>
/// <b>Applied</b>: the Application is synced and healthy, Argo CD shows no error of its comparison or of its spec, no
/// operation is asked for, runs or has failed, and the tenant file at the commit that it compared is exactly the
/// expected one: that tells the state before a quick change from the new one. Of the platform's part, besides: the
/// provisioning Job rendered from that file (labels: generation, tier, lifecycle, move, logins; one Job per state) completed
/// after the Application was created. The Job exits 0 only when every postcondition it checks holds, so its completion
/// is the verification result, read by the service without the Job holding a registry credential. While the tenant is
/// closed no such Job is rendered.
/// </para>
/// <para>
/// That is what the service can see. It does not say that every Pod has ended: a terminating Pod does not count for the
/// health of its Deployment (ADR 0012). A purge asks for that apart (<see cref="IClusterReader.LivingPodsAsync"/>).
/// </para>
/// <b>Failed</b> at once: that Job failed, or a sync operation that finished after the registry changed failed (Argo CD
/// reports <c>Failed</c> only once its retries are spent). The product's part does not fail a tenant whose product waits.
/// </summary>
public static class ObserverRules
{
    /// <summary>Both parts, or the one that is both.</summary>
    public static Observation Evaluate(Tenant tenant, TenantSpec expected, TenantParts parts, IReadOnlyList<JobState> jobs)
    {
        var platform = EvaluatePlatform(tenant, expected, parts.Platform, jobs, parts.PlatformFile);
        if (!parts.Apart || platform.Kind == ObservationKind.Failed)
        {
            return platform;
        }
        var product = EvaluateProduct(tenant, expected, parts.Product, parts.ProductFile);
        return product.Kind == ObservationKind.Failed || platform.Kind == ObservationKind.Applied ? product with
        {
            Reason = product.Kind == ObservationKind.Applied ? $"{platform.Reason}; the product: {product.Reason}" : $"the product: {product.Reason}",
        } : platform;
    }

    public static Observation EvaluatePlatform(Tenant tenant, TenantSpec expected, ApplicationState? app, IReadOnlyList<JobState> jobs, string? comparedFile)
    {
        var job = JobOf(expected, jobs);
        if (app is { Deleting: false } && job is { Failed: true })
        {
            return new Observation(ObservationKind.Failed, $"Job {job.Name} of generation {expected.Generation} failed");
        }
        if (WhySyncFailed(tenant, app) is { } failed)
        {
            return new Observation(ObservationKind.Failed, failed);
        }
        if (WhyNotApplied(expected, app, comparedFile) is { } why)
        {
            return Observation.Pending(why);
        }
        if (expected.Lifecycle == Lifecycle.Suspended || (expected.Lifecycle != Lifecycle.Purge && TenantRules.IsFileWord(expected.Move)))
        {
            return new Observation(ObservationKind.Applied, $"synced and healthy at {app!.TenantsRevision}, whose tenant file is the expected one");
        }
        if (job is null)
        {
            return Observation.Pending(jobs.Count == 0 ? "no provisioning Job" : "no provisioning Job of the current tenant file");
        }
        if (!job.Succeeded || job.CompletedAt is not { } done || done < app!.CreatedAt)
        {
            return Observation.Pending($"Job {job.Name} has not completed for this Application");
        }
        return new Observation(ObservationKind.Applied, $"synced, healthy, Job {job.Name} succeeded");
    }

    /// <summary>The product's Application is always made, with the placeholder where there is no product: one that is missing is pending, never "nothing runs".</summary>
    public static Observation EvaluateProduct(Tenant tenant, TenantSpec expected, ApplicationState? app, string? comparedFile) =>
        !expected.ProductWaits && WhySyncFailed(tenant, app) is { } failed ? new Observation(ObservationKind.Failed, failed)
        : WhyNotApplied(expected, app, comparedFile) is { } why ? Observation.Pending(why)
        : new Observation(ObservationKind.Applied, $"synced and healthy at {app!.TenantsRevision}");

    /// <summary>A sync of this change has failed for good; null when none has.</summary>
    public static string? WhySyncFailed(Tenant tenant, ApplicationState? app) =>
        app is { Deleting: false, OperationPhase: "Failed" or "Error" } && app.OperationFinishedAt > tenant.UpdatedAt
            && app.SyncStatus != "Synced" && app.OperationRevisions.SequenceEqual(app.SyncRevisions)
                ? $"sync {app.OperationPhase} of {app.Name} at {string.Join(",", app.OperationRevisions)}: {app.OperationMessage}"
                : null;

    private static string? WhyNotApplied(TenantSpec expected, ApplicationState? app, string? comparedFile) =>
        WhyNotSettled(app) is { } why ? why
        : comparedFile != GitCliWriter.Render(expected) ? "Argo CD has not compared this tenant file yet"
        : null;

    /// <summary>Why the Application is not at rest on what it compared, whatever that is; null when it is.</summary>
    public static string? WhyNotSettled(ApplicationState? app) =>
        app is null ? "no Application yet"
        : app.Deleting ? "the Application is being deleted"
        : app.Error is { } error ? error
        // No operation at all is settled too: an Application made new over living objects that are as Git says, or one
        // that renders nothing, has nothing to do (seen in T2 on 2026-12-24). What was applied is told by the file.
        : app.SyncStatus != "Synced" || app.Health != "Healthy" || app.OperationRunning || app.OperationPhase is not (null or "Succeeded")
            ? $"Application {app.SyncStatus}/{app.Health}/{(app.OperationRequested ? "requested" : app.OperationPhase ?? "no operation")}"
        : null;

    /// <summary>The Job of the current state; if a state recurs (a file removed and restored), the newest.</summary>
    public static JobState? JobOf(TenantSpec expected, IReadOnlyList<JobState> jobs) =>
        jobs.Where(j => Matches(j, expected)).OrderByDescending(j => j.CompletedAt ?? DateTimeOffset.MaxValue).FirstOrDefault();

    public static bool Matches(JobState job, TenantSpec expected) =>
        Label(job, "generation") == expected.Generation.ToString(CultureInfo.InvariantCulture)
        && Label(job, "tier") == expected.Tier
        && Label(job, "lifecycle") == LifecycleNames.Of(expected.Lifecycle)
        && Label(job, "move") == (expected.Move ?? "none")
        // Without it a failed Job of the last list would speak for the new one. No list, no label.
        && Label(job, "logins") == expected.Logins?.Digest
        // Back to an earlier list, the completed Job of that list is still there if the one in between failed, after it gave or took a right.
        // So it is asked for the Job of this very request. Both files of a request have the same.
        && Label(job, "logins-request") == expected.LoginsRequest;

    private static string? Label(JobState job, string name) => job.Labels.GetValueOrDefault($"tenant.cad/{name}");
}

/// <summary>
/// The observer of design D7, D9 and D10. Every round it looks at the tenants whose state
/// waits for the cluster and moves them on. What it calls applied is <see cref="ObserverRules.Evaluate(Tenant, TenantSpec, TenantParts, IReadOnlyList{JobState})"/>, for everybody:
/// <list type="bullet">
/// <item><c>provisioning</c>, <c>failed</c>, <c>migrating</c>: to <c>ready</c> when applied, or to
/// the next phase of a tier change (one more commit); to <c>failed</c> at once on a failure
/// or after the deadline (D7, CP-D18).</item>
/// <item>an opening whose product waits: lets it start once the platform's part, and that alone, is applied (one more commit).</item>
/// <item>the first phase of a tier change: goes on to the copy once it is known that the tenant has no product, or calls the change off.</item>
/// <item><c>ready</c>, while a list of logins waits: writes the second file, or settles the list, once the platform's part is
/// applied (ADR 0014). Whatever else shows is reported once, and the tenant stays ready: its product runs.</item>
/// <item><c>suspended</c>: records when the suspension is applied; for an approved offboarding,
/// starts the purge once it is applied, the grace period is over (ADR 0006) and no Pod of the tenant is left.</item>
/// <item>any of these, while a closed sync window is what they wait for: held, without a deadline
/// (TR-D25). For a suspension or a purge the service starts the sync itself (PG-D11).</item>
/// <item><c>arriving</c>, of a return: sees the old copy gone, so that the key pair may be made (ADR 0018).</item>
/// <item><c>departed</c>: starts the purge of the copy that is left here (ADR 0018).</item>
/// <item><c>deleting</c>: when the purge is applied, records the <c>purge-verified</c> event
/// and removes the tenant file naming it; once the Applications, the namespace and every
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
    MoveGuard? guard = null,
    LoginsRequests? requests = null)
{
    private readonly LoginsRequests _requests = requests ?? new LoginsRequests();

    /// <summary>A window in the way of a sync that Argo CD would start now; <c>Manual</c>: a manual one may pass.</summary>
    private sealed record ClosedWindow(string Reason, bool Manual);

    private readonly HashSet<(string, int)> _withoutProduct = [];
    private IReadOnlyList<string> _windowsDiffer = [];
    private readonly Dictionary<(string, int), DateTimeOffset> _signedAt = [];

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
        // What the purges of this round wait for. It is of this round alone: once published, requests read it.
        var pods = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var loginsLate = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    case TenantStates.Ready when tenant is { Logins: not null, LoginsRequest: null }:
                        await registry.MoveAsync(tenant.Id, new Audit("tenant-manager", "observer"), (t, _) => TenantRules.NameLoginsRequest(t, _requests.New()), ct);
                        break;
                    case TenantStates.Ready when tenant.LoginsLeave is not null:
                        await ObserveLoginsAsync(tenant, loginsLate, ct);
                        break;
                    case TenantStates.Suspended:
                        await ObserveSuspensionAsync(tenant, pods, ct);
                        break;
                    case TenantStates.Departed:
                        await ObserveCopyAsync(tenant, pods, ct);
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
        products.PublishPods(pods);
        products.PublishLoginsLate(loginsLate);
        await ObserveMovesAsync(tenants.Where(t => doubts?.ContainsKey(t.Id) != true), ct);
        await ObserveProductsAsync(tenants, ct);
        await CompareWindowsAsync(ct);
    }

    private const string LoginsWaysOut = "If the list is wrong, an operator asks for the right one. If it is right and a person has taken by hand what stood in its way, "
        + "the failed Job stays failed under its name: name the login again, wait until that is settled, then ask again without it";

    /// <summary>
    /// A list of logins that waits (ADR 0014). It is of the platform's part alone, so the product is not looked at. Nobody can tell from
    /// here whether a list that a Job refuses is wrong, so nothing is taken back.
    /// </summary>
    private async Task ObserveLoginsAsync(Tenant tenant, Dictionary<string, string> late, CancellationToken ct)
    {
        var spec = OutboxProcessor.SpecOf(tenant);
        var parts = await PartsAsync(tenant, ct);
        var jobs = await cluster.ProvisioningJobsAsync(tenant.Id, ct);
        var seen = ObserverRules.EvaluatePlatform(tenant, spec, parts.Platform, jobs, parts.PlatformFile);
        if (seen.Kind == ObservationKind.Applied)
        {
            var detail = Detail(seen, parts, ObserverRules.JobOf(spec, jobs));
            detail["logins"] = TenantRules.Json(tenant.Logins);
            detail["left"] = TenantRules.Json(tenant.LoginsLeave);
            if (await store.SettleLoginsAsync(tenant, detail, ct))
            {
                logger.LogInformation("observer: the logins of {Tenant} are applied: {Logins}; {Left}", tenant.Id, tenant.Logins,
                    tenant.LoginsLeave!.Count > 0 ? $"the next file names {tenant.LoginsLeave} no more" : "settled");
            }
            return;
        }
        if (seen.Kind == ObservationKind.Pending && clock.GetUtcNow() - tenant.UpdatedAt < Deadline)
        {
            return;
        }
        var reason = seen.Kind == ObservationKind.Failed ? seen.Reason
            : $"not applied {options.FailedAfterMinutes} minutes after the change: {(await ClosedWindowAsync(parts.Platform, ct))?.Reason ?? seen.Reason}";
        late[tenant.Id] = $"{reason}. {LoginsWaysOut}";
        if (!await WasSaidAsync(tenant, EventKinds.LoginsLate, [EventKinds.ChangeLogins, EventKinds.Ready], ct))
        {
            await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.LoginsLate, null, new JsonObject
            {
                ["reason"] = reason, ["logins"] = TenantRules.Json(tenant.Logins), ["leave"] = TenantRules.Json(tenant.LoginsLeave), ["wayOut"] = LoginsWaysOut,
            }, ct);
            logger.LogWarning("observer: the logins of {Tenant} are still not {Logins}: {Reason}. {WaysOut}", tenant.Id, tenant.Logins, reason, LoginsWaysOut);
        }
    }

    /// <summary>
    /// A move that is under way for longer than the limit: one event and one alert, whichever hub this is, and the API shows it. Nothing
    /// is called off and nobody is closed. The time counts from the signature of <c>arrival</c>: it is the first record of a move, the same
    /// file in the stores of both hubs, and it is never written anew, while a <c>copied</c> is made again with every stop. The hour is
    /// inside the signature. So neither a restart nor a registry from a backup sets it back. An event that the registry lost is said again.
    /// </summary>
    private async Task ObserveMovesAsync(IEnumerable<Tenant> tenants, CancellationToken ct)
    {
        if (moves is null)
        {
            return;
        }
        var underWay = new Dictionary<string, MoveTime>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            if (TenantRules.MoveUnderWay(tenant) is not { } generation)
            {
                continue;
            }
            try
            {
                var (since, from) = await MovesSinceAsync(tenant, generation, ct);
                var late = clock.GetUtcNow() - since >= TimeSpan.FromMinutes(options.MoveLateMinutes);
                underWay[tenant.Id] = new MoveTime(since, late);
                if (late && !(await store.EventsAsync(tenant.Id, ct)).Any(e => e.Kind == EventKinds.MoveLate && (int?)e.Detail?["generation"] == generation))
                {
                    await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.MoveLate, null,
                        new JsonObject { ["generation"] = generation, ["since"] = Text(since), ["countedFrom"] = from, ["state"] = tenant.State }, ct);
                    logger.LogError("observer: ALERT: the move of {Tenant} as generation {Generation} is under way since {Since:O}, and the tenant is {State} here: finish it, or call it off. Its files stay at this hub until then",
                        tenant.Id, generation, since, tenant.State);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "observer: nobody can tell this round since when {Tenant} moves", tenant.Id);
            }
        }
        products.PublishMoves(underWay);
    }

    /// <summary>What names the hour, too: only a preparation that has no key pair yet, for which nothing is signed, counts from the registry.</summary>
    private async Task<(DateTimeOffset Since, string From)> MovesSinceAsync(Tenant tenant, int generation, CancellationToken ct)
    {
        if (!_signedAt.TryGetValue((tenant.Id, generation), out var at) && await moves!.ArrivalSignedAtAsync(tenant.Id, generation, ct) is { } signed)
        {
            _signedAt[(tenant.Id, generation)] = at = signed; // a record never changes
        }
        return at != default ? (at, MoveRecord.NameOf(tenant.Id, generation, RecordKinds.Arrival))
            : (await store.EventsAsync(tenant.Id, ct)).FirstOrDefault(e => e.Generation == tenant.Generation && e.Kind == EventKinds.ArrivalPrepared) is { } prepared
                ? (prepared.At, "the registry's event arrival-prepared: nothing is signed yet") : (tenant.UpdatedAt, "the registry's row: the store has no arrival");
    }

    private Task<TenantParts> PartsAsync(Tenant tenant, CancellationToken ct) => TenantParts.ReadAsync(cluster, repository, options, tenant.Id, ct);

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
    private async Task ObserveCopyAsync(Tenant tenant, Dictionary<string, IReadOnlyList<string>> waiting, CancellationToken ct)
    {
        var decision = TenantRules.StartPurgeAfterMove(tenant, clock.GetUtcNow());
        if (decision.Kind != ResultKind.Accepted)
        {
            return;
        }
        if (ObserverRules.Evaluate(tenant, OutboxProcessor.SpecOf(tenant), await PartsAsync(tenant, ct), []).Kind == ObservationKind.Applied
            && await NoPodIsLeftAsync(tenant, tenant.HubMove!.PurgeAfter!.Value, waiting, ct)
            && await MayStartAsync("purge of the copy", tenant, ct)
            && await store.TransitionAsync(tenant, decision.NewState!, null, decision.EventKind!, decision.OutboxKind, null, decision.Detail, ct))
        {
            logger.LogInformation("observer: the copy that {Tenant} left here is purged", tenant.Id);
        }
    }

    /// <summary>
    /// "Applied" does not say that every Pod has ended, and one that takes its time would go on without its network rule
    /// once the namespace ends (T7 on 2026-12-26). So no purge starts while a Pod is left, or while nobody can tell. There
    /// is no way around it here: a person ends the Pod, and the purge goes on by itself.
    /// </summary>
    /// <param name="due">Since when the purge could have begun: the report counts from then.</param>
    /// <param name="waiting">Gets the names, for the API.</param>
    private async Task<bool> NoPodIsLeftAsync(Tenant tenant, DateTimeOffset due, Dictionary<string, IReadOnlyList<string>> waiting, CancellationToken ct)
    {
        var pods = await cluster.LivingPodsAsync($"tenant-{tenant.Id}", ct);
        if (pods is { Count: 0 })
        {
            return true;
        }
        waiting[tenant.Id] = pods ?? [$"the Pods of tenant-{tenant.Id} could not be read"];
        var reason = pods is null ? waiting[tenant.Id][0] : $"Pods are left in tenant-{tenant.Id}: {string.Join(", ", pods)}";
        if (clock.GetUtcNow() - due >= TimeSpan.FromMinutes(options.PurgePodsLateMinutes) && !await WasSaidAsync(tenant, EventKinds.PurgeWaitsForPods,
            [EventKinds.SuspensionApplied, EventKinds.OffboardingApproved, EventKinds.PurgeHeld, EventKinds.PurgeConfirmed, EventKinds.PurgeWithdrawn], ct))
        {
            await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.PurgeWaitsForPods, null,
                new JsonObject { ["reason"] = reason, ["pods"] = pods is null ? null : new JsonArray(pods.Select(p => (JsonNode?)p).ToArray()) }, ct);
            logger.LogError("observer: ALERT: the purge of {Tenant} could begin {Due:O} and has not: {Reason}", tenant.Id, due, reason);
        }
        return false;
    }

    /// <summary>Whether an event of this kind came after the last one that began what it reports.</summary>
    private async Task<bool> WasSaidAsync(Tenant tenant, string kind, string[] begins, CancellationToken ct) =>
        (await store.EventsAsync(tenant.Id, ct)).Where(e => e.Generation == tenant.Generation).Reverse().TakeWhile(e => !begins.Contains(e.Kind)).Any(e => e.Kind == kind);

    private async Task ObserveSuspensionAsync(Tenant tenant, Dictionary<string, IReadOnlyList<string>> waiting, CancellationToken ct)
    {
        if (tenant.SuspensionAppliedAt is { } applied)
        {
            if (tenant is { HeldPurge: null, PurgeWithdrawalBy: null } && tenant.PurgeAfter is { } from && clock.GetUtcNow() >= from
                && await NoPodIsLeftAsync(tenant, applied > from ? applied : from, waiting, ct)
                && await MayStartAsync("purge", tenant, ct)
                && await store.TransitionAsync(tenant, TenantStates.Deleting, tenant.MovePhase, EventKinds.PurgeStarted, OutboxKinds.Purge, null,
                    new JsonObject { ["suspensionAppliedAt"] = Text(applied), ["purgeAfter"] = Text(from) }, ct))
            {
                logger.LogInformation("observer: {Tenant} suspension applied and grace period over: purge queued", tenant.Id);
            }
            return;
        }

        var parts = await PartsAsync(tenant, ct);
        var seen = ObserverRules.Evaluate(tenant, OutboxProcessor.SpecOf(tenant), parts, []);
        if (seen.Kind == ObservationKind.Applied)
        {
            var detail = new JsonObject { ["reason"] = seen.Reason, ["tenantsRevision"] = parts.Platform!.TenantsRevision };
            if (await store.SuspensionAppliedAsync(tenant, detail, ct))
            {
                logger.LogInformation("observer: {Tenant} suspension applied ({Reason})", tenant.Id, seen.Reason);
            }
            return;
        }

        // Never `failed`: its file would be written back as active. The tenant stays suspended and says so once.
        if (clock.GetUtcNow() - tenant.UpdatedAt >= Deadline)
        {
            if (!await WasSaidAsync(tenant, EventKinds.SuspensionLate,
                [EventKinds.Suspended, EventKinds.OffboardingApproved, EventKinds.PurgeHeld, EventKinds.PurgeConfirmed, EventKinds.PurgeWithdrawn], ct))
            {
                await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.SuspensionLate, null, new JsonObject { ["reason"] = seen.Reason }, ct);
                logger.LogWarning("observer: {Tenant} is still not suspended after {Minutes} minutes: {Reason}", tenant.Id, options.FailedAfterMinutes, seen.Reason);
            }
        }
        await WaitForWindowAsync(tenant, parts, ct);
    }

    /// <summary>
    /// Whether a closed window is what the tenant waits for; if so it is held. One part that a window keeps back is
    /// enough. For a suspension or a purge, and for nothing else, the service then starts the sync itself, of each part
    /// that needs one and whose window lets a manual one pass: <see cref="LimitedSync"/> is the limit.
    /// </summary>
    private async Task<bool> WaitForWindowAsync(Tenant tenant, TenantParts parts, CancellationToken ct)
    {
        var closed = new List<(ClosedWindow Window, ApplicationState App, string? File)>();
        foreach (var (app, file) in parts.Asked(tenant))
        {
            if (await ClosedWindowAsync(app, ct) is { } window)
            {
                closed.Add((window, app!, file));
            }
        }
        if (closed.Count == 0)
        {
            if (tenant.HeldSince is not null && await store.HoldAsync(tenant, null, ct))
            {
                logger.LogInformation("observer: {Tenant} is no longer held", tenant.Id);
                return true; // the row changed: the next round reads it again
            }
            return false;
        }
        var reason = string.Join("; ", closed.Select(c => c.Window.Reason));
        if (tenant.HeldSince is null && await store.HoldAsync(tenant, reason, ct))
        {
            logger.LogInformation("observer: {Tenant} held: {Reason}", tenant.Id, reason);
        }
        foreach (var (window, app, file) in closed)
        {
            if (window.Manual && LimitedSync.For(tenant, app, file) is { } sync && await MayStartAsync("sync", tenant, ct) && await syncer.StartAsync(sync, ct))
            {
                await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.SyncStarted, null, new JsonObject
                {
                    ["reason"] = sync.Reason,
                    ["application"] = sync.Application,
                    ["window"] = window.Reason,
                    ["revisions"] = new JsonArray(sync.Revisions.Select(r => (JsonNode?)r).ToArray()),
                }, ct);
                logger.LogWarning("observer: sync of {Application} started in a closed window, for a {Reason}", sync.Application, sync.Reason);
            }
        }
        return true;
    }

    /// <summary>
    /// Null when no window is in the way: nothing to apply, a sync that runs, or an open window. The
    /// Application does not say that a window stopped it, so the windows of its project are evaluated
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
        var windows = await cluster.SyncWindowsAsync(app.Project!, ct);
        var now = clock.GetUtcNow();
        return windows.CanSync(app, manual: false, now)
            ? null
            : new ClosedWindow($"a sync window of project {app.Project} is closed for {app.Name}", windows.CanSync(app, manual: true, now));
    }

    /// <summary>
    /// Both Applications of a tenant are to have the same windows. Where they do not, the closed one still holds a tenant
    /// that is being opened, but a release goes into the product's Application whenever that one is open, and a ready
    /// tenant is never held. So this is the only thing that tells it: once for each tenant, and again if it comes back.
    /// </summary>
    private async Task CompareWindowsAsync(CancellationToken ct)
    {
        if (!options.ProductApart)
        {
            return;
        }
        var (ofTenants, ofProducts) = (await cluster.SyncWindowsAsync(options.Project, ct), await cluster.SyncWindowsAsync(options.ProductsProject, ct));
        var apart = (await cluster.ProductApplicationsAsync(ct)).ToDictionary(a => a.Name, StringComparer.Ordinal);
        var differ = (await cluster.TenantApplicationsAsync(ct))
            .Where(platform => apart.TryGetValue($"{platform.Name}--product", out var product) && !ofTenants.SameFor(platform, ofProducts, product))
            .Select(platform => platform.Name).Order(StringComparer.Ordinal).ToList();
        if (differ.Except(_windowsDiffer).ToList() is { Count: > 0 } now)
        {
            logger.LogWarning("observer: the sync windows of the projects {Tenants} and {Products} differ for {Applications}: a release may run while the other project's window is closed. "
                + "A window names both Applications of a tenant, tenant-<id> and tenant-<id>--product, in both projects",
                options.Project, options.ProductsProject, string.Join(", ", now.Take(20)) + (now.Count > 20 ? $" and {now.Count - 20} more" : ""));
        }
        _windowsDiffer = differ;
    }

    /// <summary>The product of every tenant that has an Application, and a warning, once, for a ready tenant without one for too long.</summary>
    private async Task ObserveProductsAsync(IReadOnlyList<Tenant> tenants, CancellationToken ct)
    {
        var apps = (options.ProductApart ? await cluster.ProductApplicationsAsync(ct) : await cluster.TenantApplicationsAsync(ct)).ToDictionary(a => a.Name, StringComparer.Ordinal);
        var seen = new Dictionary<string, ProductView>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            if (tenant.State == TenantStates.Deleted || apps.GetValueOrDefault(options.ProductApart ? ArgoOwner.ProductOf(tenant.Id) : ArgoOwner.ApplicationOf(tenant.Id)) is not { Product: { } product } app)
            {
                continue;
            }
            var placeholder = product.Chart == options.PlaceholderChart;
            var since = tenant.UpdatedAt > product.DeployedAt ? tenant.UpdatedAt : product.DeployedAt;
            var overdue = placeholder && tenant.State == TenantStates.Ready
                && clock.GetUtcNow() - since >= TimeSpan.FromMinutes(options.PlaceholderAfterMinutes);
            seen[tenant.Id] = new ProductView(product.Chart, placeholder, product.DeployedAt, overdue) { Applied = ObserverRules.WhyNotSettled(app) is null && app.WantedChart == product.Chart };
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
        var parts = await PartsAsync(tenant, ct);
        var jobs = await cluster.ProvisioningJobsAsync(tenant.Id, ct);
        var job = ObserverRules.JobOf(spec, jobs);
        if (tenant.MovePhase == MovePhases.Close)
        {
            await ObserveCloseAsync(tenant, spec, parts, jobs, ct);
            return;
        }
        // The one place where the platform's part counts alone: the product waits for exactly that.
        var seen = tenant.ProductWaits ? ObserverRules.EvaluatePlatform(tenant, spec, parts.Platform, jobs, parts.PlatformFile) : ObserverRules.Evaluate(tenant, spec, parts, jobs);

        if (seen.Kind == ObservationKind.Applied && tenant.ProductWaits)
        {
            // One event for each opening, because the write is bound to the row as read. The scripts of a move read the generation there.
            var detail = Detail(seen, parts, job);
            detail["generation"] = tenant.Generation;
            if (await store.OpenProductAsync(tenant, detail, ct))
            {
                logger.LogInformation("observer: {Tenant}: the platform's part is applied, its product may start ({Reason})", tenant.Id, seen.Reason);
            }
            return;
        }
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
            if (await store.TransitionAsync(tenant, state, phase, kind, outbox, null, Detail(seen, parts, job), ct))
            {
                logger.LogInformation("observer: {Tenant} {Event} ({Reason})", tenant.Id, kind, seen.Reason);
            }
            return;
        }
        if (tenant.State == TenantStates.Failed)
        {
            return;
        }
        if (seen.Kind == ObservationKind.Pending && await WaitForWindowAsync(tenant, parts, ct))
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

    /// <summary>
    /// The first phase of a tier change: the door is shut, and only now the service asks whether a product is behind it.
    /// A release that was in Git before may be seen late, so "applied at the placeholder" is not enough: the comparison has
    /// to be later than the file by more than Argo CD keeps what it read of the releases. Whatever else shows ends the
    /// change here, where nothing was frozen: another chart, a failed sync, or half an hour, in which closed windows do not count.
    /// </summary>
    private async Task ObserveCloseAsync(Tenant tenant, TenantSpec spec, TenantParts parts, IReadOnlyList<JobState> jobs, CancellationToken ct)
    {
        var seen = ObserverRules.Evaluate(tenant, spec, parts, jobs);
        var against = TenantParts.WhyAProduct(parts.Product, options.PlaceholderChart)
            ?? (seen.Kind == ObservationKind.Failed ? seen.Reason : ObserverRules.WhySyncFailed(tenant, parts.Product));
        if (against is null)
        {
            var waits = seen.Kind != ObservationKind.Applied ? seen.Reason
                : !parts.IsOnThePlaceholder(options.PlaceholderChart) ? "nobody can tell which product chart was compared"
                : await WhyTooEarlyAsync(tenant, parts.Product!, ct);
            if (waits is null)
            {
                var ring = Rings.AfterTierChange(tenant.Class, Tiers.Premium, tenant.Ring);
                if (await store.StartCopyAsync(tenant, Tiers.Premium, ring, Detail(seen, parts, ObserverRules.JobOf(spec, jobs)), ct))
                {
                    logger.LogInformation("observer: {Tenant} has no product: its tier change goes on to the copy", tenant.Id);
                }
                return;
            }
            if (await WaitForWindowAsync(tenant, parts, ct) || clock.GetUtcNow() - tenant.UpdatedAt < Deadline)
            {
                return;
            }
            against = $"not applied {options.FailedAfterMinutes} minutes after the change: {waits}";
        }
        if (await store.CallOffTierChangeAsync(tenant, against, ct))
        {
            logger.LogWarning("observer: the tier change of {Tenant} is called off, and nothing of it was begun: {Reason}", tenant.Id, against);
        }
    }

    /// <summary>Counted from the newest commit of the file in this phase, also one that brought it back. Null when the comparison is late enough.</summary>
    private async Task<string?> WhyTooEarlyAsync(Tenant tenant, ApplicationState product, CancellationToken ct)
    {
        var written = (await store.EventsAsync(tenant.Id, ct)).Where(e => e.Generation == tenant.Generation).Reverse()
            .TakeWhile(e => e.Kind != EventKinds.ChangeTier).FirstOrDefault(e => e.Kind is EventKinds.Committed or EventKinds.Restored);
        if (written is null)
        {
            return "the commit that holds the product back is not recorded yet";
        }
        var from = written.At.AddSeconds(options.CloseSettleSeconds);
        return product.ReconciledAt > from ? null : $"{product.Name} was compared {product.ReconciledAt:O}, and a release that was in Git before the door was shut may be seen until {from:O}";
    }

    private async Task ObserveDeletionAsync(Tenant tenant, CancellationToken ct)
    {
        var events = (await store.EventsAsync(tenant.Id, ct)).Where(e => e.Generation == tenant.Generation).ToList();
        var name = $"tenant-{tenant.Id}";
        string[] applications = options.ProductApart ? [ArgoOwner.ApplicationOf(tenant.Id), ArgoOwner.ProductOf(tenant.Id)] : [ArgoOwner.ApplicationOf(tenant.Id)];
        // A purge may start twice in one generation: held after a disaster, then confirmed. What was
        // verified and removed before the last start is not this purge's.
        var thisPurge = events.Skip(events.FindLastIndex(e => e.Kind == EventKinds.PurgeStarted) + 1).ToList();
        var purge = thisPurge.LastOrDefault(e => e.Kind == EventKinds.PurgeVerified);
        long purgeId;
        if (purge is null)
        {
            var parts = await PartsAsync(tenant, ct);
            var spec = OutboxProcessor.SpecOf(tenant);
            var jobs = await cluster.ProvisioningJobsAsync(tenant.Id, ct);
            var seen = ObserverRules.Evaluate(tenant, spec, parts, jobs);
            var job = ObserverRules.JobOf(spec, jobs);
            if (seen.Kind != ObservationKind.Applied)
            {
                if (events.LastOrDefault(e => e.Kind == EventKinds.PurgeStarted) is { } begun && IsLate(begun))
                {
                    await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.DeletionLate, null, new JsonObject { ["reason"] = $"the purge is not applied: {seen.Reason}" }, ct);
                    logger.LogWarning("observer: {Tenant}: {Minutes} minutes after its purge started it is not applied: {Reason}", tenant.Id, options.DeletionLateMinutes, seen.Reason);
                }
                await WaitForWindowAsync(tenant, parts, ct);
                return;
            }
            purgeId = await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.PurgeVerified, null, Detail(seen, parts, job), ct);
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

        // An Application of that name in another project keeps the name too, so here the project is not asked.
        var left = new List<string>();
        foreach (var application in applications)
        {
            if (await cluster.GetApplicationAsync(application, ct) is not null)
            {
                left.Add($"Application {application}");
            }
        }
        if (await cluster.NamespaceExistsAsync(name, ct))
        {
            left.Add($"namespace {name}");
        }
        if (left.Count > 0)
        {
            if (IsLate(removed))
            {
                await store.RecordEventAsync(tenant.Id, tenant.Generation, EventKinds.DeletionLate, null, new JsonObject { ["left"] = new JsonArray(left.Select(l => (JsonNode?)l).ToArray()) }, ct);
                logger.LogWarning("observer: {Tenant}: {Minutes} minutes after its file was removed there is still {Left}", tenant.Id, options.DeletionLateMinutes, string.Join(", ", left));
            }
            return;
        }
        var volumes = await cluster.VolumesClaimedInAsync(name, ct);
        if (volumes.Count > 0)
        {
            logger.LogInformation("observer: {Tenant} waits for the explicit purge of {Count} retained volume(s)", tenant.Id, volumes.Count);
            return;
        }

        // Each of the two waits, for the purge and then for the Applications, is reported once, from its own beginning.
        bool IsLate(TenantEvent from) => clock.GetUtcNow() - from.At >= TimeSpan.FromMinutes(options.DeletionLateMinutes) && !events.Any(e => e.Kind == EventKinds.DeletionLate && e.Id > from.Id);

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
            ["verified"] = new JsonArray([.. applications.Select(a => (JsonNode?)$"Application {a} absent"), $"namespace {name} absent", $"no PersistentVolume claimed in {name}"]),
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

    private static JsonObject Detail(Observation seen, TenantParts parts, JobState? job)
    {
        static JsonArray Revisions(ApplicationState? app) => new((app?.SyncRevisions ?? []).Select(r => (JsonNode?)r).ToArray());
        var detail = new JsonObject
        {
            ["reason"] = seen.Reason,
            ["revisions"] = Revisions(parts.Platform),
            ["job"] = job?.Name,
            ["jobUid"] = job?.Uid,
            ["jobCompletedAt"] = job?.CompletedAt?.ToString("O", CultureInfo.InvariantCulture),
        };
        if (parts.Apart)
        {
            detail["productRevisions"] = Revisions(parts.Product);
        }
        return detail;
    }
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

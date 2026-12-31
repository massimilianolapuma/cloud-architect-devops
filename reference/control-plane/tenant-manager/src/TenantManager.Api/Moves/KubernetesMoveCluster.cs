using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;

namespace TenantManager.Api.Moves;

/// <summary>
/// The Jobs of a move as the cluster's API shows them, read with the service's own account: <c>list</c> on Jobs and
/// Pods in the provisioning namespace, <c>get</c> on the tenant's Applications. A Job is believed only if Argo CD made
/// it for the tenant's own Application (<see cref="ArgoOwner"/>), and a result only if it is whole and comes from the one Pod
/// of that Job that succeeded. Whatever else is there is no result.
/// </summary>
public sealed class KubernetesMoveCluster(KubernetesApi api, IClusterReader reader, ITenantRepository repository, ObserverOptions options) : IMoveCluster
{
    public async Task<IReadOnlyList<MoveJob>> JobsAsync(string tenantId, CancellationToken ct)
    {
        var selector = Uri.EscapeDataString($"tenant.cad/id={tenantId}");
        var path = $"namespaces/{options.ProvisioningNamespace}";
        var jobs = await ListAsync($"apis/batch/v1/{path}/jobs?labelSelector={selector}", ct);
        return jobs.Length == 0 ? [] : MoveJobReader.Read(tenantId, options.ProvisioningNamespace, jobs, await ListAsync($"api/v1/{path}/pods?labelSelector={selector}", ct));
    }

    public async Task<string?> BuildAsync(string tenantId, CancellationToken ct) =>
        await TenantParts.ProductAsync(reader, options, tenantId, ct) is { Deleting: false, Product.Chart: var chart } && MoveText.IsHash(chart) ? chart : null;

    public async Task<bool?> OldCopyIsGoneAsync(Tenant tenant, CancellationToken ct) =>
        await IsAppliedAsync(tenant, ct) is not true and var not ? not
            : Succeeded(await JobsAsync(tenant.Id, ct), tenant, MoveJobModes.RemoveCopy);

    public async Task<bool?> ArrivalIsGoneAsync(Tenant tenant, CancellationToken ct)
    {
        if (await IsAppliedAsync(tenant, ct) is not true and var not)
        {
            return not;
        }
        // With a chart in its file there is a database, whose removal comes first (`oldCopy`) and takes the chart out of the file.
        return OutboxProcessor.SpecOf(tenant).OfHubs?.ArrivalChart is null && Succeeded(await JobsAsync(tenant.Id, ct), tenant, MoveJobModes.EndMove);
    }

    private static bool Succeeded(IReadOnlyList<MoveJob> jobs, Tenant tenant, string mode) => jobs.Any(j => j.Tenant == tenant.Id && j.Generation == tenant.Generation && j.Mode == mode && j.Counts);

    /// <summary>Whether Argo CD has made the cluster as the tenant file of this very row says, in both parts. Null without one of the Applications.</summary>
    private async Task<bool?> IsAppliedAsync(Tenant tenant, CancellationToken ct)
    {
        var parts = await TenantParts.ReadAsync(reader, repository, options, tenant.Id, ct);
        // The Jobs of a move are looked at by whoever asks: each waits for one of its own.
        return parts.Platform is null || parts.Product is null ? null
            : ObserverRules.Evaluate(tenant, OutboxProcessor.SpecOf(tenant), parts, []).Kind == ObservationKind.Applied;
    }

    private async Task<JsonElement[]> ListAsync(string path, CancellationToken ct)
    {
        var doc = await api.GetAsync(path, ct) ?? throw new InvalidOperationException($"GET {path}: 404");
        if (ApplicationState.Str(ApplicationState.Child(doc.RootElement, "metadata"), "continue") is { Length: > 0 })
        {
            throw new InvalidOperationException($"GET {path}: only a part of the list");
        }
        return ApplicationState.Child(doc.RootElement, "items") is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().ToArray()
            : throw new InvalidOperationException($"GET {path}: no list");
    }
}

/// <summary>
/// Which Application an object belongs to: the annotation that Argo CD writes over whatever a chart says, on every object
/// that it renders (method <c>annotation</c>). Labels are the chart's, and anybody can write them. The annotation can be
/// copied too, by somebody who may make Jobs in this namespace: that right, and the fence at the API server, are what keeps them out.
/// </summary>
public static class ArgoOwner
{
    public static string ApplicationOf(string tenantId) => $"tenant-{tenantId}";

    /// <summary>The Application in which the source's half of a rehearsal runs.</summary>
    public static string RehearsalOf(string tenantId) => $"tenant-{tenantId}--rehearsal";

    /// <summary>The Application of the product, where it has one of its own. The Jobs of <c>provisioning</c> are all the platform's.</summary>
    public static string ProductOf(string tenantId) => $"tenant-{tenantId}--product";

    public static bool Made(string application, JsonElement job, string ns)
    {
        var metadata = ApplicationState.Child(job, "metadata");
        return ApplicationState.Str(metadata, "namespace") == ns && ApplicationState.Str(metadata, "name") is { Length: > 0 } name
            && ApplicationState.Str(ApplicationState.Child(metadata, "annotations"), "argocd.argoproj.io/tracking-id") == $"{application}:batch/Job:{ns}/{name}";
    }
}

/// <summary>Reads Jobs and Pods, as the API lists them, into <see cref="MoveJob"/>s.</summary>
public static class MoveJobReader
{
    private static readonly JsonSerializerOptions Form = new(JsonSerializerDefaults.Web)
    {
        // The one line that the provisioner writes, with these names. Something else is not read halfway.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict,
    };

    public static IReadOnlyList<MoveJob> Read(string tenantId, string ns, IReadOnlyList<JsonElement> jobs, IReadOnlyList<JsonElement> pods) =>
        jobs.Select(job => ReadOne(tenantId, ns, job, pods)).OfType<MoveJob>().ToList();

    private static MoveJob? ReadOne(string tenantId, string ns, JsonElement job, IReadOnlyList<JsonElement> pods)
    {
        var state = JobState.Parse(job);
        string? Label(string name) => state.Labels.GetValueOrDefault($"tenant.cad/{name}");
        var metadata = ApplicationState.Child(job, "metadata");
        // A Job that is being deleted is of a state that is over, or is made again.
        if (Label("id") != tenantId || state.Uid.Length == 0 || ApplicationState.Child(metadata, "deletionTimestamp").ValueKind != JsonValueKind.Undefined || ModeOf(job, Label) is not var (mode, number)
            || !ArgoOwner.Made(mode == MoveJobModes.Rehearsal ? ArgoOwner.RehearsalOf(tenantId) : ArgoOwner.ApplicationOf(tenantId), job, ns))
        {
            return null;
        }
        var succeeded = state is { Succeeded: true, Failed: false };
        return new MoveJob(state.Name, tenantId, Number(Label("generation")), mode, number, succeeded, ResultOf(state, succeeded, pods));
    }

    /// <summary>Which run it is, and of which stop or rehearsal. Null for the other Jobs of a tenant.</summary>
    private static (string Mode, int? Number)? ModeOf(JsonElement job, Func<string, string?> label)
    {
        switch (label("mode"), label("rehearsal"), label("stop"))
        {
            case ("pair", null, null):
                return (MoveJobModes.Pair, null);
            case ("out", null, { } stop):
                return (MoveJobModes.Out, Number(stop));
            case ("erasures", null, { } stop):
                return (MoveJobModes.Erasures, Number(stop));
            case ("in", null, { } stop):
                return (MoveJobModes.In, Number(stop));
            case ("rehearsal", { } run, null):
                return (MoveJobModes.Rehearsal, Number(run));
            // The chart writes `in` with the label of a rehearsal; the name of the run is `rehearsal-in`.
            case ("rehearsal-in" or "in", { } run, null):
                return (MoveJobModes.RehearsalIn, Number(run));
            case (not null, _, _):
                return null;
        }
        if (JobState.Parse(job).Labels.GetValueOrDefault("app.kubernetes.io/component") != "provision")
        {
            return null;
        }
        // The provisioning Job has no label for what it does in a move. What it was started with cannot change.
        var args = ApplicationState.Items(ApplicationState.Child(ApplicationState.Child(ApplicationState.Child(job, "spec"), "template"), "spec"), "containers") is [var only]
            ? ApplicationState.Items(only, "args").Select(a => a.ValueKind == JsonValueKind.String ? a.GetString()! : "").ToArray() : [];
        string? Arg(string name) => Array.IndexOf(args, name) is var at and >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        return (Arg("--mode"), Arg("--move-state")) switch
        {
            ("provision", "accepted") => (MoveJobModes.Accepted, null),
            ("end-move", "refused") => (MoveJobModes.EndMove, null),
            ("deprovision", _) when Arg("--keep-key") == "true" => (MoveJobModes.RemoveCopy, null),
            _ => null,
        };
    }

    /// <summary>
    /// Of a Job that succeeded: what its one Pod that succeeded said. Of one that did not: only why, from the last Pod that failed.
    /// Kubernetes cuts a message at 4096 bytes, and a cut line is not JSON.
    /// </summary>
    private static MoveJobResult? ResultOf(JobState job, bool succeeded, IReadOnlyList<JsonElement> pods)
    {
        var ended = pods.Where(p => IsOf(p, job)).Select(EndOf).OfType<(int Code, DateTimeOffset At, string? Message)>().ToList();
        if (succeeded)
        {
            return ended.Where(e => e.Code == 0).ToList() is [var one] ? Parse(one.Message) : null;
        }
        return ended.Where(e => e.Code != 0).OrderBy(e => e.At).Select(e => Parse(e.Message)?.Refused).LastOrDefault() is { Length: > 0 } why ? new MoveJobResult(Refused: why) : null;
    }

    private static bool IsOf(JsonElement pod, JobState job) =>
        ApplicationState.Items(ApplicationState.Child(pod, "metadata"), "ownerReferences").Any(o => ApplicationState.Str(o, "kind") == "Job" && ApplicationState.Str(o, "apiVersion") == "batch/v1"
            && ApplicationState.Str(o, "uid") == job.Uid && ApplicationState.Str(o, "name") == job.Name && ApplicationState.Child(o, "controller").ValueKind == JsonValueKind.True);

    private static (int, DateTimeOffset, string?)? EndOf(JsonElement pod)
    {
        if (ApplicationState.Items(ApplicationState.Child(pod, "status"), "containerStatuses") is not [var container])
        {
            return null;
        }
        var end = ApplicationState.Child(ApplicationState.Child(container, "state"), "terminated");
        return ApplicationState.Child(end, "exitCode") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var exit)
            ? (exit, ApplicationState.Time(end, "finishedAt") ?? DateTimeOffset.MinValue, ApplicationState.Str(end, "message")) : null;
    }

    private static MoveJobResult? Parse(string? message)
    {
        if (string.IsNullOrEmpty(message) || message.TrimEnd('\n').Contains('\n'))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<MoveJobResult>(message, Form);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? Number(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && n.ToString(CultureInfo.InvariantCulture) == text ? n : null;
}

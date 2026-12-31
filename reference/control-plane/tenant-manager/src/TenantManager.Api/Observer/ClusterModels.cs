using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TenantManager.Api.Observer;

/// <summary>The product chart that a tenant has, by digest, and since when.</summary>
public sealed record ProductDeployment(string Chart, DateTimeOffset DeployedAt);

/// <summary>
/// What the observer reads from a tenant's Argo CD Application (design D7, PC7). Revisions are per
/// source, in the order of the ApplicationSet; the sources that matter are found by name: the
/// tenants repository by its <c>ref</c>, the product chart by its release name.
/// </summary>
public sealed record ApplicationState(
    DateTimeOffset CreatedAt,
    bool Deleting,
    string? SyncStatus,
    IReadOnlyList<string> SyncRevisions,
    string? Health,
    string? OperationPhase,
    DateTimeOffset? OperationFinishedAt,
    IReadOnlyList<string> OperationRevisions,
    string? OperationMessage)
{
    /// <summary>What Argo CD v3.6.7 writes on an operation that a window stops (controller/sync.go).</summary>
    private const string BlockedMessage = "Sync operation blocked by sync window";

    public string Name { get; init; } = "";

    public string? ResourceVersion { get; init; }

    public string? Project { get; init; }

    public string? DestinationName { get; init; }

    public string? DestinationServer { get; init; }

    public string? DestinationNamespace { get; init; }

    public IReadOnlyList<string> SyncOptions { get; init; } = [];

    /// <summary><c>spec.syncPolicy.retry</c>, as it is.</summary>
    public JsonObject? Retry { get; init; }

    /// <summary>An operation was asked for and Argo CD has not taken it yet.</summary>
    public bool OperationRequested { get; init; }

    /// <summary>The commit of the tenants repository that Argo CD compared last.</summary>
    public string? TenantsRevision { get; init; }

    /// <summary>
    /// The product chart that was compared while the Application is <c>Synced</c>; otherwise the one of the last sync that
    /// succeeded. An Application that renders nothing, or that took over living objects, is in sync without a sync and has no history.
    /// </summary>
    public ProductDeployment? Product { get; init; }

    /// <summary>The product chart that the Application is to have, by digest: the one in its spec.</summary>
    public string? WantedChart { get; init; }

    /// <summary>
    /// Argo CD could not compare, or finds the Application itself wrong. The rest of the status then stays as it was, also
    /// <c>Synced</c> and <c>Healthy</c> (seen in T9 on 2026-12-26), so nothing else tells it.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>When Argo CD compared last. It does not move while a source cannot be read.</summary>
    public DateTimeOffset? ReconciledAt { get; init; }

    public bool OperationRunning => OperationRequested || OperationPhase is "Running" or "Terminating";

    /// <summary>A sync that began before the window closed: it stays as it is until the window opens.</summary>
    public bool BlockedByWindow => OperationPhase == "Running" && OperationMessage?.StartsWith(BlockedMessage, StringComparison.Ordinal) == true;

    public static ApplicationState Parse(JsonElement app)
    {
        var metadata = app.GetProperty("metadata");
        var status = app.TryGetProperty("status", out var st) ? st : default;
        var sync = Child(status, "sync");
        var operation = Child(status, "operationState");
        var spec = Child(app, "spec");
        var destination = Child(spec, "destination");
        var policy = Child(spec, "syncPolicy");
        // The revisions are those of the sources that were compared; the spec may have others by now.
        var compared = Items(Child(sync, "comparedTo"), "sources");
        var created = Time(metadata, "creationTimestamp") ?? DateTimeOffset.MinValue;
        static bool IsProduct(JsonElement source) => Str(Child(source, "helm"), "releaseName") == "product";
        var synced = Items(status, "history").LastOrDefault() is { ValueKind: JsonValueKind.Object } last && RevisionOf(Revisions(last), Items(last, "sources"), IsProduct) is { } chart
            ? new ProductDeployment(chart, Time(last, "deployedAt") ?? DateTimeOffset.MinValue)
            : null;
        var inSync = Str(sync, "status") == "Synced" ? RevisionOf(Revisions(sync), compared, IsProduct) : null;
        return new ApplicationState(
            created,
            metadata.TryGetProperty("deletionTimestamp", out _),
            Str(sync, "status"),
            Revisions(sync),
            Str(Child(status, "health"), "status"),
            Str(operation, "phase"),
            Time(operation, "finishedAt"),
            Revisions(Child(Child(operation, "operation"), "sync")),
            Str(operation, "message"))
        {
            Name = Str(metadata, "name") ?? "",
            ResourceVersion = Str(metadata, "resourceVersion"),
            Project = Str(spec, "project"),
            DestinationName = Str(destination, "name"),
            DestinationServer = Str(destination, "server"),
            DestinationNamespace = Str(destination, "namespace"),
            SyncOptions = Items(policy, "syncOptions").Select(o => o.GetString() ?? "").ToArray(),
            Retry = Child(policy, "retry") is { ValueKind: JsonValueKind.Object } retry ? JsonNode.Parse(retry.GetRawText())!.AsObject() : null,
            OperationRequested = Child(app, "operation").ValueKind == JsonValueKind.Object,
            TenantsRevision = RevisionOf(Revisions(sync), compared.Length > 0 ? compared : Items(spec, "sources"), s => Str(s, "ref") == "tenants"),
            Product = inSync is null || inSync == synced?.Chart ? synced : new ProductDeployment(inSync, created),
            WantedChart = Items(spec, "sources").Where(IsProduct).Select(s => Str(s, "targetRevision")).FirstOrDefault(),
            Error = Items(status, "conditions").Where(c => Str(c, "type") is "ComparisonError" or "InvalidSpecError").Select(c => $"{Str(c, "type")}: {Str(c, "message")}").FirstOrDefault(),
            ReconciledAt = Time(status, "reconciledAt"),
        };
    }

    public static IReadOnlyList<ApplicationState> ParseList(JsonElement list) => Items(list, "items").Select(Parse).ToList();

    private static string? RevisionOf(string[] revisions, JsonElement[] sources, Func<JsonElement, bool> wanted)
    {
        var at = Array.FindIndex(sources, s => wanted(s));
        return at >= 0 && at < revisions.Length && sources.Length == revisions.Length ? revisions[at] : null;
    }

    internal static JsonElement[] Items(JsonElement e, string name) =>
        Child(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToArray() : [];

    internal static JsonElement Child(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var c) ? c : default;

    internal static string? Str(JsonElement e, string name) =>
        Child(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    internal static DateTimeOffset? Time(JsonElement e, string name) =>
        Str(e, name) is { } s ? DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null;

    private static string[] Revisions(JsonElement e)
    {
        if (Child(e, "revisions") is { ValueKind: JsonValueKind.Array } many)
        {
            return many.EnumerateArray().Select(r => r.GetString() ?? "").ToArray();
        }
        return Str(e, "revision") is { } one ? [one] : [];
    }
}

/// <summary>
/// The provisioning Job of a tenant (namespace <c>provisioning</c>, read-only). Its labels
/// name the tenant file it was rendered from; its completion is the Job's own verdict on
/// its postconditions: it exits 0 only when every one holds.
/// </summary>
public sealed record JobState(
    string Name,
    string Uid,
    IReadOnlyDictionary<string, string> Labels,
    bool Succeeded,
    bool Failed,
    DateTimeOffset? CompletedAt)
{
    public static IReadOnlyList<JobState> ParseList(JsonElement list) =>
        list.GetProperty("items").EnumerateArray().Select(Parse).ToList();

    public static JobState Parse(JsonElement job)
    {
        var metadata = job.GetProperty("metadata");
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ApplicationState.Child(metadata, "labels") is { ValueKind: JsonValueKind.Object } l)
        {
            foreach (var p in l.EnumerateObject())
            {
                labels[p.Name] = p.Value.GetString() ?? "";
            }
        }
        var status = ApplicationState.Child(job, "status");
        bool Condition(string type) =>
            ApplicationState.Child(status, "conditions") is { ValueKind: JsonValueKind.Array } conditions
            && conditions.EnumerateArray().Any(c => ApplicationState.Str(c, "type") == type && ApplicationState.Str(c, "status") == "True");
        return new JobState(
            ApplicationState.Str(metadata, "name") ?? "",
            ApplicationState.Str(metadata, "uid") ?? "",
            labels,
            Condition("Complete"),
            Condition("Failed"),
            ApplicationState.Time(status, "completionTime"));
    }
}

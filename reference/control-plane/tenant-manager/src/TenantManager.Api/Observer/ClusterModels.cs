using System.Globalization;
using System.Text.Json;

namespace TenantManager.Api.Observer;

/// <summary>
/// What the observer reads from a tenant's Argo CD Application (read-only, design D7, PC7).
/// Revisions are per source: in the proof the platform repository first, then the tenants
/// repository.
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
    public static ApplicationState Parse(JsonElement app)
    {
        var metadata = app.GetProperty("metadata");
        var status = app.TryGetProperty("status", out var st) ? st : default;
        var sync = Child(status, "sync");
        var operation = Child(status, "operationState");
        return new ApplicationState(
            Time(metadata, "creationTimestamp") ?? DateTimeOffset.MinValue,
            metadata.TryGetProperty("deletionTimestamp", out _),
            Str(sync, "status"),
            Revisions(sync),
            Str(Child(status, "health"), "status"),
            Str(operation, "phase"),
            Time(operation, "finishedAt"),
            Revisions(Child(Child(operation, "operation"), "sync")),
            Str(operation, "message"));
    }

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

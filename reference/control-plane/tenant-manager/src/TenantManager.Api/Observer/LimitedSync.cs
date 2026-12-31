using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Observer;

/// <summary>
/// A sync that the service may start (PG-D11 of ADR 0012), and the only way to ask for one:
/// <see cref="For"/> is the limit. It answers for a tenant that is being suspended or purged and for
/// no other, so a resume, a tier change, an onboarding and a release cannot start a sync. The
/// Kubernetes right does not know this limit: see the README, "What the right to start a sync allows".
/// <para>
/// A sync applies every source, a waiting release included. That is harmless only while the tenant is
/// not active, because then no workload and no migration is rendered. So the sync names the revisions
/// that Argo CD has already compared, and the tenant's file at that revision must be the suspended (or
/// purged) one: with a file that Argo CD has not read yet, the release would run outside its window.
/// </para>
/// </summary>
public sealed record LimitedSync
{
    private LimitedSync()
    {
    }

    public required string Application { get; init; }

    /// <summary><c>suspension</c> or <c>purge</c>.</summary>
    public required string Reason { get; init; }

    /// <summary>The compared revisions, one per source.</summary>
    public required IReadOnlyList<string> Revisions { get; init; }

    /// <summary>The merge patch on the Application: the version that was read, and the operation.</summary>
    public required JsonObject Patch { get; init; }

    public static LimitedSync? For(Tenant tenant, ApplicationState app, string? fileAtRevision)
    {
        var reason = tenant.State switch
        {
            TenantStates.Suspended when tenant.SuspensionAppliedAt is null => "suspension",
            TenantStates.Deleting => "purge",
            _ => null,
        };
        if (reason is null || app.SyncStatus != "OutOfSync" || app.OperationRunning || app.Deleting
            || app.SyncRevisions.Count == 0 || app.ResourceVersion is null
            || fileAtRevision is null || fileAtRevision != GitCliWriter.Render(OutboxProcessor.SpecOf(tenant)))
        {
            return null;
        }
        var retry = app.Retry?.DeepClone().AsObject();
        // A retry repeats these revisions: with `refresh` it would take the newest, which may be a resume.
        retry?.Remove("refresh");
        var operation = new JsonObject
        {
            ["initiatedBy"] = new JsonObject { ["username"] = "tenant-manager" },
            ["info"] = new JsonArray(new JsonObject { ["name"] = "Reason", ["value"] = $"{reason} of tenant {tenant.Id} in a closed window" }),
            ["sync"] = new JsonObject
            {
                ["prune"] = true,
                ["revisions"] = Strings(app.SyncRevisions),
                ["syncOptions"] = Strings(app.SyncOptions),
            },
        };
        if (retry is not null)
        {
            operation["retry"] = retry;
        }
        return new LimitedSync
        {
            Application = app.Name,
            Reason = reason,
            Revisions = app.SyncRevisions,
            // With the version, the API server refuses the patch if anything changed since the read.
            Patch = new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = app.ResourceVersion }, ["operation"] = operation },
        };
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)v).ToArray());
}

/// <summary>Starts the sync of a suspension or a purge. It takes nothing else.</summary>
public interface IApplicationSyncer
{
    /// <summary>False when the Application changed since it was read: the next round looks again.</summary>
    Task<bool> StartAsync(LimitedSync sync, CancellationToken ct);
}

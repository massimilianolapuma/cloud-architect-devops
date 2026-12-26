namespace TenantManager.Api.GitOps;

/// <summary>A tenant file the reconciler wrote back, and the commit.</summary>
public sealed record RestoredFile(string TenantId, string Commit, string Reason);

/// <summary>
/// One round of the reconciler (design D3). <paramref name="OrphanFiles"/> are files of the
/// repository without a live registry row: reported for a person to decide, never removed.
/// <paramref name="Differing"/> are live tenants whose file is missing or differs.
/// <paramref name="Blocked"/> says why nothing was written in this round, if so.
/// </summary>
public sealed record ReconciliationReport(
    DateTimeOffset At,
    string? Head,
    bool HeadSignedByService,
    IReadOnlyList<string> OrphanFiles,
    IReadOnlyList<string> Differing,
    IReadOnlyList<RestoredFile> Restored,
    string? Blocked);

/// <summary>The last report, for <c>GET /reconciliation</c>.</summary>
public sealed class ReconciliationStatus
{
    private ReconciliationReport? _last;

    public ReconciliationReport? Last => Volatile.Read(ref _last);

    public void Publish(ReconciliationReport report) => Volatile.Write(ref _last, report);
}

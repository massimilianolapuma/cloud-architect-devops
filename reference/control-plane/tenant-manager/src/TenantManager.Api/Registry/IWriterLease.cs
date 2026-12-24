using TenantManager.Api.GitOps;

namespace TenantManager.Api.Registry;

/// <summary>
/// What an instance in normal mode holds while it may write to Git. Several instances hold it together, at a
/// rolling update; the recovery command needs to be alone, and gets it only when none does.
/// </summary>
public interface IWriterLease
{
    /// <summary>
    /// Takes it if it is not held yet, or was lost with its connection. The number changes every time it is
    /// taken. Null: a recovery command runs, nothing is written now.
    /// </summary>
    Task<int?> TermAsync(CancellationToken ct);
}

/// <summary>
/// What every worker passes before a round. While the lease was gone a recovery may have run or the registry may
/// have been restored: what the timeline had found before counts no more.
/// </summary>
public sealed class WriterGate(IWriterLease lease, RepositoryTimeline timeline, ILogger<WriterGate> logger)
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private int? _term;

    public async Task<bool> MayWorkAsync(string worker, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            int? term = null;
            try
            {
                term = await lease.TermAsync(ct);
            }
            finally
            {
                if (term is null || term != _term)
                {
                    timeline.Doubt(term is null ? "the lock of the writers is not held" : "the registry was not compared with the tenants repository yet since the lock of the writers was taken");
                }
                _term = term;
            }
            if (term is null)
            {
                logger.LogWarning("{Worker}: a recovery command holds the registry: nothing is done this round", worker);
            }
            return term is not null;
        }
        finally
        {
            _one.Release();
        }
    }
}

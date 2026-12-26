namespace TenantManager.Api.Registry;

/// <summary>
/// What an instance in normal mode holds while it may write to Git. Several instances hold it together, at a
/// rolling update; the recovery command needs to be alone, and gets it only when none does.
/// </summary>
public interface IWriterLease
{
    /// <summary>Takes it if it is not held yet, or was lost with its connection. False: a recovery command runs, nothing is written now.</summary>
    Task<bool> HeldAsync(CancellationToken ct);
}

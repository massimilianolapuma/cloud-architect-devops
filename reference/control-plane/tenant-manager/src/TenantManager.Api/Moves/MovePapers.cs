namespace TenantManager.Api.Moves;

/// <summary>
/// The signed files of this hub's own records, a second time, in the registry. A record that was signed and never handed over is
/// nowhere else: if the store comes back older, only the registry can still say it. Kept once the store has it, and never taken away:
/// for `taken` and `refused` no answer ever comes that would show that the other hub has it.
/// </summary>
public interface IMovePapers
{
    /// <summary>Keeps the file under its name. The same again is no error, and another one never takes its place.</summary>
    Task KeepAsync(string name, string file, CancellationToken ct);
}

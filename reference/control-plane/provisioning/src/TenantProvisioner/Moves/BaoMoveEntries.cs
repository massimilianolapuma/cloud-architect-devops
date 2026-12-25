namespace TenantProvisioner.Moves;

/// <summary>
/// The entry of a stop at <c>secret/moves/tenant-&lt;id&gt;</c>, a path that the tenant's own sign-in does not reach.
/// Every write names the version that it replaces, so a late Job is stopped by the request itself, and not only by the
/// policy that lets it update and not create.
/// </summary>
public sealed class BaoMoveEntries(OpenBaoClient bao, string mount, string tenant) : IMoveEntryStore
{
    private readonly string _data = $"{mount}/data/{MoveNames.PasswordEntry(tenant)}";

    public async Task<MoveEntry?> ReadAsync(CancellationToken ct)
    {
        if (await bao.ReadAsync(_data, ct) is not { } answer)
        {
            return null;
        }
        var data = answer.GetProperty("data").GetProperty("data");
        return new MoveEntry(data.GetProperty("stop").GetInt64(), data.TryGetProperty("password", out var p) ? p.GetString() : null,
            answer.GetProperty("data").GetProperty("metadata").GetProperty("version").GetInt32());
    }

    public Task CreateAsync(long stop, CancellationToken ct) =>
        bao.WriteAsync(_data, new { options = new { cas = 0 }, data = new { stop } }, ct);

    public async Task UpdateAsync(MoveEntry entry, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(entry.Version, 1); // 0 would create it
        await bao.WriteAsync(_data, new { options = new { cas = entry.Version }, data = new { stop = entry.Stop, password = entry.Password } }, ct);
    }

    public Task DeleteAsync(CancellationToken ct) => bao.DeleteAsync($"{mount}/metadata/{MoveNames.PasswordEntry(tenant)}", ct);
}

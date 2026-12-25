using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Moves;

/// <summary>
/// The head of the record store that this registry saw last. A store that does not have it any more came back from an
/// older copy: then a record is missing, and no list of names shows which.
/// </summary>
public interface IRecordStoreHeads
{
    Task<string?> LastAsync(CancellationToken ct);

    /// <summary>From <paramref name="before"/>, as read, to <paramref name="now"/>. Another instance may have been faster: then nothing is written.</summary>
    Task SawAsync(string? before, string now, CancellationToken ct);
}

/// <summary>
/// The third witness before anything is written. Registry and tenants repository can come back together, from before a
/// departure: then their heads agree, and the tenant would be opened here while it lives at the other hub. The record store is
/// outside of both, so it is asked whether it knows more of any tenant than its row, or less.
/// </summary>
public sealed class MoveGuard(ITenantRegistry registry, IRecordStoreHeads? heads = null, IRecordStore? store = null, MoveBook? book = null)
{
    private const string Stop = "Nothing is written, signed or opened, and no sync or purge is started. Stop this instance, start it with Recovery:Enabled, and compare";

    private sealed record Seen(string Head, MovesRead Moves, IReadOnlyDictionary<string, MoveState> States);

    /// <summary>The records only grow, and this hub alone writes them. So what was read once stays true while the store cannot be reached.</summary>
    private volatile Seen? _seen;

    /// <summary>Why nothing may be written now; null when the store and the registry fit.</summary>
    public async Task<string?> WhyNotAsync(CancellationToken ct)
    {
        var rows = await registry.ListAsync(ct);
        if (store is null || book is null)
        {
            // Without settings nobody asks a store. Whether there should be one only the registry can still say.
            var moved = rows.Where(r => r.HubMove is not null || TenantStates.IsOfMove(r.State)).Select(r => r.Id).ToList();
            return moved.Count > 0 ? $"{Some(moved)}: this hub has taken part in moves, and no record store is configured (Moves:Hub). {Stop}"
                : heads is not null && await heads.LastAsync(ct) is { } last ? $"this registry has seen a record store, at {last}, and none is configured (Moves:Hub). {Stop}"
                : null;
        }
        Seen seen;
        try
        {
            var head = await store.HeadAsync(ct);
            seen = _seen is { } before && before.Head == head ? before : await ReadAsync(head, ct);
            _seen = seen;
        }
        catch (RecordStoreException e) when (e.Unreachable && _seen is not null)
        {
            seen = _seen;
        }
        catch (Exception e) when (e is RecordStoreException or MoveRefusedException)
        {
            return $"{e.Message}. {Stop}";
        }
        var byId = rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var lacks = rows.Select(r => MoveWitness.Lacks(r, seen.Moves) is { } why ? $"{r.Id}: {why}" : null).OfType<string>().ToList();
        if (lacks.Count > 0)
        {
            return $"the record store of {seen.Moves.Hub} lacks what the registry knows: {Some(lacks)}. {MoveWitness.WayOut}. {Stop}";
        }
        var behind = seen.States.Select(s => MoveWitness.IsBehind(byId.GetValueOrDefault(s.Key), s.Value) is { } why ? $"{s.Key}: {why}" : null).OfType<string>().ToList();
        return behind.Count > 0 ? $"this registry is older than the record store of {seen.Moves.Hub}: {Some(behind)}. {Stop}" : null;
    }

    private async Task<Seen> ReadAsync(string head, CancellationToken ct)
    {
        var moves = await MovesRead.ReadAsync(store!, book!, new PlacementOptions(), ct);
        return new Seen(head, moves, moves.Records.Select(r => r.Tenant).Distinct(StringComparer.Ordinal).Select(id => (Id: id, State: moves.Of(id))).Where(m => m.State is not null)
            .ToDictionary(m => m.Id, m => m.State!, StringComparer.Ordinal));
    }

    private static string Some(IReadOnlyList<string> all) => string.Join("; ", all.Take(5)) + (all.Count > 5 ? $"; and {all.Count - 5} more" : "");
}

/// <summary>The recorded heads of the tenants repository, and in the same question the records of the moves.</summary>
public sealed class GuardedHeads(IRepositoryHeads heads, MoveGuard guard) : IRepositoryHeads
{
    public async Task<string?> WhyNotAsync(string? head, CancellationToken ct) => await heads.WhyNotAsync(head, ct) ?? await guard.WhyNotAsync(ct);

    public Task<bool> AboutToPushAsync(string? head, string commit, CancellationToken ct) => heads.AboutToPushAsync(head, commit, ct);

    public Task<bool> ConfirmAsync(string head, Audit audit, CancellationToken ct) => heads.ConfirmAsync(head, audit, ct);
}

public static class MoveGuardMiddleware
{
    /// <summary>Every call that writes asks the guard first, orders to close too: an older registry would write them for the wrong life.</summary>
    public static void UseMoveGuard(this WebApplication app) => app.Use(async (http, next) =>
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && http.GetEndpoint() is not null
            && http.RequestServices.GetService<MoveGuard>() is { } guard && await guard.WhyNotAsync(http.RequestAborted) is { } why)
        {
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Nothing is written", detail: why).ExecuteAsync(http);
            return;
        }
        await next(http);
    });
}

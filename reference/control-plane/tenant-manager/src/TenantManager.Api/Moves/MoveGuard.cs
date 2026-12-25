using System.Collections.Concurrent;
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

    /// <summary>Every file whose signature was good, by name and digest.</summary>
    private readonly ConcurrentDictionary<string, MoveRecord?> _believed = new(StringComparer.Ordinal);

    /// <summary>
    /// Why nothing may be written now; null when the store and the registry fit. An order that only closes passes all the same
    /// (<see cref="GuardedHeads.WhyNotToCloseAsync"/>).
    /// </summary>
    public async Task<string?> WhyNotAsync(CancellationToken ct)
    {
        // The rows first, then the store: whatever a row says was stored before. The other way a step can come in between, whose
        // record is seen and whose row is not. So what does not fit is looked at once more, both.
        return await LookAsync(ct) is null ? null : await LookAsync(ct);
    }

    private async Task<string?> LookAsync(CancellationToken ct)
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
            seen = _seen is { } before && before.Head == head ? before : await ReadAsync(ct);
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

    private async Task<Seen> ReadAsync(CancellationToken ct)
    {
        var moves = await MovesRead.ReadAsync(store!, book!, new PlacementOptions(), ct, _believed);
        return new Seen(moves.Head!, moves, moves.Records.Select(r => r.Tenant).Distinct(StringComparer.Ordinal).Select(id => (Id: id, State: moves.Of(id))).Where(m => m.State is not null)
            .ToDictionary(m => m.Id, m => m.State!, StringComparer.Ordinal));
    }

    private static string Some(IReadOnlyList<string> all) => string.Join("; ", all.Take(5)) + (all.Count > 5 ? $"; and {all.Count - 5} more" : "");
}

/// <summary>The recorded heads of the tenants repository, and in the same question the records of the moves.</summary>
public sealed class GuardedHeads(IRepositoryHeads heads, MoveGuard guard) : IRepositoryHeads
{
    public async Task<string?> WhyNotAsync(string? head, CancellationToken ct) => await heads.WhyNotAsync(head, ct) ?? await guard.WhyNotAsync(ct);

    /// <summary>
    /// The records are no reason against an order that only closes. It opens nobody, whatever they say, and it is what a person needs
    /// when they are away, or when a file that came back has opened a tenant that lives at the other hub. A foreign head is one.
    /// </summary>
    public Task<string?> WhyNotToCloseAsync(string? head, CancellationToken ct) => heads.WhyNotAsync(head, ct);

    public Task<bool> AboutToPushAsync(string? head, string commit, CancellationToken ct) => heads.AboutToPushAsync(head, commit, ct);

    public Task<bool> ConfirmAsync(string head, Audit audit, CancellationToken ct) => heads.ConfirmAsync(head, audit, ct);
}

public static class MoveGuardMiddleware
{
    private const string Said = "MoveGuard";

    /// <summary>Marks the one call that passes while the records object: the suspension.</summary>
    public sealed record OnlyCloses;

    /// <summary>What the records object to while an order to close passes; for its answer.</summary>
    public static string? Objection(HttpContext http) => http.Items[Said] as string;

    /// <summary>Every call that writes asks the guard first. Only an order that closes, and does nothing else, goes on.</summary>
    public static void UseMoveGuard(this WebApplication app) => app.Use(async (http, next) =>
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && http.GetEndpoint() is { } endpoint
            && http.RequestServices.GetService<MoveGuard>() is { } guard && await guard.WhyNotAsync(http.RequestAborted) is { } why)
        {
            if (endpoint.Metadata.GetMetadata<OnlyCloses>() is null)
            {
                await Refuse(http, why);
                return;
            }
            if (await ForeignHeadAsync(http) is { } foreign)
            {
                await Refuse(http, $"{foreign}. The file cannot be written, so this order would close nobody. Close by hand, two people: "
                    + "with the sync of the tenant's Application off, scale every workload in its namespace to 0, and take the login from its role in the database");
                return;
            }
            http.Items[Said] = why;
        }
        await next(http);
    });

    private static Task Refuse(HttpContext http, string why) => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Nothing is written", detail: why).ExecuteAsync(http);

    private static async Task<string?> ForeignHeadAsync(HttpContext http)
    {
        if (http.RequestServices.GetService<IRepositoryHeads>() is not { } heads)
        {
            return null;
        }
        try
        {
            return await heads.WhyNotToCloseAsync((await http.RequestServices.GetRequiredService<ITenantRepository>().ReadHeadAsync(http.RequestAborted)).Sha, http.RequestAborted);
        }
        catch (InvalidOperationException)
        {
            return "the tenants repository cannot be read";
        }
    }
}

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
/// outside of both, so it is asked whether it knows more of a tenant than its row, or less.
/// <para>
/// What does not fit is a doubt about that tenant: the service does nothing with it but close it, and goes on for all the others. It
/// stops as a whole only when the store itself does not answer, or lost a head that was seen: then nobody knows whose record is gone.
/// </para>
/// </summary>
public sealed class MoveGuard(ITenantRegistry registry, IRecordStoreHeads? heads = null, IRecordStore? store = null, MoveBook? book = null)
{
    private const string Stop = "Nothing is written, signed or opened, and no sync or purge is started, but what only closes. Stop this instance, start it with Recovery:Enabled, and compare";

    /// <summary>The records only grow, and this hub alone writes them. So what was read once stays true while the store cannot be reached.</summary>
    private volatile MovesRead? _seen;

    /// <summary>Every file whose signature was good, by name and digest.</summary>
    private readonly ConcurrentDictionary<string, MoveRecord?> _believed = new(StringComparer.Ordinal);

    /// <summary>Why nothing may be written now, for any tenant; null when the store answers.</summary>
    public async Task<string?> WhyNotAsync(CancellationToken ct) => (await ReadAsync(ct)).Why;

    /// <summary>Why nothing of this tenant may be written now: it is in doubt, or the whole hub stops.</summary>
    public async Task<string?> WhyNotAsync(string tenant, CancellationToken ct) => (await LookAsync(async () => await registry.GetAsync(tenant, ct) is { } row ? [row] : [], _ => [tenant], ct)) is var (why, doubts)
        ? why ?? doubts.GetValueOrDefault(tenant).Why : null;

    /// <summary>Every tenant in doubt, with the reason. <c>Behind</c>: its row is older than its records.</summary>
    public Task<(string? Why, IReadOnlyDictionary<string, (string Why, bool Behind)> Doubts)> LookAsync(CancellationToken ct) => LookAsync(() => registry.ListAsync(ct), moves => moves?.Tenants ?? [], ct);

    /// <summary>
    /// Why nothing may be said or decided about **every** id: the list of the ids of this hub, the last known list, a new id. One row that is
    /// behind its records shows that the registry came back from an older copy, and the ids that it lost show nowhere. Another hub could
    /// onboard one of them.
    /// </summary>
    public async Task<string?> WhyNotEveryIdAsync(CancellationToken ct) => await LookAsync(ct) is var (why, doubts) ? why ?? doubts.Values.FirstOrDefault(d => d.Behind).Why : null;

    private async Task<(string? Why, IReadOnlyDictionary<string, (string Why, bool Behind)> Doubts)> LookAsync(Func<Task<IReadOnlyList<Tenant>>> read, Func<MovesRead?, IEnumerable<string>> named, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            // The rows first, then the store: whatever a row says was stored before. The other way a step can come in between, whose
            // record is seen and whose row is not. So what does not fit is looked at once more, both.
            var rows = (await read()).ToDictionary(r => r.Id, StringComparer.Ordinal);
            var (moves, why) = await ReadAsync(ct);
            var doubts = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
            foreach (var id in why is null ? rows.Keys.Concat(named(moves)).Distinct(StringComparer.Ordinal) : [])
            {
                var row = rows.GetValueOrDefault(id);
                var behind = false;
                if ((moves is null ? row?.HubMove?.Doubt : MoveWitness.Doubt(id, row, moves, out behind)) is { } doubt)
                {
                    doubts[id] = ($"{id} is in doubt: {(behind ? "this registry is older than the record store: " : "")}{doubt}. Nothing of it is written but what closes it, and the other tenants go on. {MoveWitness.WayOut}", behind);
                }
            }
            if (again || (why is null && doubts.Count == 0))
            {
                return (why, doubts);
            }
        }
    }

    private async Task<(MovesRead? Moves, string? Why)> ReadAsync(CancellationToken ct)
    {
        if (store is null || book is null)
        {
            // Without settings nobody asks a store. Whether there should be one only the registry can still say.
            var moved = (await registry.ListAsync(ct)).Where(r => r.HubMove is not null || TenantStates.IsOfMove(r.State)).Select(r => r.Id).ToList();
            return (null, moved.Count > 0 ? $"{Some(moved)}: this hub has taken part in moves, and no record store is configured (Moves:Hub). {Stop}"
                : heads is not null && await heads.LastAsync(ct) is { } last ? $"this registry has seen a record store, at {last}, and none is configured (Moves:Hub). {Stop}"
                : null);
        }
        try
        {
            var head = await store.HeadAsync(ct);
            return (_seen = _seen is { } before && before.Head == head ? before : await MovesRead.ReadAsync(store, book, new PlacementOptions(), ct, _believed), null);
        }
        catch (RecordStoreException e) when (e.Unreachable && _seen is not null)
        {
            return (_seen, null);
        }
        catch (Exception e) when (e is RecordStoreException or MoveRefusedException)
        {
            return (null, $"{e.Message}. {Stop}");
        }
    }

    private static string Some(IReadOnlyList<string> all) => string.Join("; ", all.Take(5)) + (all.Count > 5 ? $"; and {all.Count - 5} more" : "");
}

/// <summary>The recorded heads of the tenants repository, and in the same question the records of the moves.</summary>
public sealed class GuardedHeads(IRepositoryHeads heads, MoveGuard guard) : IRepositoryHeads
{
    public async Task<string?> WhyNotAsync(string? head, CancellationToken ct) => await heads.WhyNotAsync(head, ct) ?? await guard.WhyNotAsync(ct);

    public async Task<string?> WhyNotAsync(string? head, string tenant, CancellationToken ct) => await heads.WhyNotAsync(head, ct) ?? await guard.WhyNotAsync(tenant, ct);

    public Task<string?> WhyForeignAsync(string? head, CancellationToken ct) => heads.WhyForeignAsync(head, ct);

    public Task<bool> AboutToPushAsync(string? head, string commit, CancellationToken ct) => heads.AboutToPushAsync(head, commit, ct);

    public Task<bool> ConfirmAsync(string head, Audit audit, CancellationToken ct) => heads.ConfirmAsync(head, audit, ct);
}

public static class MoveGuardMiddleware
{
    private const string Said = "MoveGuard";
    private const string ByHand = ". The order is written down and NOT IN FORCE YET; it goes out by itself once the file can be written. Until then close by hand, two people: "
        + "with the sync of the tenant's Application off, scale every workload in its namespace to 0, and take the login from its role in the database";

    /// <summary>Marks the one call that passes while the records object: the suspension.</summary>
    public sealed record OnlyCloses;

    /// <summary>Marks a call that is about every id of this hub, also about those that no row has.</summary>
    public sealed record AboutEveryId;

    /// <summary>What the records object to while an order to close passes; for its answer.</summary>
    public static string? Objection(HttpContext http) => http.Items[Said] as string;

    /// <summary>
    /// Every call that writes asks the guard first: <c>503</c> when the hub stops, <c>409</c> for a tenant in doubt. Only an order that
    /// closes, and does nothing else, goes on. It opens nobody, whatever the records say, and it is what a person needs then.
    /// </summary>
    public static void UseMoveGuard(this WebApplication app) => app.Use(async (http, next) =>
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && http.GetEndpoint() is { } endpoint
            && http.RequestServices.GetService<MoveGuard>() is { } guard)
        {
            var closes = endpoint.Metadata.GetMetadata<OnlyCloses>() is not null;
            var why = endpoint.Metadata.GetMetadata<AboutEveryId>() is null ? await guard.WhyNotAsync(http.RequestAborted) : await guard.WhyNotEveryIdAsync(http.RequestAborted);
            var doubt = why is null && http.GetRouteValue("id") is string id ? await guard.WhyNotAsync(id, http.RequestAborted) : null;
            if (!closes && (why ?? doubt) is { } refused)
            {
                await Refuse(http, why is null ? StatusCodes.Status409Conflict : StatusCodes.Status503ServiceUnavailable, refused);
                return;
            }
            http.Items[Said] = why ?? doubt;
        }
        await next(http);
    });

    private static Task Refuse(HttpContext http, int status, string why) => Results.Problem(statusCode: status, title: "Nothing is written", detail: why).ExecuteAsync(http);

    /// <summary>
    /// Why an order to close cannot take effect yet; null when its file can be written. The order is written down all the same, row and outbox, and
    /// goes out by itself later. It may close a file on a head that this registry does not know, but on no commit of somebody else.
    /// </summary>
    public static async Task<string?> WhyNotInForceAsync(HttpContext http, string id)
    {
        if (http.RequestServices.GetService<ITenantRepository>() is not { } repository)
        {
            return null;
        }
        try
        {
            var head = await repository.ReadHeadAsync(http.RequestAborted);
            var why = head is { Sha: not null, SignedByService: false } ? $"the head of the tenants repository, {head.Sha}, is not signed by the service key"
                : !head.Files.ContainsKey($"tenants/{id}.yaml") && (Objection(http) ?? (http.RequestServices.GetService<IRepositoryHeads>() is { } heads ? await heads.WhyForeignAsync(head.Sha, http.RequestAborted) : null)) is not null
                    ? "the tenants repository has no file of this tenant to close"
                : null;
            return why is null ? null : $"{why}{ByHand}";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return $"the tenants repository cannot be read{ByHand}";
        }
    }
}

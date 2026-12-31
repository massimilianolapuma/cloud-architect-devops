using System.Text.Json.Nodes;

namespace TenantManager.Api.Domain;

/// <summary>
/// The rules of the logins of a tenant's releases (ADR 0014). A login that leaves is named in the tenant file until a Job has
/// taken what it had: file 1 has it in <c>loginsLeave</c>, and file 2, which removes it, is written only once file 1 is seen
/// applied. So whatever closes the tenant in between names every login that exists. The state of the tenant has no part in it.
/// </summary>
public static partial class TenantRules
{
    /// <summary>
    /// The release writer, or an operator, says which logins the tenant is to have. <paramref name="operator_"/>: the caller has that
    /// role; a <c>releaser</c> reaches only a tenant that is ready and settled. <paramref name="onPlaceholder"/>: somebody saw that
    /// the tenant has no product, so that nobody works as the owner. That is not enough for a tenant that moved with its product
    /// (<see cref="MovedWithAProduct"/>). <paramref name="request"/>: a new value (<see cref="LoginsRequests"/>).
    /// </summary>
    public static Decision ChangeLogins(Tenant? tenant, IReadOnlyList<string> logins, bool operator_, bool onPlaceholder, string request)
    {
        MustBeOne(request);
        if (tenant is null)
        {
            return Decision.NotFound();
        }
        if (LoginList.WhyNot(logins) is { } unfit)
        {
            return Decision.Conflict(unfit);
        }
        if (tenant.State is not (TenantStates.Ready or TenantStates.Failed or TenantStates.Suspended) || tenant.MovePhase is not null)
        {
            return Decision.Conflict($"no change of logins from state {tenant.State}");
        }
        if (tenant.Tier != Tiers.Standard)
        {
            return Decision.Conflict("a premium tenant has no logins of its releases yet: that is not built");
        }
        if (tenant.HubMove is { Rehearsing: true })
        {
            return Decision.Conflict("a rehearsal of a move of this tenant runs: its logins stay as they are until that ends");
        }
        if (tenant.HubMove?.Doubt is { } doubt)
        {
            return Decision.Conflict($"nobody can tell whether this tenant is at another hub, it is in doubt ({doubt}): only a comparison ends that");
        }
        if (!operator_ && tenant.State != TenantStates.Ready)
        {
            return Decision.Forbidden($"the tenant is {tenant.State}: only an operator changes its logins");
        }
        if (!operator_ && tenant.LoginsLeave is not null)
        {
            return Decision.Conflict(LoginsWaitText(tenant));
        }
        LoginList wanted = [.. logins], present = tenant.Logins ?? LoginList.OwnerAlone;
        if (wanted == present)
        {
            return Decision.Conflict($"these are its logins already: {present}{(tenant.LoginsLeave is null ? "" : ". They are not applied yet")}");
        }
        var (hadOwner, hasOwner) = (present.Contains(LoginList.Owner), wanted.Contains(LoginList.Owner));
        if (hasOwner && !hadOwner)
        {
            return Decision.Conflict("nobody puts `owner` back: what was written since would be open to a release that was shut out");
        }
        if (hadOwner && !hasOwner && !operator_ && !onPlaceholder)
        {
            return Decision.Forbidden("the tenant has a product, or nobody can tell that it has none: only an operator takes `owner` out");
        }
        if (hadOwner && !hasOwner && !operator_ && MovedWithAProduct(tenant))
        {
            return Decision.Forbidden("the tenant moved from or to another hub with a product, and may work as the owner although none is seen here: only an operator takes `owner` out");
        }
        var leave = LeavingFor(tenant, wanted);
        if (WhyTooManyLeave(leave) is { } tooMany)
        {
            return Decision.Conflict($"{tooMany}: wait until those that leave now are gone");
        }
        return new Decision(ResultKind.Accepted, EventKind: EventKinds.ChangeLogins, OutboxKind: OutboxKinds.ChangeLogins,
            Detail: new JsonObject { ["from"] = Json(tenant.Logins), ["to"] = Json(wanted), ["leave"] = Json(leave) }, OnRow: t => t with { Logins = wanted, LoginsLeave = leave, LoginsRequest = request });
    }

    /// <summary>
    /// A ready tenant has a list, and nobody can tell which Job is its own (<see cref="Tenant.LoginsRequest"/>): the same list is asked for again and
    /// waits, also one that was settled. A tenant that is closed gets it once it is ready.
    /// </summary>
    public static Decision NameLoginsRequest(Tenant? tenant, string request)
    {
        MustBeOne(request);
        return tenant is null ? Decision.NotFound()
            : tenant is not { State: TenantStates.Ready, MovePhase: null, Logins: { } logins, LoginsRequest: null } || tenant.HubMove is { Rehearsing: true } or { Doubt: not null }
                ? Decision.Conflict($"the logins of a tenant that is {tenant.State} are not asked for again now")
            : new Decision(ResultKind.Accepted, EventKind: EventKinds.ChangeLogins, OutboxKind: OutboxKinds.ChangeLogins,
                Detail: new JsonObject { ["from"] = Json(logins), ["to"] = Json(logins), ["leave"] = Json(tenant.LoginsLeave ?? []), ["why"] = "the list had no loginsRequest: nobody could tell which Job is its own" },
                OnRow: t => t with { LoginsLeave = t.LoginsLeave ?? [], LoginsRequest = request });
    }

    private static void MustBeOne(string? request)
    {
        if (!LoginsRequests.IsOne(request))
        {
            throw new ArgumentException($"not a value of loginsRequest: {request}", nameof(request));
        }
    }

    /// <summary>
    /// The row knows of a move of this life: an arrival, a stop or a rehearsal, and each is for the build that the tenant ran. The placeholder
    /// is then what is seen before the first release file is written here, or after it was lost, and `owner` does not come back. Of a
    /// tenant that never moved the registry does not know whether it ever had a product.
    /// </summary>
    private static bool MovedWithAProduct(Tenant tenant) => tenant.HubMove is { Build: not null } or { Stop: > 0 } or { Rehearsal: > 0 } or { HasDeparted: true };

    /// <summary>The file has no room for them; null when it has. No name is left out: a login that no file names is closed by nobody.</summary>
    private static string? WhyTooManyLeave(LoginList leave) =>
        leave.Count > LoginList.MostThatLeave ? $"{leave.Count} logins would leave at once, and the tenant chart takes eight" : null;

    /// <summary>Whatever stood in either field and is not in the new list.</summary>
    private static LoginList LeavingFor(Tenant tenant, LoginList wanted) => (tenant.Logins ?? LoginList.OwnerAlone).With(tenant.LoginsLeave ?? []).Without(wanted);

    /// <summary>
    /// The file of the row was seen applied. If it had logins that leave, the next one names them no more, and is waited for
    /// too, with the same Job, because it is of the same request; then the list is settled. Until that no other list is asked for, and no stop begins.
    /// </summary>
    public static Tenant LoginsSettled(Tenant asRead) => asRead.LoginsLeave is not { } leave
        ? throw new InvalidOperationException($"no logins of {asRead.Id} wait")
        : asRead with { LoginsLeave = leave.Count > 0 ? [] : null, HeldSince = null, HeldReason = null };

    /// <summary>What the registry writes with it: the second file is a change like the first, and only its end is <c>logins-settled</c>.</summary>
    public static (string EventKind, string? OutboxKind) OfSettling(Tenant asRead) =>
        asRead.LoginsLeave is { Count: > 0 } ? (EventKinds.ChangeLogins, OutboxKinds.ChangeLogins) : (EventKinds.LoginsSettled, null);

    private static string LoginsWaitText(Tenant tenant) => $"its logins are being changed to {tenant.Logins}, and that is not settled yet"
        + (tenant.State == TenantStates.Suspended ? ": it ends once the tenant is resumed" : "");

    /// <summary>
    /// The logins that the tenant file names. While the copy of an earlier life is removed here they are those of that life:
    /// its login objects are still there, and nobody else would name them. Where nothing of the tenant is, there are none.
    /// </summary>
    public static (LoginList? Logins, LoginList? Leave, string? Request) LoginsInFile(Tenant tenant) =>
        !IsOfNobodyHere(tenant) ? (tenant.Logins, tenant.LoginsLeave, tenant.LoginsRequest)
        : tenant.HubMove is { OldCopy: true, Before: { } before } ? (before.Logins, before.LoginsLeave, before.LoginsRequest)
        : (null, null, null);

    /// <summary>The file has nothing of the arrival itself: it was only prepared, or was given up before it was more, or after its database was seen gone.</summary>
    public static bool IsOfNobodyHere(Tenant tenant) =>
        TenantStates.IsOfMove(tenant.State) && (FileWord(tenant) == Prepared || (tenant.State == TenantStates.Refused && MoveOf(tenant).Build is null));

    internal static JsonNode? Json(LoginList? list) => list is null ? null : new JsonArray(list.Select(e => (JsonNode?)e).ToArray());
}

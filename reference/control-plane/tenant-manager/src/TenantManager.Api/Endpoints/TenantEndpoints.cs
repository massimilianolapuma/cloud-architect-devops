using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using TenantManager.Api.Auth;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Observer;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Endpoints;

// A field that these requests do not have is refused, so that a caller who names a cluster learns
// that it is not theirs to choose.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PostTenantRequest(string? Id, string? DisplayName, string? Env, string? Tier, string? Class = null, string? Ring = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PutTierRequest(string? Tier);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PutRingRequest(string? Ring);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PutLoginsRequest(IReadOnlyList<string>? Logins);

/// <summary>The generation is asked for on purpose: a purge is answered for one tenant and one generation.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HeldPurgeRequest(int? Generation);

/// <summary>Body of the confirmation of a head: the full SHA of the commit that the person looked at.</summary>
public sealed record HeadConfirmationRequest(string? Head);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RestoredTenant(string? Id, int? Generation);

/// <summary>Several restores in one step. There is no "all": each tenant is named, with its generation.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataRestorationsRequest(IReadOnlyList<RestoredTenant?>? Tenants);

/// <summary>Why the tenant waits: a sync window is closed (TR-D25). Not a failure.</summary>
public sealed record HeldView(DateTimeOffset Since, string Reason);

/// <summary>
/// <paramref name="Suspension"/>: <c>asked</c> until the observer has seen it applied, then
/// <c>applied</c>; null for a tenant that is not suspended. <paramref name="PurgeAfter"/>: when the
/// purge of an approved offboarding may start, if the suspension is applied by then.
/// </summary>
public sealed record TenantView(string Id, string DisplayName, string Env, string Tier, string Class, string Cluster, string Ring, string State, int Generation,
    string? Suspension, DateTimeOffset? PurgeAfter, HeldView? Held, ProductView? Product)
{
    /// <summary>A purge that waits for a person after a recovery; left out of the answer when there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeldPurge? HeldPurge { get; init; }

    /// <summary>The date that the approval of a waiting purge had set; left out when there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PurgeNotBefore { get; init; }

    /// <summary>Who asked to withdraw the purge; left out when nobody did.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PurgeWithdrawalBy { get; init; }

    /// <summary><c>gone</c> or <c>unknown</c>: the tenant is not opened before its data is restored; left out when nothing says so.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataGone { get; init; }

    /// <summary>A move between hubs, or what one left; left out for a tenant that was never in one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MoveView? Move { get; init; }

    /// <summary>The tenant is being opened, or its tier changes, and its product does not run yet: what the tenant file says.</summary>
    public bool ProductWaits { get; init; }

    /// <summary>What a purge that could begin waits for: the names of the tenant's Pods, or why nobody can tell; null when it waits for none.</summary>
    public IReadOnlyList<string>? WaitsForPods { get; init; }

    /// <summary>The logins of its releases that the tenant is to have (ADR 0014); null for none, which means the owner's alone.</summary>
    public LoginList? Logins { get; init; }

    /// <summary>They were asked for and are not settled: nobody can tell yet that each of them is there, and that those which leave are gone.</summary>
    public bool LoginsWait { get; init; }

    /// <summary>Why they still wait, once that was reported; left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoginsLate { get; init; }

    /// <summary>What an accepted answer has to add in words; left out when there is nothing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }

    public static TenantView From(Tenant t, ProductStatus products) => new(t.Id, t.DisplayName, t.Env, t.Tier, t.Class, t.Cluster, t.Ring, t.State, t.Generation,
        t.State != TenantStates.Suspended ? null : t.SuspensionAppliedAt is null ? "asked" : "applied",
        t.PurgeAfter,
        t.HeldSince is { } since ? new HeldView(since, t.HeldReason ?? "") : null,
        products.Of(t.Id)) { HeldPurge = t.HeldPurge, PurgeNotBefore = t.PurgeNotBefore, PurgeWithdrawalBy = t.PurgeWithdrawalBy, DataGone = t.DataGone, Move = MoveView.From(t, products), ProductWaits = t.ProductIsHeldBack, WaitsForPods = products.PodsOf(t.Id),
            Logins = t.Logins, LoginsWait = t.LoginsLeave is not null, LoginsLate = t.LoginsLeave is null ? null : products.LoginsLateOf(t.Id) };
}

public static partial class TenantEndpoints
{
    private const int MaxDisplayName = 200;
    private const int MaxRestorations = 500;

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequestIdPattern();

    public static void MapTenantEndpoints(this IEndpointRouteBuilder app)
    {
        var products = app.ServiceProvider.GetRequiredService<ProductStatus>();
        IResult ToHttp(RegistryResult result) => TenantEndpoints.ToHttp(result, products);
        IResult Refused(Decision decision) => ToHttp(new RegistryResult(decision.Kind, Reason: decision.Reason));

        var tenants = app.MapGroup("/tenants");

        tenants.MapGet("/", async (ITenantRegistry registry, CancellationToken ct) =>
            Results.Ok((await registry.ListAsync(ct)).Select(t => TenantView.From(t, products))))
            .RequireAuthorization(AuthSetup.Read);

        tenants.MapGet("/{id}", async (string id, ITenantRegistry registry, CancellationToken ct) =>
            await registry.GetAsync(id, ct) is { } tenant
                ? Results.Ok(TenantView.From(tenant, products))
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "tenant not found"))
            .RequireAuthorization(AuthSetup.Read);

        tenants.MapGet("/{id}/events", async (string id, ITenantRegistry registry, CancellationToken ct) =>
            await registry.GetAsync(id, ct) is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "tenant not found")
                : Results.Ok(await registry.EventsAsync(id, ct)))
            .RequireAuthorization(AuthSetup.Read);

        // The reconciler's last report (design D3): files without a registry row, files that
        // differ, what it wrote back, and whether the head is signed by the service.
        app.MapGet("/reconciliation", (ReconciliationStatus status) =>
            status.Last is { } report
                ? Results.Ok(report)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "no reconciliation round yet"))
            .RequireAuthorization(AuthSetup.Read);

        // The service writes only on a head that its registry recorded. Any other one, two people look at and name:
        // a wrong answer lets an older registry write over every closing since its backup.
        app.MapPost("/repository-head/confirmation", async (HeadConfirmationRequest body, HttpContext http, IServiceProvider services, CancellationToken ct) =>
        {
            if (services.GetService<IRepositoryHeads>() is not { } heads)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "no tenants repository is configured");
            }
            var head = await services.GetRequiredService<ITenantRepository>().ReadHeadAsync(ct);
            if (body.Head is null || body.Head != head.Sha || !head.SignedByService)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                    detail: $"the head is {head.Sha ?? "none"}, {(head.SignedByService ? "signed" : "not signed")} by the service key: name that one, in full, after looking at it, and only if it is signed");
            }
            if (await heads.WhyNotAsync(head.Sha, ct) is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: "this head is recorded already: there is nothing to confirm");
            }
            var confirmed = await heads.ConfirmAsync(body.Head, AuditOf(http), ct);
            return Results.Accepted(value: new { head = body.Head, confirmed, waitsFor = confirmed ? null : "another offboarder, who names the same head" });
        }).RequireAuthorization(AuthSetup.Offboard);

        // What the last known list of the platform's archive is made of, every hour, by a Job outside the
        // platform (platform recovery): every tenant, the deleted ones too, and whether a purge of it waits.
        // It carries the hour of now, so it is made only from a registry that is known to be of now: from a
        // restored one an archive would take it for the newest.
        var recovering = RecoveryOptions.From(app.ServiceProvider.GetRequiredService<IConfiguration>()).Enabled;
        app.MapGet("/known-list", async (IServiceProvider services, [FromServices] IRecoveryStore store, TimeProvider clock, CancellationToken ct) =>
        {
            var why = recovering ? "the platform is being recovered: this registry may be older than the last list" : await UnrecordedAsync(services, ct);
            why ??= services.GetService<MoveGuard>() is { } guard ? await guard.WhyNotEveryIdAsync(ct) : null;
            return why is null
                ? Results.Ok(KnownList.Write(await store.SnapshotAsync(ct), clock.GetUtcNow(), services.GetService<IRecordStoreHeads>() is { } heads ? await heads.LastAsync(ct) : null))
                : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "No list is made", detail: $"{why}. Keep the list that you have");
        })
            .RequireAuthorization(AuthSetup.Read);

        tenants.MapPost("/", async (PostTenantRequest body, HttpContext http, ITenantRegistry registry, PlacementOptions placement, CancellationToken ct) =>
        {
            if (!TenantIds.IsValid(body.Id))
            {
                return BadRequest("id must be 3 to 30 characters: a lowercase letter, then lowercase letters, digits or single hyphens, ending with a letter or digit");
            }
            if (!TenantEnvironments.IsKnown(body.Env))
            {
                return BadRequest("env must be dev, test, preprod or prod");
            }
            if (!Tiers.IsKnown(body.Tier))
            {
                return BadRequest("tier must be standard or premium");
            }
            var tenantClass = body.Class ?? TenantClasses.Customer;
            var ring = body.Ring ?? Rings.Default(tenantClass, body.Tier!);
            if ((TenantClasses.Refusal(tenantClass, body.Tier!) ?? Rings.Refusal(tenantClass, body.Tier!, ring)) is { } refusal)
            {
                return BadRequest(refusal);
            }
            var displayName = body.DisplayName?.Trim();
            if (!IsDisplayName(displayName))
            {
                return BadRequest($"displayName must be 1 to {MaxDisplayName} printable characters");
            }

            // Also an id that no row has: its records may be in doubt.
            if (http.RequestServices.GetService<MoveGuard>() is { } guard && await guard.WhyNotAsync(body.Id!, ct) is { } doubt)
            {
                return InDoubt(doubt);
            }
            var tenant = new NewTenant(body.Id!, displayName!, body.Env!, body.Tier!, placement.ClusterFor(body.Tier!, body.Id!), tenantClass, ring);
            if (http.RequestServices.GetService<MoveService>() is null)
            {
                return ToHttp(await registry.OnboardAsync(tenant, AuditOf(http), ct));
            }
            // Between two hubs one of them onboards, and never an id of the other (ADR 0018).
            return await MoveEndpoints.WithMoves(http, async moves =>
            {
                var (why, seen) = await moves.WhyNotOnboardAsync(tenant.Id, ct);
                return ToHttp(why is null ? await registry.OnboardAsync(tenant with { IdListsSeen = seen }, AuditOf(http), ct) : RegistryResult.Conflict(why));
            });
        }).WithMetadata(new MoveGuardMiddleware.AboutEveryId()).RequireAuthorization(AuthSetup.Operate);

        tenants.MapPut("/{id}/tier", async (string id, PutTierRequest body, HttpContext http, ITenantRegistry registry, PlacementOptions placement, CancellationToken ct) =>
        {
            if (!Tiers.IsKnown(body.Tier))
            {
                return BadRequest("tier must be standard or premium");
            }
            var cluster = placement.ClusterFor(body.Tier!, id);
            // A quick answer, on what the service can see now. It is not the guarantee: that is the first phase of the change,
            // which shuts the door before it looks. The registry decides again on the row as it is then.
            if (TenantRules.ChangeTier(await registry.GetAsync(id, ct), body.Tier!, cluster).Kind == ResultKind.Accepted
                && await WhyNoTierChangeAsync(http.RequestServices, id, ct) is { } why)
            {
                return ToHttp(RegistryResult.Conflict(why));
            }
            return ToHttp(await registry.ChangeTierAsync(id, body.Tier!, cluster, AuditOf(http), ct));
        }).RequireAuthorization(AuthSetup.Operate);

        // The role that changes the tier; the event says who, when, and from which ring.
        tenants.MapPut("/{id}/ring", async (string id, PutRingRequest body, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
            Rings.IsKnown(body.Ring)
                ? ToHttp(await registry.ChangeRingAsync(id, body.Ring!, AuditOf(http), ct))
                : BadRequest("ring must be internal, early, standard or premium"))
            .RequireAuthorization(AuthSetup.Operate);

        // The logins of the tenant's releases: the release writer asks before it promotes, an operator corrects. The answer is about the
        // request; that a login is there is told by `loginsWait` of the tenant.
        tenants.MapPut("/{id}/logins", async (string id, PutLoginsRequest body, HttpContext http, ITenantRegistry registry, LoginsOptions logins, LoginsRequests requests, CancellationToken ct) =>
        {
            if (LoginList.WhyNot(body.Logins) is { } unfit)
            {
                return BadRequest(unfit);
            }
            if (logins.WhyNoList is { } off)
            {
                return ToHttp(RegistryResult.Conflict(off));
            }
            var isOperator = http.User.IsInRole(AuthSetup.Operator);
            // Only a releaser is asked whether nobody works as the owner. In doubt somebody does.
            var onPlaceholder = !isOperator && await IsOnThePlaceholderAsync(http.RequestServices, id, ct);
            return ToHttp(await registry.MoveAsync(id, AuditOf(http), (t, _) => TenantRules.ChangeLogins(t, body.Logins!, isOperator, onPlaceholder, requests.New()), ct));
        }).RequireAuthorization(AuthSetup.Release);

        // Neither changes after creation; the answer says why, whatever the body holds.
        tenants.MapPut("/{id}/cluster", async (string id, ITenantRegistry registry, CancellationToken ct) =>
            Refused(TenantRules.ChangeCluster(await registry.GetAsync(id, ct))))
            .RequireAuthorization(AuthSetup.Operate);

        tenants.MapPut("/{id}/env", async (string id, ITenantRegistry registry, CancellationToken ct) =>
            Refused(TenantRules.ChangeEnvironment(await registry.GetAsync(id, ct))))
            .RequireAuthorization(AuthSetup.Operate);

        // One operator alone, to cut access in an incident (CP-D24); lifted by an operator.
        tenants.MapPost("/{id}/suspension", async (string id, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
        {
            // Never refused because it cannot take effect yet: row, event and outbox entry first, and then the answer says what is in the way.
            var result = await registry.SuspendAsync(id, AuditOf(http), ct);
            if (result.Kind == ResultKind.NotFound && TenantIds.IsValid(id) && MoveGuardMiddleware.Objection(http) is { } doubt)
            {
                await registry.CloseIdAsync(id, AuditOf(http), ct);
                return Results.Accepted(value: new { id, note = $"no row of {id} is here, and nobody can tell whether one is lost: the order is written down for the id and closes the tenant when a comparison finds it. NOT IN FORCE YET: if it runs, close it by hand. {doubt}" });
            }
            if (result.Kind != ResultKind.Accepted)
            {
                return ToHttp(result);
            }
            var says = new[] { result.Reason, await MoveGuardMiddleware.WhyNotInForceAsync(http, id), MoveGuardMiddleware.Objection(http) is { } why ? $"Of this tenant only what closes it is written. {why}" : null }.OfType<string>().ToList();
            return ToHttp(says.Count == 0 ? result : result with { Reason = string.Join(". ", says) });
        })
            // It passes also while the hub stops, and for a tenant in doubt. The comparison counts it for the id, whichever generation wins.
            .WithMetadata(new MoveGuardMiddleware.OnlyCloses())
            .RequireAuthorization(AuthSetup.Operate);

        tenants.MapDelete("/{id}/suspension", async (string id, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
            ToHttp(await registry.ResumeAsync(id, AuditOf(http), ct)))
            .RequireAuthorization(AuthSetup.Operate);

        tenants.MapDelete("/{id}", async (string id, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
            ToHttp(await registry.RequestOffboardingAsync(id, AuditOf(http), ct)))
            .RequireAuthorization(AuthSetup.Offboard);

        tenants.MapPost("/{id}/offboarding/approval", async (string id, HttpContext http, ITenantRegistry registry, IConfiguration config, CancellationToken ct) =>
        {
            return ToHttp(await registry.ApproveOffboardingAsync(id, AuditOf(http), GraceDays(config), ct));
        }).RequireAuthorization(AuthSetup.Offboard);

        // A request that nobody has approved, taken back by any offboarder. Nothing is deleted by it.
        tenants.MapDelete("/{id}/offboarding", async (string id, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
            ToHttp(await registry.MoveAsync(id, AuditOf(http), TenantRules.WithdrawOffboardingRequest, ct)))
            .RequireAuthorization(AuthSetup.Offboard);

        // A purge that waits after a recovery of the platform: confirmed by one offboarder, or withdrawn by two.
        var graceDays = GraceDays(app.ServiceProvider.GetRequiredService<IConfiguration>());
        void MapAnswer(string path, Func<ITenantRegistry, string, int, Audit, CancellationToken, Task<RegistryResult>> answer) =>
            tenants.MapPost($"/{{id}}/{path}", async (string id, HeldPurgeRequest body, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
                body.Generation is { } generation
                    ? ToHttp(await answer(registry, id, generation, AuditOf(http), ct))
                    : BadRequest("generation is required: a purge is answered for one tenant and one generation"))
                .RequireAuthorization(AuthSetup.Offboard);
        MapAnswer("held-purge/confirmation", (r, id, g, audit, ct) => r.ConfirmPurgeAsync(id, g, graceDays, audit, ct));
        MapAnswer("held-purge/withdrawal", (r, id, g, audit, ct) => r.RequestPurgeWithdrawalAsync(id, g, audit, ct));
        MapAnswer("held-purge/withdrawal/refusal", (r, id, g, audit, ct) => r.RefusePurgeWithdrawalAsync(id, g, audit, ct));
        MapAnswer("held-purge/withdrawal/approval", (r, id, g, audit, ct) => r.ApprovePurgeWithdrawalAsync(id, g, audit, ct));
        // The data of a tenant whose purge had dropped it is back (ADR 0016): who, when and for which generation.
        MapAnswer("data-restoration", (r, id, g, audit, ct) => r.RecordDataRestoreAsync(id, g, audit, ct));
        app.MapPost("/data-restorations", async (DataRestorationsRequest body, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
        {
            var named = body.Tenants ?? [];
            if (named.Count is 0 or > MaxRestorations || named.Any(t => t is null || !TenantIds.IsValid(t.Id) || t.Generation is null)
                || named.Select(t => t!.Id).Distinct(StringComparer.Ordinal).Count() != named.Count)
            {
                return BadRequest($"tenants names 1 to {MaxRestorations} tenants, each once, with id and generation");
            }
            foreach (var restored in named)
            {
                if (http.RequestServices.GetService<MoveGuard>() is { } guard && await guard.WhyNotAsync(restored!.Id!, ct) is { } doubt)
                {
                    return InDoubt($"nothing was recorded. {doubt}");
                }
            }
            var results = await registry.RecordDataRestoresAsync(named.Select(t => (t!.Id!, t.Generation!.Value)).ToList(), AuditOf(http), ct);
            var refused = named.Zip(results).Where(r => r.Second.Kind != ResultKind.Accepted).Select(r => $"{r.First!.Id}: {r.Second.Reason}").ToList();
            return refused.Count == 0
                ? Results.Accepted(value: results.Select(r => TenantView.From(r.Tenant!, products)))
                : Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: $"nothing was recorded. {string.Join("; ", refused)}");
        }).RequireAuthorization(AuthSetup.Offboard);
    }

    /// <summary>
    /// Why the tier of a tenant is not changed, as far as its product goes: one is seen, wanted or compared, or the Application that holds it
    /// cannot be read. Null where nothing reads a cluster at all: no tenant becomes ready there, and no phase of a change ends.
    /// </summary>
    private static async Task<string?> WhyNoTierChangeAsync(IServiceProvider services, string id, CancellationToken ct)
    {
        if (services.GetService<IClusterReader>() is not { } cluster || services.GetService<ObserverOptions>() is not { } options)
        {
            return null;
        }
        const string unread = "the Application that holds the tenant's product cannot be read, so nobody can tell whether it has one: a tier change with a product is not built";
        try
        {
            return await TenantParts.ProductAsync(cluster, options, id, ct) is not { } holder ? unread
                : TenantParts.WhyAProduct(holder, options.PlaceholderChart) is { } product ? $"{product}. A tier change with a product is not built" : null;
        }
        catch (Exception e) when (IsUnread(e, ct))
        {
            return unread;
        }
    }

    /// <summary>Whether the tenant is seen to have no product: the placeholder is what Argo CD compared, and what it is to have. False when nobody can tell.</summary>
    private static async Task<bool> IsOnThePlaceholderAsync(IServiceProvider services, string id, CancellationToken ct)
    {
        if (services.GetService<IClusterReader>() is not { } cluster || services.GetService<ObserverOptions>() is not { } options)
        {
            return false;
        }
        try
        {
            return new TenantParts(options.ProductApart, null, null, await TenantParts.ProductAsync(cluster, options, id, ct), null).IsOnThePlaceholder(options.PlaceholderChart);
        }
        catch (Exception e) when (IsUnread(e, ct))
        {
            return false;
        }
    }

    private static bool IsUnread(Exception e, CancellationToken ct) =>
        e is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested);

    /// <summary>Why the registry may be older than the tenants repository, read now; null when its head is recorded, or none is configured.</summary>
    internal static async Task<string?> UnrecordedAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<IRepositoryHeads>() is not { } heads)
        {
            return services.GetService<MoveGuard>() is { } guard ? await guard.WhyNotAsync(ct) : null;
        }
        try
        {
            return await heads.WhyNotAsync((await services.GetRequiredService<ITenantRepository>().ReadHeadAsync(ct)).Sha, ct);
        }
        catch (InvalidOperationException)
        {
            return "the tenants repository cannot be read";
        }
    }

    private static int GraceDays(IConfiguration config) => config.GetValue("Offboarding:GraceDays", 30);

    internal static bool IsDisplayName(string? name) => !string.IsNullOrEmpty(name) && name.Length <= MaxDisplayName && !name.Any(char.IsControl);

    internal static IResult InDoubt(string why) => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Nothing is written", detail: why);

    internal static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: detail);

    internal static IResult ToHttp(RegistryResult result, ProductStatus products) => result.Kind switch
    {
        ResultKind.Accepted => Results.Accepted($"/tenants/{result.Tenant!.Id}", TenantView.From(result.Tenant, products) with { Note = result.Reason }),
        ResultKind.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: result.Reason),
        ResultKind.Conflict or ResultKind.NotInForce => Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: result.Reason),
        ResultKind.SameSubject or ResultKind.Forbidden => Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: result.Reason),
        _ => throw new InvalidOperationException($"unknown result {result.Kind}"),
    };

    internal static Audit AuditOf(HttpContext http)
    {
        var subject = http.User.FindFirstValue("sub")
            ?? throw new InvalidOperationException("authenticated request without subject");
        var header = http.Request.Headers["X-Request-Id"].ToString();
        var requestId = RequestIdPattern().IsMatch(header) ? header : Guid.NewGuid().ToString("N");
        return new Audit(subject, requestId);
    }
}

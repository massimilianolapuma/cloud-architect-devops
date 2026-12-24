using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using TenantManager.Api.Auth;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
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

/// <summary>The generation is asked for on purpose: a purge is answered for one tenant and one generation.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HeldPurgeRequest(int? Generation);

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

    public static TenantView From(Tenant t, ProductStatus products) => new(t.Id, t.DisplayName, t.Env, t.Tier, t.Class, t.Cluster, t.Ring, t.State, t.Generation,
        t.State != TenantStates.Suspended ? null : t.SuspensionAppliedAt is null ? "asked" : "applied",
        t.PurgeAfter,
        t.HeldSince is { } since ? new HeldView(since, t.HeldReason ?? "") : null,
        products.Of(t.Id)) { HeldPurge = t.HeldPurge, PurgeNotBefore = t.PurgeNotBefore, PurgeWithdrawalBy = t.PurgeWithdrawalBy };
}

public static partial class TenantEndpoints
{
    private const int MaxDisplayName = 200;

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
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

        // What the last known list of the platform's archive is made of, every hour, by a Job outside the
        // platform (platform recovery): every tenant, the deleted ones too, and whether a purge of it waits.
        app.MapGet("/known-list", async ([FromServices] IRecoveryStore store, TimeProvider clock, CancellationToken ct) =>
            Results.Ok(KnownList.Write(await store.SnapshotAsync(ct), clock.GetUtcNow())))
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
            if (string.IsNullOrEmpty(displayName) || displayName.Length > MaxDisplayName || displayName.Any(char.IsControl))
            {
                return BadRequest($"displayName must be 1 to {MaxDisplayName} printable characters");
            }

            var result = await registry.OnboardAsync(
                new NewTenant(body.Id!, displayName, body.Env!, body.Tier!, placement.ClusterFor(body.Tier!, body.Id!), tenantClass, ring), AuditOf(http), ct);
            return ToHttp(result);
        }).RequireAuthorization(AuthSetup.Operate);

        tenants.MapPut("/{id}/tier", async (string id, PutTierRequest body, HttpContext http, ITenantRegistry registry, PlacementOptions placement, CancellationToken ct) =>
        {
            if (!Tiers.IsKnown(body.Tier))
            {
                return BadRequest("tier must be standard or premium");
            }
            return ToHttp(await registry.ChangeTierAsync(id, body.Tier!, placement.ClusterFor(body.Tier!, id), AuditOf(http), ct));
        }).RequireAuthorization(AuthSetup.Operate);

        // The role that changes the tier; the event says who, when, and from which ring.
        tenants.MapPut("/{id}/ring", async (string id, PutRingRequest body, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
            Rings.IsKnown(body.Ring)
                ? ToHttp(await registry.ChangeRingAsync(id, body.Ring!, AuditOf(http), ct))
                : BadRequest("ring must be internal, early, standard or premium"))
            .RequireAuthorization(AuthSetup.Operate);

        // Neither changes after creation; the answer says why, whatever the body holds.
        tenants.MapPut("/{id}/cluster", async (string id, ITenantRegistry registry, CancellationToken ct) =>
            Refused(TenantRules.ChangeCluster(await registry.GetAsync(id, ct))))
            .RequireAuthorization(AuthSetup.Operate);

        tenants.MapPut("/{id}/env", async (string id, ITenantRegistry registry, CancellationToken ct) =>
            Refused(TenantRules.ChangeEnvironment(await registry.GetAsync(id, ct))))
            .RequireAuthorization(AuthSetup.Operate);

        // One operator alone, to cut access in an incident (CP-D24); lifted by an operator.
        tenants.MapPost("/{id}/suspension", async (string id, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
            ToHttp(await registry.SuspendAsync(id, AuditOf(http), ct)))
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

        // A purge that waits after a recovery of the platform: confirmed by one offboarder, or withdrawn by two.
        var graceDays = GraceDays(app.ServiceProvider.GetRequiredService<IConfiguration>());
        void MapHeldPurge(string path, Func<ITenantRegistry, string, int, Audit, CancellationToken, Task<RegistryResult>> answer) =>
            tenants.MapPost($"/{{id}}/held-purge/{path}", async (string id, HeldPurgeRequest body, HttpContext http, ITenantRegistry registry, CancellationToken ct) =>
                body.Generation is { } generation
                    ? ToHttp(await answer(registry, id, generation, AuditOf(http), ct))
                    : BadRequest("generation is required: a purge is answered for one tenant and one generation"))
                .RequireAuthorization(AuthSetup.Offboard);
        MapHeldPurge("confirmation", (r, id, g, audit, ct) => r.ConfirmPurgeAsync(id, g, graceDays, audit, ct));
        MapHeldPurge("withdrawal", (r, id, g, audit, ct) => r.RequestPurgeWithdrawalAsync(id, g, audit, ct));
        MapHeldPurge("withdrawal/refusal", (r, id, g, audit, ct) => r.RefusePurgeWithdrawalAsync(id, g, audit, ct));
        MapHeldPurge("withdrawal/approval", (r, id, g, audit, ct) => r.ApprovePurgeWithdrawalAsync(id, g, audit, ct));
    }

    private static int GraceDays(IConfiguration config) => config.GetValue("Offboarding:GraceDays", 30);

    private static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: detail);

    private static IResult ToHttp(RegistryResult result, ProductStatus products) => result.Kind switch
    {
        ResultKind.Accepted => Results.Accepted($"/tenants/{result.Tenant!.Id}", TenantView.From(result.Tenant, products)),
        ResultKind.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: result.Reason),
        ResultKind.Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: result.Reason),
        ResultKind.SameSubject => Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: result.Reason),
        _ => throw new InvalidOperationException($"unknown result {result.Kind}"),
    };

    private static Audit AuditOf(HttpContext http)
    {
        var subject = http.User.FindFirstValue("sub")
            ?? throw new InvalidOperationException("authenticated request without subject");
        var header = http.Request.Headers["X-Request-Id"].ToString();
        var requestId = RequestIdPattern().IsMatch(header) ? header : Guid.NewGuid().ToString("N");
        return new Audit(subject, requestId);
    }
}

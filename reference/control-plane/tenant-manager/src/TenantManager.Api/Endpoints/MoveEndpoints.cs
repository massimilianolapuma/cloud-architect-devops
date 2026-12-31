using System.Text.Json.Serialization;
using TenantManager.Api.Auth;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Observer;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Endpoints;

/// <summary>What the target is told of the tenant. Every field is asked for, because the source knows them all; only <paramref name="Logins"/>, as the tenant file there has them, is left out for a tenant without a list.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArrivalRequest(string? From, int? SourceGeneration, string? Build, string? DisplayName, string? Env, string? Tier, string? Class, string? Ring,
    IReadOnlyList<string>? EncryptedColumns, IReadOnlyList<string>? Logins = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArrivalKeyRequest(string? PublicKey);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DepartureRequest(string? To, int? Generation);

/// <summary>Of a stop, or of a rehearsal: one of the two, by its number.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CopiedRequest(string? To, int? Generation, int? Stop, int? Rehearsal);

/// <summary>A stop or a rehearsal, for the stored `arrival` of this generation. The columns are said each time; an empty list says that there are none.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record JobRequest(int? Generation, IReadOnlyList<string>? EncryptedColumns);

/// <summary>To which arrival back an offboarder agrees: the one that they name, and no other.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReturnRequest(string? From, int? SourceGeneration);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordRequest(string? Record);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ClosingRequest(string? To);

/// <summary>
/// What the API shows of a move. <paramref name="Closed"/>: how the tenant is ordered closed as far as that holds;
/// once it has left, what its record carried. <paramref name="NotInForce"/>: an order that was only written down
/// here, because the tenant is at <paramref name="Hub"/>. <paramref name="PurgeAfter"/> is of the tenant while it
/// arrives; <paramref name="CopyPurgeAfter"/> is of the copy that is left here and never of the tenant.
/// </summary>
public sealed record MoveView(string? Hub, int? HubGeneration, string Closed, string? NotInForce, int Stop, int? Rehearsal, string? Build, string? Record, bool Stored, bool Accepted, bool Accepting, bool Taken,
    int? CopiedStop, int? CopiedRehearsal, DateTimeOffset? PurgeAfter, DateTimeOffset? CopyPurgeAfter, bool CopyGone, string? ReturnAskedBy, string? ReturnAgreedBy, string? Doubt)
{
    /// <summary>When the <c>arrival</c> of the move under way was signed; null when none is, or the observer has not looked yet.</summary>
    public DateTimeOffset? UnderWaySince { get; init; }

    /// <summary>It has been under way for longer than <c>Observer:MoveLateMinutes</c>: somebody finishes it, or calls it off.</summary>
    public bool Late { get; init; }

    public static MoveView? From(Tenant t, ProductStatus? seen = null)
    {
        if (t.HubMove is not { } move)
        {
            return null;
        }
        var said = move.Paper is null ? null : MoveRecord.Parse(move.Paper);
        var left = t.State is TenantStates.Departed or TenantStates.Refused;
        var closed = left ? said!.Closed : move.Mark;
        return new MoveView(move.Hub, move.HubGeneration, closed, ClosedMarks.Rank(move.Mark) > ClosedMarks.Rank(closed) ? move.Mark : null, move.Stop, move.Rehearsing ? move.Rehearsal : null,
            move.Build, said?.Name, move.Stored, move.Accepted, move.Accepting, move.Taken, move.CopiedStop, move.RehearsalRun, left ? null : move.PurgeAfter, left ? move.PurgeAfter : null, move.CopyGone, move.ReturnAskedBy, move.ReturnAgreedBy, move.Doubt) { UnderWaySince = seen?.MoveOf(t.Id)?.Since, Late = seen?.MoveOf(t.Id)?.Late == true };
    }
}

/// <summary>
/// The calls of a move between hubs (ADR 0018). A person carries the records from one hub to the other; the
/// script of the move only calls these. What must not happen is refused here, with <c>409</c> and the reason.
/// <c>503</c>: the store or the cluster cannot be read, so nothing was decided. The same call goes on later.
/// </summary>
public static class MoveEndpoints
{
    private const int MaxFile = 8 * 1024 * 1024;

    public static void MapMoveEndpoints(this IEndpointRouteBuilder app)
    {
        var products = app.ServiceProvider.GetRequiredService<ProductStatus>();

        void Step(string method, string path, Func<MoveService, string, Audit, CancellationToken, Task<RegistryResult>> step) =>
            app.MapMethods($"/tenants/{{id}}/move/{path}", [method], (string id, HttpContext http, CancellationToken ct) =>
                WithMoves(http, async moves => TenantIds.IsValid(id)
                    ? TenantEndpoints.ToHttp(await step(moves, id, TenantEndpoints.AuditOf(http), ct), products)
                    : TenantEndpoints.BadRequest("not the id of a tenant")))
                .RequireAuthorization(AuthSetup.Operate);

        Step("DELETE", "stop", (m, id, audit, ct) => m.CallOffAsync(id, audit, ct));
        Step("DELETE", "rehearsal", (m, id, audit, ct) => m.EndRehearsalAsync(id, audit, ct));
        Step("POST", "return", (m, id, audit, ct) => m.TakeBackAsync(id, audit, ct));
        Step("POST", "acceptance", (m, id, audit, ct) => m.AcceptAsync(id, audit, ct));
        Step("POST", "refusal", (m, id, audit, ct) => m.RefuseAsync(id, audit, ct));

        app.MapPost("/tenants/{id}/move/copied", (string id, CopiedRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => !TenantIds.IsValid(id) || body.To is null || body.Generation is not > 0
                    || (body.Stop ?? body.Rehearsal) is not (> 0 and <= MoveText.MadeInLimit) || body is { Stop: not null, Rehearsal: not null }
                ? TenantEndpoints.BadRequest("to, generation, and either stop or rehearsal with its number are required")
                : TenantEndpoints.ToHttp(await moves.SayCopiedAsync(id, body.To, body.Generation.Value,
                    body.Stop is { } stop ? MadeIn.Stop(stop) : MadeIn.RehearsalRun(body.Rehearsal!.Value), ct), products)))
            .RequireAuthorization(AuthSetup.Operate);

        void Job(string path, Func<MoveService, string, int, string, Audit, CancellationToken, Task<RegistryResult>> start) =>
            app.MapPost($"/tenants/{{id}}/move/{path}", (string id, JobRequest body, HttpContext http, CancellationToken ct) =>
                WithMoves(http, async moves => !TenantIds.IsValid(id) || body.Generation is not > 0 || Columns(body.EncryptedColumns) is not { } columns
                    ? TenantEndpoints.BadRequest("generation, of the stored `arrival`, and encryptedColumns, empty if there are none, are required")
                    : TenantEndpoints.ToHttp(await start(moves, id, body.Generation.Value, columns, TenantEndpoints.AuditOf(http), ct), products)))
                .RequireAuthorization(AuthSetup.Operate);
        Job("stop", (m, id, generation, columns, audit, ct) => m.StopAsync(id, generation, columns, audit, ct));
        Job("rehearsal", (m, id, generation, columns, audit, ct) => m.StartRehearsalAsync(id, generation, columns, audit, ct));

        // Two offboarders, one after the other: an arrival back removes the database and the credential that are still here.
        app.MapPost("/tenants/{id}/move/arrival/agreement", (string id, ReturnRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => !TenantIds.IsValid(id) || body.From is null || body.SourceGeneration is not > 0
                ? TenantEndpoints.BadRequest("from and sourceGeneration are required: two people agree to one arrival")
                : TenantEndpoints.ToHttp(await moves.AgreeToReturnAsync(id, body.From, body.SourceGeneration.Value, TenantEndpoints.AuditOf(http), ct), products)))
            .RequireAuthorization(AuthSetup.Offboard);

        app.MapPost("/tenants/{id}/move/departure", (string id, DepartureRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => !TenantIds.IsValid(id) || body.To is null || body.Generation is not > 0
                ? TenantEndpoints.BadRequest("to and generation are required: a tenant departs to one hub and one generation")
                : TenantEndpoints.ToHttp(await moves.DepartAsync(id, body.To, body.Generation.Value, TenantEndpoints.AuditOf(http), ct), products)))
            .RequireAuthorization(AuthSetup.Operate);

        app.MapPost("/tenants/{id}/move/arrival", (string id, ArrivalRequest body, HttpContext http, PlacementOptions placement, LoginsOptions logins, LoginsRequests requests, CancellationToken ct) =>
            WithMoves(http, async moves =>
            {
                var name = body.DisplayName?.Trim();
                var why = !TenantIds.IsValid(id) ? "not the id of a tenant"
                    : body.From is null || body.SourceGeneration is null || body.Build is null ? "from, sourceGeneration and build are required"
                    : !TenantEnvironments.IsKnown(body.Env) ? "env must be dev, test, preprod or prod"
                    : !Tiers.IsKnown(body.Tier) ? "tier must be standard or premium"
                    : body.Class is null || !Rings.IsKnown(body.Ring) ? "class and ring are required: they are those of the source"
                    : Columns(body.EncryptedColumns) is null ? "encryptedColumns is required: a list of schema.table.column, empty if there are none"
                    : body.Logins is not null && LoginList.WhyNot(body.Logins) is { } unfit ? unfit
                    : TenantEndpoints.IsDisplayName(name) ? null : "displayName is required, in printable characters";
                return why is not null
                    ? TenantEndpoints.BadRequest(why)
                    : body.Logins is not null && logins.WhyNoList is { } off
                    ? TenantEndpoints.ToHttp(RegistryResult.Conflict(off), products)
                    : TenantEndpoints.ToHttp(await moves.ArriveAsync(new ArrivalPlan(id, name!, body.Env!, body.Tier!, body.Class!, body.Ring!, placement.ClusterFor(body.Tier!, id),
                        body.From!, body.SourceGeneration!.Value, body.Build!, Columns(body.EncryptedColumns)!) { Logins = body.Logins is null ? null : [.. body.Logins], LoginsRequest = body.Logins is null ? null : requests.New() }, TenantEndpoints.AuditOf(http), ct), products);
            })).RequireAuthorization(AuthSetup.Operate);

        // The key comes from the Job that made the pair. One that the caller names is only compared with it.
        app.MapPost("/tenants/{id}/move/arrival/record", (string id, ArrivalKeyRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => !TenantIds.IsValid(id)
                ? TenantEndpoints.BadRequest("not the id of a tenant")
                : TenantEndpoints.ToHttp(await moves.SayArrivalAsync(id, body.PublicKey, TenantEndpoints.AuditOf(http), ct), products)))
            .RequireAuthorization(AuthSetup.Operate);

        app.MapPost("/move-records", (RecordRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves =>
            {
                if (string.IsNullOrEmpty(body.Record) || body.Record.Length > MaxFile)
                {
                    return TenantEndpoints.BadRequest("record is required: the signed file as it is");
                }
                var result = await moves.ReceiveAsync(body.Record, TenantEndpoints.AuditOf(http), ct, http.RequestServices.GetService<MoveGuard>() is { } guard ? guard.WhyNotAsync : null);
                return result is { Kind: ResultKind.Accepted, Tenant: null } ? Results.Accepted() : TenantEndpoints.ToHttp(result, products);
            })).RequireAuthorization(AuthSetup.Operate);

        app.MapGet("/move-records/{id}/{generation:int}/{kind}", (string id, int generation, string kind, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => TenantIds.IsValid(id) && generation > 0 && MoveRecord.IsLastPart(kind) && await moves.FileAsync(id, generation, kind, ct) is { } file
                ? Results.Text(file)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "no such record in the store of this hub")))
            .RequireAuthorization(AuthSetup.Read);

        // What a target gives as `sourceGeneration`: a number above it is free at this hub.
        app.MapGet("/tenants/{id}/move/highest-generation", (string id, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => TenantIds.IsValid(id) && await moves.HighestUsedAsync(id, ct) is > 0 and var highest
                ? Results.Ok(new { id, highestGeneration = highest })
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "this hub has never used or seen this id")))
            .RequireAuthorization(AuthSetup.Read);

        // A Job that refuses says why, and nothing starts it again. An acceptance that is refused leaves the product off.
        app.MapGet("/tenants/{id}/move/jobs", (string id, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => TenantIds.IsValid(id)
                ? Results.Ok((await moves.JobsAsync(id, ct)).Select(j => new { j.Name, j.Generation, j.Mode, j.Number, succeeded = j.Counts, refused = j.Result?.Refused }))
                : TenantEndpoints.BadRequest("not a tenant id")))
            .RequireAuthorization(AuthSetup.Read);

        app.MapPost("/id-lists", (ClosingRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => body.To is null
                ? TenantEndpoints.BadRequest("to is required: the hub that onboards from now on")
                : ListView(await moves.CloseOnboardingAsync(body.To, TenantEndpoints.AuditOf(http), ct))))
            .WithMetadata(new MoveGuardMiddleware.AboutEveryId())
            .RequireAuthorization(AuthSetup.Operate);

        app.MapPost("/id-lists/received", (RecordRequest body, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => string.IsNullOrEmpty(body.Record) || body.Record.Length > MaxFile
                ? TenantEndpoints.BadRequest("record is required: the signed file as it is")
                : ListView(await moves.ReceiveListAsync(body.Record, ct))))
            .RequireAuthorization(AuthSetup.Operate);

        app.MapGet("/id-lists/{number:int}", (int number, HttpContext http, CancellationToken ct) =>
            WithMoves(http, async moves => await moves.ListFileAsync(number, ct) is { } file
                ? Results.Text(file)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "no such list in the store of this hub")))
            .RequireAuthorization(AuthSetup.Read);
    }

    /// <summary>One text, as the tenant file has it; null when nobody said, or when a name is not one.</summary>
    private static string? Columns(IReadOnlyList<string>? columns) =>
        columns is not null && columns.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList() is var sorted && sorted.All(c => c is { Length: > 0 } && !c.Contains(','))
        && string.Join(',', sorted) is var text && TenantRules.IsColumns(text) ? text : null;

    private static IResult ListView(SignedIdList signed) => Results.Accepted($"/id-lists/{signed.List.Number}",
        new { number = signed.List.Number, onboardsNow = signed.List.Target, ids = signed.List.Ids.Count });

    internal static async Task<IResult> WithMoves(HttpContext http, Func<MoveService, Task<IResult>> action)
    {
        if (http.RequestServices.GetService<MoveService>() is not { } moves)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "no move between hubs is configured (Moves:Hub)");
        }
        // A registry that may be older than the tenants repository signs nothing and opens nothing: it could give a
        // tenant away that it no longer has.
        if (!HttpMethods.IsGet(http.Request.Method) && await TenantEndpoints.UnrecordedAsync(http.RequestServices, http.RequestAborted) is { } why)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Nothing is decided", detail: why);
        }
        try
        {
            return await action(moves);
        }
        catch (MoveRefusedException e)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: e.Message);
        }
        catch (RecordStoreException e)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Nothing is decided", detail: $"{e.Message}. The same call goes on where this one stopped");
        }
    }
}

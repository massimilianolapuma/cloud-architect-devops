using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// The transitions the observer and the reconciler make, on a real PostgreSQL (task
/// services:test:db). A transition applies only to the row as it was read: a request that
/// changed the row in between wins, and the observer's change is dropped.
/// </summary>
[Trait("Category", "Database")]
public sealed class LifecycleStoreDatabaseTests : IDisposable
{
    private readonly string _connectionString;
    private readonly ApiFactory _factory;
    private readonly NpgsqlDataSource _dataSource;
    private readonly PostgresTenantRegistry _store;

    public LifecycleStoreDatabaseTests()
    {
        _connectionString = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
            ?? throw new InvalidOperationException(
                "TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
        _factory = new ApiFactory(_connectionString);
        _dataSource = NpgsqlDataSource.Create(_connectionString);
        _store = new PostgresTenantRegistry(_dataSource, TimeProvider.System);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _dataSource.Dispose();
    }

    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..20];

    private async Task<Tenant> Onboard(string id, string tier = "standard")
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", new { id, displayName = "T", env = "prod", tier });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        return (await _store.GetAsync(id, CancellationToken.None))!;
    }

    private async Task<long> Count(string sql, string id)
    {
        await using var command = _dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Transition_FromTheRowAsRead_Applies_WithEventAndOutboxEntry()
    {
        var row = await Onboard(NewId("trn"));

        var done = await _store.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null,
            new JsonObject { ["job"] = "provision-x" }, CancellationToken.None);

        Assert.True(done);
        var now = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Equal(TenantStates.Ready, now.State);
        var ready = Assert.Single(await _store.EventsAsync(row.Id, CancellationToken.None), e => e.Kind == EventKinds.Ready);
        Assert.Equal("tenant-manager", ready.Subject);
        Assert.Equal("provision-x", ready.Detail!["job"]!.GetValue<string>());
        Assert.Equal(1, await Count("SELECT count(*) FROM outbox WHERE tenant_id = @id", row.Id)); // the onboarding's only
    }

    [Fact]
    public async Task Transition_FromAStaleRow_ChangesNothing()
    {
        var row = await Onboard(NewId("stl"));
        await _factory.ClientAs("operator").PostAsync($"/tenants/{row.Id}/suspension", null);

        var done = await _store.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);

        Assert.False(done);
        Assert.Equal(TenantStates.Suspended, (await _store.GetAsync(row.Id, CancellationToken.None))!.State);
        Assert.DoesNotContain(await _store.EventsAsync(row.Id, CancellationToken.None), e => e.Kind == EventKinds.Ready);
    }

    [Fact]
    public async Task Transition_CanSetTheMovePhase_AndQueueTheNextCommit()
    {
        var row = await Onboard(NewId("mov"));
        await _store.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);
        await _factory.ClientAs("operator").PutAsJsonAsync($"/tenants/{row.Id}/tier", new { tier = "premium" });
        var migrating = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Equal((MovePhases.Close, "standard", "standard"), (migrating.MovePhase, migrating.Tier, migrating.Ring));
        Assert.True(await _store.StartCopyAsync(migrating, "premium", "premium", [], CancellationToken.None));
        Assert.False(await _store.StartCopyAsync(migrating, "premium", "premium", [], CancellationToken.None)); // the row moved on
        migrating = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Equal((MovePhases.Copy, "premium", "premium"), (migrating.MovePhase, migrating.Tier, migrating.Ring));

        var done = await _store.TransitionAsync(migrating, TenantStates.Migrating, MovePhases.Retire, EventKinds.MoveCopied,
            OutboxKinds.ChangeTier, null, null, CancellationToken.None);

        Assert.True(done);
        Assert.Equal(MovePhases.Retire, (await _store.GetAsync(row.Id, CancellationToken.None))!.MovePhase);
        Assert.Equal(3, await Count("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'change-tier'", row.Id));
    }

    [Fact]
    public async Task ATierChange_IsCalledOff_OrEndsWithASuspension_AndTheTierNeverChanged()
    {
        async Task<Tenant> Closing(string prefix)
        {
            var row = await Onboard(NewId(prefix));
            await _store.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);
            await _factory.ClientAs("operator").PutAsJsonAsync($"/tenants/{row.Id}/tier", new { tier = "premium" });
            return (await _store.GetAsync(row.Id, CancellationToken.None))!;
        }

        var closing = await Closing("cof");
        Assert.True(await _store.CallOffTierChangeAsync(closing, "it has a product", CancellationToken.None));
        var after = (await _store.GetAsync(closing.Id, CancellationToken.None))!;
        Assert.Equal((TenantStates.Provisioning, null, "standard"), (after.State, after.MovePhase, after.Tier));
        Assert.Equal("it has a product", Assert.Single(await _store.EventsAsync(closing.Id, CancellationToken.None), e => e.Kind == EventKinds.TierChangeCalledOff).Detail!["reason"]!.GetValue<string>());
        Assert.Equal(1, await Count("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'open-product'", closing.Id));

        var suspended = await Suspend((await Closing("cos")).Id);
        Assert.Equal((TenantStates.Suspended, null, "standard"), (suspended.State, suspended.MovePhase, suspended.Tier));
    }

    /// <summary>Two services, or two rounds, look at the same row at once: one of them opens the product, and there is one event and one entry.</summary>
    [Fact]
    public async Task AProductThatWaits_IsOpenedOnce_AndASuspensionTakesTheWaitAway()
    {
        var store = new PostgresTenantRegistry(_dataSource, TimeProvider.System, new ProductLayout(Apart: true));
        var audit = new Audit("olga", "r");
        var id = NewId("prw");
        var row = (await store.OnboardAsync(new NewTenant(id, "T", "prod", "standard", "pool-a", "customer", "standard"), audit, CancellationToken.None)).Tenant!;
        Assert.True(row.ProductWaits);

        var opened = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.OpenProductAsync(row, new JsonObject { ["generation"] = 1 }, CancellationToken.None)));

        Assert.Equal(1, opened.Count(o => o));
        Assert.False((await store.GetAsync(id, CancellationToken.None))!.ProductWaits);
        Assert.Single(await store.EventsAsync(id, CancellationToken.None), e => e.Kind == EventKinds.ProductOpened);
        Assert.Equal(1, await Count("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'open-product'", id));

        await store.SuspendAsync(id, audit, CancellationToken.None);
        Assert.True((await store.ResumeAsync(id, audit, CancellationToken.None)).Tenant!.ProductWaits);
        Assert.True((await store.GetAsync(id, CancellationToken.None))!.ProductWaits);
        await store.SuspendAsync(id, audit, CancellationToken.None);
        Assert.Equal(0, await Count("SELECT count(*) FROM tenants WHERE id = @id AND product_waits", id));
    }

    private async Task<Tenant> Suspend(string id)
    {
        await _factory.ClientAs("operator").PostAsync($"/tenants/{id}/suspension", null);
        return (await _store.GetAsync(id, CancellationToken.None))!;
    }

    [Fact]
    public async Task SuspensionApplied_OnTheRowAsRead_IsKept_UntilTheResume()
    {
        var row = await Suspend((await Onboard(NewId("sap"))).Id);
        Assert.Null(row.SuspensionAppliedAt);

        Assert.True(await _store.SuspensionAppliedAsync(row, new JsonObject { ["tenantsRevision"] = "abc" }, CancellationToken.None));

        Assert.NotNull((await _store.GetAsync(row.Id, CancellationToken.None))!.SuspensionAppliedAt);
        Assert.Contains(await _store.EventsAsync(row.Id, CancellationToken.None), e => e.Kind == EventKinds.SuspensionApplied);
        await _factory.ClientAs("operator").DeleteAsync($"/tenants/{row.Id}/suspension");
        Assert.Null((await _store.GetAsync(row.Id, CancellationToken.None))!.SuspensionAppliedAt);
    }

    /// <summary>State and generation are the same again: only the time of the request tells the two suspensions apart.</summary>
    [Fact]
    public async Task SuspensionApplied_OfAnEarlierSuspension_IsNotWrittenOnALaterOne()
    {
        var first = await Suspend((await Onboard(NewId("aba"))).Id);
        await _factory.ClientAs("operator").DeleteAsync($"/tenants/{first.Id}/suspension");
        await Suspend(first.Id);

        Assert.False(await _store.SuspensionAppliedAsync(first, [], CancellationToken.None));
        Assert.Null((await _store.GetAsync(first.Id, CancellationToken.None))!.SuspensionAppliedAt);
    }

    [Fact]
    public async Task AnApprovedOffboarding_KeepsItsPurgeDate_WhenThePurgeStarts()
    {
        var row = await Suspend((await Onboard(NewId("prg"))).Id);
        await _factory.ClientAs("offboarder", "alice").DeleteAsync($"/tenants/{row.Id}");
        await _factory.ClientAs("offboarder", "bob").PostAsync($"/tenants/{row.Id}/offboarding/approval", null);
        row = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.NotNull(row.PurgeAfter);

        Assert.True(await _store.TransitionAsync(row, TenantStates.Deleting, null, EventKinds.PurgeStarted, OutboxKinds.Purge, null, null, CancellationToken.None));

        var deleting = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Equal((TenantStates.Deleting, row.PurgeAfter), (deleting.State, deleting.PurgeAfter));
    }

    /// <summary>What binds a push to its row: a suspension asked for while the push runs is written after it, and a push from an old row does not run.</summary>
    [Fact]
    public async Task WhileARowIsHeld_ARequestWaits_AndAnOldRowIsNotHeld()
    {
        var row = await Onboard(NewId("grd"));
        Task<HttpResponseMessage>? request = null;

        Assert.True(await _store.WhileUnchangedAsync(row, async ct =>
        {
            request = _factory.ClientAs("operator").PostAsync($"/tenants/{row.Id}/suspension", null, ct);
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2), ct));
            Assert.False(request.IsCompleted);
            Assert.Equal(TenantStates.Provisioning, (await _store.GetAsync(row.Id, ct))!.State); // a read does not wait for the row; the service itself never reads in here
        }, CancellationToken.None));

        Assert.Equal(System.Net.HttpStatusCode.Accepted, (await request!).StatusCode);
        Assert.Equal(TenantStates.Suspended, (await _store.GetAsync(row.Id, CancellationToken.None))!.State);
        Assert.False(await _store.WhileUnchangedAsync(row, _ => throw new InvalidOperationException("ran on an old row"), CancellationToken.None));
    }

    [Fact]
    public async Task Hold_AndItsEnd_ChangeTheRowOnce_AndRestartTheDeadline()
    {
        var row = await Onboard(NewId("hld"));

        Assert.True(await _store.HoldAsync(row, "a window is closed", CancellationToken.None));
        var held = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Equal(("a window is closed", row.UpdatedAt), (held.HeldReason, held.UpdatedAt));
        Assert.True(await _store.HoldAsync(held, null, CancellationToken.None));

        var free = (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Null(free.HeldSince);
        Assert.True(free.UpdatedAt > row.UpdatedAt);
        Assert.False(await _store.HoldAsync(held, "late", CancellationToken.None)); // the row moved on
    }

    [Fact]
    public async Task Reonboarding_ADeletedId_ClearsTheMovePhase()
    {
        var row = await Onboard(NewId("ron"), "premium");
        await _store.TransitionAsync(row, TenantStates.Deleted, MovePhases.Retire, EventKinds.Deleted, null, null, null, CancellationToken.None);

        var again = await Onboard(row.Id);

        Assert.Equal(2, again.Generation);
        Assert.Null(again.MovePhase);
    }

    [Fact]
    public async Task RecordEvent_ReturnsItsId_WithShaAndDetail()
    {
        var row = await Onboard(NewId("rec"));

        var id = await _store.RecordEventAsync(row.Id, row.Generation, EventKinds.PurgeVerified, "abc123",
            new JsonObject { ["verified"] = new JsonArray("a", "b") }, CancellationToken.None);

        var evt = Assert.Single(await _store.EventsAsync(row.Id, CancellationToken.None), e => e.Id == id);
        Assert.Equal(EventKinds.PurgeVerified, evt.Kind);
        Assert.Equal("abc123", evt.CommitSha);
        Assert.Equal(2, evt.Detail!["verified"]!.AsArray().Count);
    }

    [Fact]
    public async Task TenantsWithPendingOutbox_NamesOnlyTenantsWithAnEntryNotProcessed()
    {
        var pending = await Onboard(NewId("pnd"));
        var done = await Onboard(NewId("dne"));
        await using (var command = _dataSource.CreateCommand("UPDATE outbox SET processed_at = now() WHERE tenant_id = @id"))
        {
            command.Parameters.AddWithValue("id", done.Id);
            await command.ExecuteNonQueryAsync();
        }

        var names = await _store.TenantsWithPendingOutboxAsync(CancellationToken.None);

        Assert.Contains(pending.Id, names);
        Assert.DoesNotContain(done.Id, names);
    }

    /// <summary>The two columns of the logins (ADR 0014): written by every way that a row goes, read back the same, and settled once.</summary>
    [Fact]
    public async Task TheLogins_AreStored_SettledOnce_AndKeptByASuspension()
    {
        var row = await Onboard(NewId("log"));
        await _store.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);
        async Task<Tenant> Now() => (await _store.GetAsync(row.Id, CancellationToken.None))!;
        Assert.Equal((null, null), ((await Now()).Logins, (await Now()).LoginsLeave));

        Assert.Equal(System.Net.HttpStatusCode.Accepted, (await _factory.ClientAs("operator").PutAsJsonAsync($"/tenants/{row.Id}/logins", new { logins = new[] { "1.8", "1.7" } })).StatusCode);
        var asked = await Now();
        Assert.Equal((TenantStates.Ready, "1.8, 1.7", "owner"), (asked.State, $"{asked.Logins}", $"{asked.LoginsLeave}"));
        Assert.Matches("^[0-9a-f]{8}$", asked.LoginsRequest);
        Assert.Equal(asked, await Now()); // the lists are made anew at every read, and the row is the same

        await Suspend(row.Id);
        await _factory.ClientAs("operator").DeleteAsync($"/tenants/{row.Id}/suspension");
        Assert.Equal(("1.8, 1.7", "owner"), ($"{(await Now()).Logins}", $"{(await Now()).LoginsLeave}"));
        await _store.TransitionAsync(await Now(), TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);

        var waits = await Now();
        Assert.Equal(1, (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _store.SettleLoginsAsync(waits, [], CancellationToken.None)))).Count(done => done));
        Assert.Equal((TenantStates.Ready, "none"), ((await Now()).State, $"{(await Now()).LoginsLeave}"));
        Assert.True(await _store.SettleLoginsAsync(await Now(), [], CancellationToken.None));
        Assert.Equal((null, asked.LoginsRequest), ((await Now()).LoginsLeave, (await Now()).LoginsRequest));
        Assert.Equal(2, await Count("SELECT count(*) FROM outbox WHERE tenant_id = @id AND kind = 'change-logins'", row.Id));
        Assert.Single(await _store.EventsAsync(row.Id, CancellationToken.None), e => e.Kind == EventKinds.LoginsSettled);
    }
}

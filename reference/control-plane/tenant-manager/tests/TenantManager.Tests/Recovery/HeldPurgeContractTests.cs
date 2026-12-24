using System.Net;
using System.Net.Http.Json;
using TenantManager.Api.Domain;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Recovery;

/// <summary>
/// The two ways out of a held purge (platform recovery, revision 5): confirmed for one tenant and one
/// generation, or withdrawn by two people. No ordinary request opens it.
/// </summary>
public sealed class HeldPurgeContractTests : IDisposable
{
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private void Seed(bool held = true, int generation = 2)
    {
        var row = new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, generation, DateTimeOffset.UtcNow)
        {
            SuspensionAppliedAt = DateTimeOffset.UtcNow,
            HeldPurge = held ? new HeldPurge(generation, DateTimeOffset.UtcNow, "INC-1: registry purge/2") : null,
        };
        _factory.Fake.Seed(row);
        _factory.Fake.AddEvent("acme", generation, held ? EventKinds.PurgeHeld : EventKinds.PurgeDateCleared, "tenant-manager");
    }

    private Task<HttpResponseMessage> Send(string path, object body, string subject = "alice", string role = "offboarder") =>
        _factory.ClientAs(role, subject).PostAsJsonAsync($"/tenants/acme/held-purge/{path}", body);

    private Tenant Row() => _factory.Fake.GetAsync("acme", CancellationToken.None).Result!;

    private static async Task<string> Detail(HttpResponseMessage response) => (await ContractTests.Json(response)).GetProperty("detail").GetString()!;

    [Fact]
    public async Task TheOrdinaryResume_IsRefused_AndSaysWhy()
    {
        Seed();

        var response = await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("a purge of generation 2 is held", await Detail(response));
        Assert.NotNull(Row().HeldPurge);
    }

    /// <summary>The mark alone is enough, also when the newest event is a suspension by an operator.</summary>
    [Fact]
    public async Task TheMarkAlone_RefusesTheResume()
    {
        Seed();
        _factory.Fake.AddEvent("acme", 2, EventKinds.Suspended, "operator-1");

        Assert.Equal(HttpStatusCode.Conflict, (await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);
    }

    [Fact]
    public async Task AnOffboardingRequestFromBefore_CannotBeApprovedWhileThePurgeIsHeld()
    {
        Seed();
        _factory.Fake.AddEvent("acme", 2, EventKinds.OffboardingRequested, "carol");

        var response = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Null(Row().PurgeAfter);
    }

    [Fact]
    public async Task TheTenantShowsTheHeldPurge_AndATenantWithoutOne_LooksAsBefore()
    {
        Seed();
        var held = (await ContractTests.Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"))).GetProperty("heldPurge");
        Assert.Equal(2, held.GetProperty("generation").GetInt32());

        Seed(held: false);
        Assert.False((await ContractTests.Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"))).TryGetProperty("heldPurge", out _));
    }

    [Fact]
    public async Task Confirmed_ByTenantAndGeneration_MayBePurged_OnceTheSuspensionIsSeenAppliedAgain()
    {
        Seed();

        var response = await Send("confirmation", new { generation = 2 });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var row = Row();
        Assert.Null(row.HeldPurge);
        Assert.NotNull(row.PurgeAfter);
        Assert.Null(row.SuspensionAppliedAt);
        Assert.Equal(TenantStates.Suspended, row.State);
        var confirmed = _factory.Fake.Events[^1];
        Assert.Equal((EventKinds.PurgeConfirmed, "alice", 2), (confirmed.Kind, confirmed.Subject, confirmed.Generation));
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);
    }

    [Theory]
    [InlineData("confirmation")]
    [InlineData("withdrawal")]
    [InlineData("withdrawal/approval")]
    public async Task AnotherGeneration_IsRefused(string path)
    {
        Seed();
        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal", new { generation = 2 }, "carol")).StatusCode);

        var response = await Send(path, new { generation = 1 });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.NotNull(Row().HeldPurge);
        Assert.Null(Row().PurgeAfter);
    }

    [Theory]
    [InlineData("confirmation")]
    [InlineData("withdrawal")]
    [InlineData("withdrawal/approval")]
    public async Task WithoutAGeneration_Returns400_AndWithoutTheRole403(string path)
    {
        Seed();

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(path, new { generation = 2 }, role: "operator")).StatusCode);
    }

    [Fact]
    public async Task Withdrawn_ByTwoPeople_LeavesAnOrdinarySuspension()
    {
        Seed();
        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal", new { generation = 2 })).StatusCode);
        Assert.NotNull(Row().HeldPurge);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("withdrawal/approval", new { generation = 2 })).StatusCode);
        Assert.NotNull(Row().HeldPurge);

        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal/approval", new { generation = 2 }, "bob")).StatusCode);

        Assert.Null(Row().HeldPurge);
        Assert.Null(Row().PurgeAfter);
        Assert.Equal(TenantStates.Suspended, Row().State);
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);
    }

    [Fact]
    public async Task AWithdrawalThatNobodyAskedFor_CannotBeApproved()
    {
        Seed();

        Assert.Equal(HttpStatusCode.Conflict, (await Send("withdrawal/approval", new { generation = 2 }, "bob")).StatusCode);
        Assert.NotNull(Row().HeldPurge);
    }

    /// <summary>A purge held again after an earlier withdrawal request: that request is of another decision.</summary>
    [Fact]
    public async Task AWithdrawalRequest_DoesNotOutliveTheHoldItWasMadeFor()
    {
        Seed();
        await Send("withdrawal", new { generation = 2 });
        _factory.Fake.AddEvent("acme", 2, EventKinds.PurgeHeld, "tenant-manager");

        Assert.Equal(HttpStatusCode.Conflict, (await Send("withdrawal/approval", new { generation = 2 }, "bob")).StatusCode);
    }

    [Fact]
    public async Task AnOffboardingRequestFromBefore_IsClosedByTheWithdrawal()
    {
        Seed(held: false);
        _factory.Fake.AddEvent("acme", 2, EventKinds.OffboardingRequested, "carol");
        Seed();
        await Send("withdrawal", new { generation = 2 });
        await Send("withdrawal/approval", new { generation = 2 }, "bob");

        var response = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    /// <summary>An approved offboarding whose date the comparison cleared waits for the same two answers.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApprovedOffboardingWhoseDateWasCleared_IsConfirmedOrWithdrawnInTheSameWay(bool confirm)
    {
        Seed(held: false);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);

        if (confirm)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await Send("confirmation", new { generation = 2 })).StatusCode);
            Assert.NotNull(Row().PurgeAfter);
            return;
        }
        await Send("withdrawal", new { generation = 2 });
        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal/approval", new { generation = 2 }, "bob")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);
    }

    [Fact]
    public async Task WithoutAPurgeThatWaits_ThereIsNothingToConfirm()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, 2, DateTimeOffset.UtcNow));
        _factory.Fake.AddEvent("acme", 2, EventKinds.Suspended, "operator-1");

        Assert.Equal(HttpStatusCode.Conflict, (await Send("confirmation", new { generation = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send("withdrawal", new { generation = 2 })).StatusCode);
    }
}

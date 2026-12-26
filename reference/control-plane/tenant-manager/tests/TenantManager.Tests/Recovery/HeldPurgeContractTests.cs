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
    private readonly ApiFactory _factory = new(graceDays: 30);

    public void Dispose() => _factory.Dispose();

    private void Seed(bool held = true, int generation = 2, DateTimeOffset? notBefore = null)
    {
        var row = new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, generation, DateTimeOffset.UtcNow)
        {
            SuspensionAppliedAt = DateTimeOffset.UtcNow,
            HeldPurge = held ? new HeldPurge(generation, DateTimeOffset.UtcNow, "INC-1: registry purge/2") : null,
            PurgeNotBefore = notBefore,
        };
        _factory.Fake.Seed(row);
        _factory.Fake.AddEvent("acme", generation, held ? EventKinds.PurgeHeld : EventKinds.OffboardingApproved, "tenant-manager");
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
        Seed(notBefore: Now.AddDays(9));
        Assert.Equal(Now.AddDays(9), (await ContractTests.Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"))).GetProperty("purgeNotBefore").GetDateTimeOffset());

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

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    /// <summary>A confirmation answers "may it be purged", not "sooner": what was left of the grace period stays.</summary>
    [Fact]
    public async Task Confirmed_BeforeTheDateOfItsApproval_IsPurgedOnThatDate()
    {
        var approvedFor = Now.AddDays(29);
        Seed(notBefore: approvedFor);

        Assert.Equal(HttpStatusCode.Accepted, (await Send("confirmation", new { generation = 2 })).StatusCode);

        Assert.Equal(approvedFor, Row().PurgeAfter);
        Assert.Null(Row().PurgeNotBefore);
    }

    [Fact]
    public async Task Confirmed_AfterTheDateOfItsApproval_MayBePurgedNow()
    {
        Seed(notBefore: Now.AddDays(-3));

        await Send("confirmation", new { generation = 2 });

        Assert.InRange(Row().PurgeAfter!.Value, Now.AddMinutes(-1), DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Confirmed_WithoutAKnownDate_HasAWholeGracePeriod()
    {
        Seed();

        await Send("confirmation", new { generation = 2 });

        Assert.InRange(Row().PurgeAfter!.Value, Now.AddDays(30).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    [Fact]
    public async Task ConfirmedTwice_TheDateDoesNotMove()
    {
        Seed();
        await Send("confirmation", new { generation = 2 });
        var date = Row().PurgeAfter;

        var again = await Send("confirmation", new { generation = 2 }, "bob");

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("is confirmed for", await Detail(again));
        Assert.Equal(date, Row().PurgeAfter);
    }

    /// <summary>A confirmed purge can still be withdrawn while it waits for its date; its date must not survive that.</summary>
    [Fact]
    public async Task AConfirmedPurge_IsWithdrawnByTwoPeople_AndNothingOfItIsLeft()
    {
        Seed(notBefore: Now.AddDays(9));
        await Send("confirmation", new { generation = 2 });

        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal", new { generation = 2 }, "carol")).StatusCode);
        Assert.Equal("carol", Row().PurgeWithdrawalBy);
        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal/approval", new { generation = 2 }, "bob")).StatusCode);

        Assert.Equal((null, null, null), (Row().PurgeAfter, Row().PurgeNotBefore, Row().PurgeWithdrawalBy));
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);
    }

    /// <summary>Refused by a second person, not by the one who asked: the purge goes on as it was.</summary>
    [Fact]
    public async Task ARefusedWithdrawal_LeavesThePurgeAsItWas()
    {
        Seed(notBefore: Now.AddDays(9));
        await Send("confirmation", new { generation = 2 });
        var date = Row().PurgeAfter;
        await Send("withdrawal", new { generation = 2 }, "carol");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send("withdrawal/refusal", new { generation = 2 }, "carol")).StatusCode);
        Assert.Equal("carol", Row().PurgeWithdrawalBy);
        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal/refusal", new { generation = 2 }, "bob")).StatusCode);

        Assert.Equal((date, null), (Row().PurgeAfter, Row().PurgeWithdrawalBy));
        Assert.Equal(HttpStatusCode.Conflict, (await Send("withdrawal/approval", new { generation = 2 }, "dave")).StatusCode);
    }

    /// <summary>As before: an offboarding that no recovery touched is not withdrawn by this call.</summary>
    [Fact]
    public async Task AnOrdinaryApprovedOffboarding_IsNotWithdrawnHere()
    {
        Seed(held: false);
        _factory.Fake.Seed(Row() with { PurgeAfter = Now.AddDays(9) });

        Assert.Equal(HttpStatusCode.Conflict, (await Send("withdrawal", new { generation = 2 })).StatusCode);
    }

    [Fact]
    public async Task WhileAWithdrawalIsOpen_TheConfirmationIsRefused()
    {
        Seed(notBefore: Now.AddDays(-3));
        await Send("withdrawal", new { generation = 2 });

        var response = await Send("confirmation", new { generation = 2 }, "bob");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("alice asked to withdraw", await Detail(response));
        Assert.NotNull(Row().HeldPurge);
        Assert.Null(Row().PurgeAfter);
    }

    [Theory]
    [InlineData("confirmation")]
    [InlineData("withdrawal")]
    [InlineData("withdrawal/approval")]
    [InlineData("withdrawal/refusal")]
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
    [InlineData("withdrawal/refusal")]
    public async Task WithoutAGeneration_Returns400_AndWithoutTheRole403(string path)
    {
        Seed();

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(path, new { generation = 2 }, role: "operator")).StatusCode);
    }

    [Fact]
    public async Task Withdrawn_ByTwoPeople_LeavesAnOrdinarySuspension()
    {
        Seed(notBefore: Now.AddDays(9));
        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal", new { generation = 2 })).StatusCode);
        Assert.NotNull(Row().HeldPurge);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("withdrawal/approval", new { generation = 2 })).StatusCode);
        Assert.NotNull(Row().HeldPurge);

        Assert.Equal(HttpStatusCode.Accepted, (await Send("withdrawal/approval", new { generation = 2 }, "bob")).StatusCode);

        Assert.Null(Row().HeldPurge);
        Assert.Null(Row().PurgeAfter);
        Assert.Null(Row().PurgeNotBefore);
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

    /// <summary>An offboarding approved before the registry kept a date waits for the same two answers.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApprovedOffboardingWithoutADate_IsConfirmedOrWithdrawnInTheSameWay(bool confirm)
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

    private Task<HttpResponseMessage> Restored(object body, string role = "offboarder") =>
        _factory.ClientAs(role, "alice").PostAsJsonAsync("/tenants/acme/data-restoration", body);

    /// <summary>
    /// The purge had dropped the database before it was held. Withdrawn, the tenant is an ordinary suspension
    /// without its data: a sync has made an empty database, and a resume would open that.
    /// </summary>
    [Theory]
    [InlineData(TenantData.Gone)]
    [InlineData(TenantData.Unknown)]
    public async Task WithTheDataGone_AWithdrawnPurge_IsNotResumed_UntilARestoreIsRecorded(string data)
    {
        Seed();
        _factory.Fake.Seed(Row() with { DataGone = data });
        await Send("withdrawal", new { generation = 2 });
        await Send("withdrawal/approval", new { generation = 2 }, "bob");
        Assert.Equal(data, Row().DataGone);
        var shown = await ContractTests.Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"));
        Assert.Equal(data, shown.GetProperty("dataGone").GetString());

        var refused = await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("restore", await Detail(refused));

        Assert.Equal(HttpStatusCode.Forbidden, (await Restored(new { generation = 2 }, "operator")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Restored(new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Restored(new { generation = 1 })).StatusCode);
        Assert.Equal(data, Row().DataGone);

        Assert.Equal(HttpStatusCode.Accepted, (await Restored(new { generation = 2 })).StatusCode);
        Assert.Null(Row().DataGone);
        var recorded = _factory.Fake.Events[^1];
        Assert.Equal((EventKinds.DataRestored, "alice", 2), (recorded.Kind, recorded.Subject, recorded.Generation));
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator", "bob").DeleteAsync("/tenants/acme/suspension")).StatusCode);
    }

    [Fact]
    public async Task ARestore_IsNotRecorded_WhereNoDataIsMissing_OrWhereAPurgeIsAboutToRun()
    {
        Seed();
        Assert.Equal(HttpStatusCode.Conflict, (await Restored(new { generation = 2 })).StatusCode);

        _factory.Fake.Seed(Row() with { DataGone = TenantData.Gone });
        await Send("confirmation", new { generation = 2 });
        Assert.Equal(TenantData.Gone, Row().DataGone);
        Assert.Equal(HttpStatusCode.Conflict, (await Restored(new { generation = 2 })).StatusCode);
    }

    /// <summary>A tenant without its data can still be offboarded in the ordinary way.</summary>
    [Fact]
    public async Task WithTheDataGone_TheTenantCanBeOffboardedAgain()
    {
        Seed();
        _factory.Fake.Seed(Row() with { DataGone = TenantData.Gone });
        await Send("withdrawal", new { generation = 2 });
        await Send("withdrawal/approval", new { generation = 2 }, "bob");

        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null)).StatusCode);
        Assert.NotNull(Row().PurgeAfter);
    }

    private void SeedLost(params string[] ids)
    {
        foreach (var id in ids)
        {
            _factory.Fake.Seed(new Tenant(id, id, TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, 1, DateTimeOffset.UtcNow) { DataGone = TenantData.Gone });
            _factory.Fake.AddEvent(id, 1, EventKinds.Suspended, "tenant-manager");
        }
    }

    private Task<HttpResponseMessage> RestoredAll(object body, string role = "offboarder") => _factory.ClientAs(role, "alice").PostAsJsonAsync("/data-restorations", body);

    private string[] Marks(params string[] ids) => ids.Select(id => _factory.Fake.GetAsync(id, CancellationToken.None).Result!.DataGone ?? "none").ToArray();

    /// <summary>After a lost cluster there may be hundreds: one step, and each tenant named with its generation.</summary>
    [Fact]
    public async Task TheRestoreOfSeveralTenants_IsRecordedInOneStep_EachWithItsOwnEvent()
    {
        SeedLost("acme", "globex", "initech");

        var response = await RestoredAll(new { tenants = new[] { new { id = "globex", generation = 1 }, new { id = "acme", generation = 1 } } });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["none", "none", TenantData.Gone], Marks("acme", "globex", "initech")); // the third was not named
        var events = _factory.Fake.Events.Where(e => e.Kind == EventKinds.DataRestored).ToList();
        Assert.Equal(["acme", "globex"], events.Select(e => e.TenantId).Order().ToArray());
        Assert.All(events, e => Assert.Equal(("alice", 1), (e.Subject, e.Generation)));
        Assert.Single(events.Select(e => e.RequestId).Distinct()); // one step can be found again as one
    }

    [Fact]
    public async Task IfOneOfThemIsRefused_NoneIsRecorded_AndTheAnswerSaysWhich()
    {
        SeedLost("acme", "globex");

        var response = await RestoredAll(new { tenants = new[] { new { id = "acme", generation = 1 }, new { id = "globex", generation = 2 }, new { id = "nobody", generation = 1 } } });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var detail = await Detail(response);
        Assert.Contains("globex", detail);
        Assert.Contains("nobody", detail);
        Assert.DoesNotContain("acme", detail);
        Assert.Equal([TenantData.Gone, TenantData.Gone], Marks("acme", "globex"));
        Assert.DoesNotContain(_factory.Fake.Events, e => e.Kind == EventKinds.DataRestored);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"tenants":[]}""")]
    [InlineData("""{"tenants":"all"}""")]
    [InlineData("""{"tenants":["all"]}""")]
    [InlineData("""{"all":true}""")]
    [InlineData("""{"tenants":[null]}""")]
    [InlineData("""{"tenants":[{"id":"acme"}]}""")]
    [InlineData("""{"tenants":[{"id":"*","generation":1}]}""")]
    [InlineData("""{"tenants":[{"generation":1}]}""")]
    [InlineData("""{"tenants":[{"id":"acme","generation":1},{"id":"acme","generation":1}]}""")]
    public async Task ThereIsNoAll_AndNothingIsLeftUnsaid(string body)
    {
        SeedLost("acme");

        var response = await _factory.ClientAs("offboarder").PostAsync("/data-restorations", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([TenantData.Gone], Marks("acme"));
    }

    [Fact]
    public async Task TheOperatorAlone_DoesNotRecordRestores()
    {
        SeedLost("acme");
        Assert.Equal(HttpStatusCode.Forbidden, (await RestoredAll(new { tenants = new[] { new { id = "acme", generation = 1 } } }, "operator")).StatusCode);
    }

    private Task<HttpResponseMessage> ResumeAs(string subject) => _factory.ClientAs("operator", subject).DeleteAsync("/tenants/acme/suspension");

    /// <summary>
    /// One person with two roles, in two tokens, or in one: the subject is the same, and that is what counts.
    /// Whoever says that the data is back is not the one who opens the tenant on it.
    /// </summary>
    [Fact]
    public async Task WhoRecordedTheRestore_DoesNotResumeTheTenant_AndAnotherPersonDoes()
    {
        SeedLost("acme", "globex");
        await RestoredAll(new { tenants = new[] { new { id = "acme", generation = 1 } } }); // alice, as offboarder

        var refused = await ResumeAs("alice"); // alice, with another token, as operator

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("alice recorded the restore of generation 1", await Detail(refused));
        Assert.Equal(TenantStates.Suspended, Row().State);
        Assert.Equal(HttpStatusCode.Accepted, (await ResumeAs("Alice")).StatusCode); // another subject: compared exactly
    }

    [Fact]
    public async Task ARestoreRecordedForOneTenant_SaysNothingOfAnother()
    {
        SeedLost("acme", "globex");
        await _factory.ClientAs("offboarder", "alice").PostAsJsonAsync("/tenants/globex/data-restoration", new { generation = 1 });
        await _factory.ClientAs("offboarder", "bob").PostAsJsonAsync("/tenants/acme/data-restoration", new { generation = 1 });

        Assert.Equal(HttpStatusCode.Accepted, (await ResumeAs("alice")).StatusCode);
    }

    /// <summary>It holds until the tenant was active again, which the observer says: a resume alone does not end it.</summary>
    [Theory]
    [InlineData(false, HttpStatusCode.Conflict)]
    [InlineData(true, HttpStatusCode.Accepted)]
    public async Task OnceTheTenantWasActiveAgain_TheRuleHasEnded(bool wasActive, HttpStatusCode expected)
    {
        SeedLost("acme");
        await RestoredAll(new { tenants = new[] { new { id = "acme", generation = 1 } } });
        await ResumeAs("bob");
        if (wasActive)
        {
            await _factory.Fake.TransitionAsync(Row(), TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);
        }
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator", "bob").PostAsync("/tenants/acme/suspension", null)).StatusCode);

        Assert.Equal(expected, (await ResumeAs("alice")).StatusCode);
    }

    /// <summary>The data was lost and restored twice before anybody opened the tenant: both who recorded it are out.</summary>
    [Fact]
    public async Task EverybodyWhoRecordedARestoreSince_IsRefused()
    {
        SeedLost("acme");
        await RestoredAll(new { tenants = new[] { new { id = "acme", generation = 1 } } });
        _factory.Fake.Seed(Row() with { DataGone = TenantData.Gone });
        await _factory.ClientAs("offboarder", "bob").PostAsJsonAsync("/tenants/acme/data-restoration", new { generation = 1 });

        Assert.Equal(HttpStatusCode.Conflict, (await ResumeAs("alice")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ResumeAs("bob")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await ResumeAs("carol")).StatusCode);
    }

    /// <summary>A subject that is nearly another's would be another person: such a token is no token.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" alice")]
    [InlineData("alice ")]
    [InlineData("alice\t")]
    [InlineData("alice\n")]
    public async Task ATokenWhoseSubjectIsEmptyOrPadded_IsRefused(string subject)
    {
        SeedLost("acme");
        await RestoredAll(new { tenants = new[] { new { id = "acme", generation = 1 } } }); // alice

        Assert.Equal(HttpStatusCode.Unauthorized, (await ResumeAs(subject)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.ClientAs("reader", subject).GetAsync("/tenants/acme")).StatusCode);
        Assert.Equal(TenantStates.Suspended, Row().State);
    }
}

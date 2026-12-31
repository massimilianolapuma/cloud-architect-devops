using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// HTTP contract with the fake registry (task services:test). What depends on
/// the database's uniqueness constraint is in <see cref="RegistryDatabaseTests"/>.
/// </summary>
public sealed class ContractTests : IDisposable
{
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static object Body(string id, string tier = "standard", string displayName = "Acme S.p.A.", string? env = "prod") =>
        new { id, displayName, env, tier };

    internal static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Post_ValidTenant_Returns202AndProvisioning_AndQueuesOneOutboxEntry()
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await Json(response);
        Assert.Equal("acme", json.GetProperty("id").GetString());
        Assert.Equal("standard", json.GetProperty("tier").GetString());
        Assert.Equal("provisioning", json.GetProperty("state").GetString());
        Assert.Equal("/tenants/acme", response.Headers.Location?.OriginalString);
        var entry = Assert.Single(_factory.Fake.Outbox);
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.Onboard), entry);
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("test")]
    [InlineData("preprod")]
    [InlineData("prod")]
    public async Task Post_KeepsTheEnvironment_AndTheClusterChosenAtCreation(string env)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme", env: env));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"));
        Assert.Equal(env, json.GetProperty("env").GetString());
        Assert.Equal("pool-a", json.GetProperty("cluster").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("production")]
    [InlineData("Prod")]
    public async Task Post_WithoutAKnownEnvironment_Returns400_NamingTheField(string? env)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme", env: env));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("env must be", (await Json(response)).GetProperty("detail").GetString());
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Fact]
    public async Task Post_NamingACluster_IsRefused_NotIgnored()
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants",
            new { id = "acme", displayName = "Acme", env = "prod", tier = "standard", cluster = "pool-b" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Theory]
    [InlineData("cluster", "pool-b", "move between clusters")]
    [InlineData("env", "test", "environment")]
    public async Task Put_ClusterOrEnvironment_Returns409_WithTheReason(string field, string value, string reason)
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));

        var response = await _factory.ClientAs("operator")
            .PutAsJsonAsync($"/tenants/acme/{field}", new Dictionary<string, string> { [field] = value });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(reason, (await Json(response)).GetProperty("detail").GetString());
        Assert.Single(_factory.Fake.Outbox); // only the onboarding entry
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.ClientAs("operator")
            .PutAsJsonAsync($"/tenants/nobody/{field}", new Dictionary<string, string> { [field] = value })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.ClientAs("reader")
            .PutAsJsonAsync($"/tenants/acme/{field}", new Dictionary<string, string> { [field] = value })).StatusCode);
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("a_b")]
    [InlineData("ab")]
    [InlineData("abcdefghijklmnopqrstuvwxyz01234")] // 31 characters
    [InlineData("x;drop table t")]
    [InlineData("-ab")]
    [InlineData("a--b")]
    [InlineData("ab-")]
    [InlineData("")]
    [InlineData("acme\n")] // `$` also matches before a last line feed
    public async Task Post_InvalidId_Returns400(string id)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Theory]
    [InlineData("abc")] // 3 characters, the shortest valid
    [InlineData("abcdefghijklmnopqrstuvwxyz0123")] // 30 characters, the longest valid
    [InlineData("a-b")]
    public async Task Post_BoundaryIds_Returns202(string id)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body(id));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("dedicated")]
    [InlineData("Standard")]
    [InlineData("")]
    public async Task Post_UnknownTier_Returns400(string tier)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme", tier));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Post_EmptyDisplayName_Returns400(string displayName)
    {
        var response = await _factory.ClientAs("operator")
            .PostAsJsonAsync("/tenants", Body("acme", displayName: displayName));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_Unknown_Returns404()
    {
        var response = await _factory.ClientAs("reader").GetAsync("/tenants/nobody");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_ReturnsGeneration()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme", "premium"));

        var response = await _factory.ClientAs("reader").GetAsync("/tenants/acme");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await Json(response);
        Assert.Equal("acme", json.GetProperty("id").GetString());
        Assert.Equal("Acme S.p.A.", json.GetProperty("displayName").GetString());
        Assert.Equal("premium", json.GetProperty("tier").GetString());
        Assert.Equal("provisioning", json.GetProperty("state").GetString());
        Assert.Equal(1, json.GetProperty("generation").GetInt32());
    }

    [Fact]
    public async Task List_IsOrderedById()
    {
        var operatorClient = _factory.ClientAs("operator");
        foreach (var id in new[] { "umbrella", "acme", "globex" })
        {
            await operatorClient.PostAsJsonAsync("/tenants", Body(id));
        }

        var json = await Json(await _factory.ClientAs("reader").GetAsync("/tenants"));

        Assert.Equal(["acme", "globex", "umbrella"],
            json.EnumerateArray().Select(t => t.GetProperty("id").GetString()!).ToArray());
    }

    [Fact]
    public async Task PutTier_WhenNotReady_Returns409()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));

        var response = await _factory.ClientAs("operator")
            .PutAsJsonAsync("/tenants/acme/tier", new { tier = "premium" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Single(_factory.Fake.Outbox);
    }

    [Fact]
    public async Task PutTier_WhenReady_Returns202_SetsMigrating_AndQueuesChangeTier()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs("operator")
            .PutAsJsonAsync("/tenants/acme/tier", new { tier = "premium" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await Json(response);
        Assert.Equal("standard", json.GetProperty("tier").GetString()); // tier and ring change with the copy, once no product is found
        Assert.True(json.GetProperty("productWaits").GetBoolean());
        Assert.Equal("migrating", json.GetProperty("state").GetString());
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.ChangeTier), Assert.Single(_factory.Fake.Outbox));
    }

    [Fact]
    public async Task PutTier_WhenTheNewTierIsPlacedOnAnotherCluster_Returns409_AndChangesNothing()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-b", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs("operator")
            .PutAsJsonAsync("/tenants/acme/tier", new { tier = "premium" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var reason = (await Json(response)).GetProperty("detail").GetString();
        Assert.Contains("pool-a", reason);
        Assert.Contains("pool-b", reason);
        Assert.Empty(_factory.Fake.Outbox);
        Assert.Equal(TenantStates.Ready, (await _factory.Fake.GetAsync("acme", CancellationToken.None))!.State);
    }

    [Fact]
    public async Task PutTier_Unknown_Returns404()
    {
        var response = await _factory.ClientAs("operator")
            .PutAsJsonAsync("/tenants/nobody/tier", new { tier = "premium" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Delete_WithoutApproval_ChangesNothing()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));

        var response = await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var tenant = await Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"));
        Assert.Equal("provisioning", tenant.GetProperty("state").GetString());
        Assert.Single(_factory.Fake.Outbox); // only the onboarding entry
        Assert.Contains(_factory.Fake.Events, e => e.Kind == EventKinds.OffboardingRequested && e.Subject == "alice");
    }

    [Fact]
    public async Task Approve_WithoutRequest_Returns409()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));

        var response = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Approve_BySameSubject_Returns403()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        var response = await _factory.ClientAs("offboarder", "alice").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Single(_factory.Fake.Outbox);
    }

    [Fact]
    public async Task Approve_BySecondOffboarder_GraceZero_StillSuspendsFirst_AndMayPurgeAtOnce()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        var response = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await Json(response);
        Assert.Equal(("suspended", "asked"), (json.GetProperty("state").GetString(), json.GetProperty("suspension").GetString()));
        Assert.True(json.GetProperty("purgeAfter").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.Suspend), _factory.Fake.Outbox[^1]);
        Assert.Equal(2, _factory.Fake.Outbox.Count);
        var approval = Assert.Single(_factory.Fake.Events, e => e.Kind == EventKinds.OffboardingApproved);
        Assert.Equal("bob", approval.Subject);
    }

    [Fact]
    public async Task Delete_Twice_SecondReturns409()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        var response = await _factory.ClientAs("offboarder", "carol").DeleteAsync("/tenants/acme");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Post_WithoutToken_Returns401()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/tenants", Body("acme"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Fact]
    public async Task Get_WithoutToken_Returns401()
    {
        var response = await _factory.CreateClient().GetAsync("/tenants");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Post_WithTokenSignedByAnotherKey_Returns401()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", new TestTokens().For("operator"));

        var response = await client.PostAsJsonAsync("/tenants", Body("acme"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Post_AsReader_Returns403()
    {
        var response = await _factory.ClientAs("reader").PostAsJsonAsync("/tenants", Body("acme"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Fact]
    public async Task Post_AsOffboarder_Returns403()
    {
        var response = await _factory.ClientAs("offboarder").PostAsJsonAsync("/tenants", Body("acme"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Delete_AsOperator_Returns403()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));

        var response = await _factory.ClientAs("operator").DeleteAsync("/tenants/acme");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Approve_AsOperator_Returns403()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        var response = await _factory.ClientAs("operator", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task RequestId_IsRecordedOnTheEvent()
    {
        var client = _factory.ClientAs("operator");
        client.DefaultRequestHeaders.Add("X-Request-Id", "req-123");

        await client.PostAsJsonAsync("/tenants", Body("acme"));

        Assert.Equal("req-123", Assert.Single(_factory.Fake.Events).RequestId);
    }

    [Fact]
    public async Task Suspend_AsOperator_SetsSuspended_AndQueuesSuspend()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs("operator", "olga").PostAsync("/tenants/acme/suspension", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await Json(response);
        Assert.Equal(("suspended", "asked"), (json.GetProperty("state").GetString(), json.GetProperty("suspension").GetString()));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("purgeAfter").ValueKind);
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.Suspend), Assert.Single(_factory.Fake.Outbox));
        Assert.Contains(_factory.Fake.Events, e => e.Kind == EventKinds.Suspended && e.Subject == "olga");
    }

    [Theory]
    [InlineData("reader")]
    [InlineData("offboarder")]
    public async Task Suspend_WithoutOperatorRole_Returns403(string role)
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs(role).PostAsync("/tenants/acme/suspension", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Theory]
    [InlineData(TenantStates.Suspended)]
    [InlineData(TenantStates.Deleting)]
    [InlineData(TenantStates.Deleted)]
    [InlineData(TenantStates.Migrating)]
    public async Task Suspend_FromStateThatCannotBeSuspended_Returns409(string state)
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs("operator").PostAsync("/tenants/acme/suspension", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Resume_AfterOperatorSuspension_SetsProvisioning_AndQueuesResume()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        await _factory.ClientAs("operator", "olga").PostAsync("/tenants/acme/suspension", null);

        var response = await _factory.ClientAs("operator", "oscar").DeleteAsync("/tenants/acme/suspension");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("provisioning", (await Json(response)).GetProperty("state").GetString());
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.Resume), _factory.Fake.Outbox[^1]);
    }

    [Fact]
    public async Task Resume_WhenNotSuspended_Returns409()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Offboarding_OfOperatorSuspendedTenant_IsAllowed()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        await _factory.ClientAs("operator").PostAsync("/tenants/acme/suspension", null);

        var request = await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");
        var approval = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, approval.StatusCode);
        Assert.Equal("suspended", (await Json(approval)).GetProperty("state").GetString());
    }

    /// <summary>The purge does not wait for a suspension that an operator had already seen applied.</summary>
    [Fact]
    public async Task Offboarding_OfATenantWhoseSuspensionIsApplied_KeepsItApplied()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        await _factory.ClientAs("operator").PostAsync("/tenants/acme/suspension", null);
        await _factory.Fake.SuspensionAppliedAsync((await _factory.Fake.GetAsync("acme", CancellationToken.None))!, [], CancellationToken.None);
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        var approval = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);

        Assert.Equal("applied", (await Json(approval)).GetProperty("suspension").GetString());
    }

    [Fact]
    public async Task Resume_ForgetsTheAppliedSuspension()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        await _factory.ClientAs("operator").PostAsync("/tenants/acme/suspension", null);
        await _factory.Fake.SuspensionAppliedAsync((await _factory.Fake.GetAsync("acme", CancellationToken.None))!, [], CancellationToken.None);

        var resumed = await Json(await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension"));
        var again = await Json(await _factory.ClientAs("operator").PostAsync("/tenants/acme/suspension", null));

        Assert.Equal(JsonValueKind.Null, resumed.GetProperty("suspension").ValueKind);
        Assert.Equal("asked", again.GetProperty("suspension").GetString());
    }

    [Fact]
    public async Task Get_ShowsWhyATenantIsHeld_AndItsProduct()
    {
        var since = DateTimeOffset.Parse("2026-12-23T18:00:00Z");
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Premium, "pool-a", TenantStates.Provisioning, 1, DateTimeOffset.UtcNow)
        {
            HeldSince = since,
            HeldReason = "a window is closed",
        });
        _factory.Services.GetRequiredService<ProductStatus>().Publish(new Dictionary<string, ProductView>
        {
            ["acme"] = new("sha256:empty", Placeholder: true, since, Overdue: true),
        });

        var json = await Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"));

        Assert.Equal("a window is closed", json.GetProperty("held").GetProperty("reason").GetString());
        Assert.Equal(since, json.GetProperty("held").GetProperty("since").GetDateTimeOffset());
        var product = json.GetProperty("product");
        Assert.Equal("sha256:empty", product.GetProperty("chart").GetString());
        Assert.True(product.GetProperty("placeholder").GetBoolean());
        Assert.True(product.GetProperty("overdue").GetBoolean());
    }

    [Fact]
    public async Task GetTenant_SaysWhetherItsProductWaits_AndForWhichPodsItsPurgeDoes()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Provisioning, 1, DateTimeOffset.UtcNow) { ProductWaits = true });
        _factory.Fake.Seed(new Tenant("globex", "Globex", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Suspended, 1, DateTimeOffset.UtcNow));
        _factory.Services.GetRequiredService<ProductStatus>().PublishPods(new Dictionary<string, IReadOnlyList<string>> { ["globex"] = ["web-1"] });

        var acme = await Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"));
        var globex = await Json(await _factory.ClientAs("reader").GetAsync("/tenants/globex"));

        Assert.Equal((true, JsonValueKind.Null), (acme.GetProperty("productWaits").GetBoolean(), acme.GetProperty("waitsForPods").ValueKind));
        Assert.Equal((false, "web-1"), (globex.GetProperty("productWaits").GetBoolean(), globex.GetProperty("waitsForPods")[0].GetString()));
    }

    [Fact]
    public async Task PutTier_ToPremium_ShutsTheDoorFirst()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        await _factory.ClientAs("operator").PutAsJsonAsync("/tenants/acme/tier", new { tier = "premium" });

        var row = (await _factory.Fake.GetAsync("acme", CancellationToken.None))!;
        Assert.Equal((MovePhases.Close, Tiers.Standard), (row.MovePhase, row.Tier));
    }

    [Fact]
    public async Task PutTier_PremiumToStandard_Returns409_NotBuilt()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Premium, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));

        var response = await _factory.ClientAs("operator").PutAsJsonAsync("/tenants/acme/tier", new { tier = "standard" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Fact]
    public async Task Events_ListsEveryEventOfTheTenant_OldestFirst()
    {
        await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", Body("acme"));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");

        var response = await _factory.ClientAs("reader").GetAsync("/tenants/acme/events");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = (await Json(response)).EnumerateArray().ToArray();
        Assert.Equal(["onboard", "offboarding-requested"], events.Select(e => e.GetProperty("kind").GetString()!).ToArray());
        Assert.Equal("alice", events[1].GetProperty("subject").GetString());
        Assert.Equal(1, events[1].GetProperty("generation").GetInt32());
    }

    [Fact]
    public async Task Events_Unknown_Returns404()
    {
        var response = await _factory.ClientAs("reader").GetAsync("/tenants/nobody/events");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Events_WithoutToken_Returns401()
    {
        var response = await _factory.CreateClient().GetAsync("/tenants/acme/events");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Reconciliation_BeforeTheFirstRound_Returns404()
    {
        var response = await _factory.ClientAs("reader").GetAsync("/reconciliation");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Reconciliation_ReturnsTheLastReport()
    {
        var status = _factory.Services.GetRequiredService<ReconciliationStatus>();
        status.Publish(new ReconciliationReport(
            DateTimeOffset.UtcNow, "abc123", false, ["tenants/intruder.yaml"], ["initech"], [], "head abc123 is not signed by the service key"));

        var response = await _factory.ClientAs("reader").GetAsync("/reconciliation");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await Json(response);
        Assert.Equal("abc123", json.GetProperty("head").GetString());
        Assert.False(json.GetProperty("headSignedByService").GetBoolean());
        Assert.Equal("tenants/intruder.yaml", Assert.Single(json.GetProperty("orphanFiles").EnumerateArray()).GetString());
        Assert.Equal("initech", Assert.Single(json.GetProperty("differing").EnumerateArray()).GetString());
        Assert.Empty(json.GetProperty("restored").EnumerateArray());
    }

    [Fact]
    public async Task Reconciliation_WithoutToken_Returns401()
    {
        var response = await _factory.CreateClient().GetAsync("/reconciliation");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- the logins of the releases (ADR 0014)

    private void Has(string state = TenantStates.Ready, LoginList? logins = null, LoginList? leave = null, bool waits = false)
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, 1, DateTimeOffset.UtcNow) { Logins = logins, LoginsLeave = leave, ProductWaits = waits });
    }

    private Task<HttpResponseMessage> PutLogins(string role, params string[] logins) => _factory.ClientAs(role, "rolf").PutAsJsonAsync("/tenants/acme/logins", new { logins });

    [Fact]
    public async Task PutLogins_OfAReleaser_IsAccepted_WaitsAndIsShown()
    {
        Has();

        var response = await PutLogins("releaser", "1.8", "owner");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await Json(await _factory.ClientAs("releaser").GetAsync("/tenants/acme"));
        Assert.Equal(("ready", """["1.8","owner"]""", true), (json.GetProperty("state").GetString(), json.GetProperty("logins").GetRawText(), json.GetProperty("loginsWait").GetBoolean()));
        Assert.Equal((EventKinds.ChangeLogins, "rolf"), (Assert.Single(_factory.Fake.Events).Kind, _factory.Fake.Events[0].Subject));
        Assert.Equal(OutboxKinds.ChangeLogins, Assert.Single(_factory.Fake.Outbox).Kind);
        Assert.Matches("^[0-9a-f]{8}$", (await _factory.Fake.GetAsync("acme", default))!.LoginsRequest);

        // Without a list the two fields are there too.
        Has();
        json = await Json(await _factory.ClientAs("releaser").GetAsync("/tenants/acme"));
        Assert.Equal((JsonValueKind.Null, false), (json.GetProperty("logins").ValueKind, json.GetProperty("loginsWait").GetBoolean()));
    }

    /// <summary>What a stolen token of `releaser` cannot do: S9 and the table of the answers. Nothing is written.</summary>
    [Theory]
    [InlineData(TenantStates.Ready, false, 403, "1.8", "1.7")] // takes the owner out: nobody saw that the tenant has no product
    [InlineData(TenantStates.Ready, true, 409, "1.8", "1.7", "owner")]
    [InlineData(TenantStates.Suspended, false, 403, "1.8", "owner")]
    [InlineData(TenantStates.Failed, false, 403, "1.8", "owner")]
    [InlineData(TenantStates.Provisioning, false, 409, "1.8", "owner")]
    [InlineData(TenantStates.Ready, false, 409, "1.7", "owner")] // the list that is there
    public async Task PutLogins_OfAReleaser_IsRefused(string state, bool waits, int status, params string[] logins)
    {
        Has(state, ["1.7", "owner"], waits ? [] : null);
        Assert.Equal(status, (int)(await PutLogins("releaser", logins)).StatusCode);
        Assert.Empty(_factory.Fake.Events);
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Theory]
    [InlineData("releaser")]
    [InlineData("operator")]
    public async Task PutLogins_TheOwnerIsPutInByNobody(string role)
    {
        Has(logins: ["1.8", "1.7"]);
        Assert.Equal(HttpStatusCode.Conflict, (await PutLogins(role, "1.8", "1.7", "owner")).StatusCode);
        Assert.Empty(_factory.Fake.Events);
    }

    /// <summary>S9: a list that the Job of the opening refuses is corrected where the tenant stands.</summary>
    [Theory]
    [InlineData(TenantStates.Failed, true)]
    [InlineData(TenantStates.Failed, false)]
    [InlineData(TenantStates.Suspended, false)]
    [InlineData(TenantStates.Ready, false)]
    public async Task PutLogins_OfAnOperator_CorrectsAListThatWaits(string state, bool productWaits)
    {
        Has(state, ["1.8"], ["1.7"], productWaits);
        Assert.Equal(HttpStatusCode.Accepted, (await PutLogins("operator", "1.8", "1.7")).StatusCode);
        var row = (await _factory.Fake.GetAsync("acme", CancellationToken.None))!;
        Assert.Equal((state, productWaits, "1.8, 1.7", "none"), (row.State, row.ProductWaits, $"{row.Logins}", $"{row.LoginsLeave}"));
    }

    [Fact]
    public async Task PutLogins_NeedsOneOfTwoRoles_AndAListThatIsOne()
    {
        Has();
        Assert.Equal(HttpStatusCode.Forbidden, (await PutLogins("reader", "1.8", "owner")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutLogins("offboarder", "1.8", "owner")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().PutAsJsonAsync("/tenants/acme/logins", new { logins = new[] { "1.8" } })).StatusCode);
        foreach (var body in new object[] { new { }, new { logins = Array.Empty<string>() }, new { logins = new[] { "v1" } }, new { logins = new[] { "1.8", "1.8" } }, new { logins = new string?[] { null } }, new { logins = new[] { "1.8" }, force = true }, new { logins = "1.8" } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await _factory.ClientAs("operator").PutAsJsonAsync("/tenants/acme/logins", body)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.ClientAs("operator").PutAsJsonAsync("/tenants/nobody/logins", new { logins = new[] { "1.8" } })).StatusCode);
        Assert.Empty(_factory.Fake.Events);
    }

    /// <summary>The new role reads, and does nothing else that the service has.</summary>
    [Fact]
    public async Task AReleaser_DoesNothingButThat()
    {
        Has();
        var client = _factory.ClientAs("releaser");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/tenants/acme/events")).StatusCode);
        var refused = new[]
        {
            await client.PostAsJsonAsync("/tenants", Body("globex")), await client.PutAsJsonAsync("/tenants/acme/tier", new { tier = "premium" }), await client.PutAsJsonAsync("/tenants/acme/ring", new { ring = "early" }),
            await client.PostAsync("/tenants/acme/suspension", null), await client.DeleteAsync("/tenants/acme/suspension"), await client.DeleteAsync("/tenants/acme"), await client.PostAsync("/tenants/acme/offboarding/approval", null),
            await client.PostAsJsonAsync("/tenants/acme/move/stop", new { }), await client.PostAsJsonAsync("/tenants/acme/move/arrival", new { }), await client.PostAsJsonAsync("/move-records", new { record = "x" }),
            await client.PostAsJsonAsync("/repository-head/confirmation", new { head = "x" }), await client.PostAsJsonAsync("/data-restorations", new { }),
        };
        Assert.All(refused, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
        Assert.Empty(_factory.Fake.Events);
    }

    [Fact]
    public async Task GetTenant_SaysWhetherItsProductIsApplied_AndWhyItsLoginsAreLate()
    {
        Has(logins: ["1.8"], leave: ["1.7"]);
        var seen = _factory.Services.GetRequiredService<ProductStatus>();
        seen.Publish(new Dictionary<string, ProductView> { ["acme"] = new("sha256:build", false, DateTimeOffset.UtcNow, false) { Applied = true } });
        seen.PublishLoginsLate(new Dictionary<string, string> { ["acme"] = "Job x failed" });
        var json = await Json(await _factory.ClientAs("reader").GetAsync("/tenants/acme"));
        Assert.Equal((true, "Job x failed"), (json.GetProperty("product").GetProperty("applied").GetBoolean(), json.GetProperty("loginsLate").GetString()));
    }
}

/// <summary>With a grace period, an approved offboarding suspends; an operator cannot undo it.</summary>
public sealed class GracePeriodContractTests : IDisposable
{
    private readonly ApiFactory _factory = new(graceDays: 30);

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Resume_AfterOffboardingApproval_Returns409()
    {
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
        await _factory.ClientAs("offboarder", "alice").DeleteAsync("/tenants/acme");
        var approval = await _factory.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null);
        Assert.Equal(HttpStatusCode.Accepted, approval.StatusCode);

        var response = await _factory.ClientAs("operator").DeleteAsync("/tenants/acme/suspension");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(OutboxKinds.Suspend, _factory.Fake.Outbox[^1].Kind);
        var left = (await ContractTests.Json(approval)).GetProperty("purgeAfter").GetDateTimeOffset() - DateTimeOffset.UtcNow;
        Assert.InRange(left, TimeSpan.FromDays(29.9), TimeSpan.FromDays(30));
    }
}

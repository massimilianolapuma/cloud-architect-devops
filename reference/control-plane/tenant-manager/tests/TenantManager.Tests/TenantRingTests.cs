using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>The release ring of a tenant (ADR 0009): its default, what is refused, who changes it.</summary>
public sealed class TenantRingTests : IDisposable
{
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData("internal", "standard", "internal")]
    [InlineData("customer", "premium", "premium")]
    [InlineData("customer", "standard", "standard")]
    public void Default_FollowsClassAndTier(string tenantClass, string tier, string ring) =>
        Assert.Equal(ring, Rings.Default(tenantClass, tier));

    [Theory]
    [InlineData("customer", "standard", "early", true)] // the opt-in
    [InlineData("customer", "standard", "standard", true)]
    [InlineData("customer", "standard", "premium", false)] // later than the default: no dedicated cluster
    [InlineData("customer", "standard", "internal", false)] // the internal units'
    [InlineData("customer", "premium", "premium", true)]
    [InlineData("customer", "premium", "standard", false)] // a premium tenant never receives a build in rollout
    [InlineData("customer", "premium", "early", false)]
    [InlineData("customer", "premium", "internal", false)]
    [InlineData("internal", "standard", "internal", true)]
    [InlineData("internal", "standard", "standard", false)] // later than the default
    [InlineData("internal", "standard", "early", false)]
    [InlineData("customer", "standard", "snapshot", false)]
    [InlineData("customer", "standard", "", false)]
    public void OnlyTheDefault_OrTheOptInOfAStandardCustomer_IsAllowed(string tenantClass, string tier, string ring, bool allowed) =>
        Assert.Equal(allowed, Rings.Refusal(tenantClass, tier, ring) is null);

    [Theory]
    [InlineData("standard", null, "standard")]
    [InlineData("standard", "early", "early")]
    [InlineData("premium", null, "premium")]
    public async Task Post_KeepsTheRing_OrItsDefault(string tier, string? ring, string expected)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", new { id = "acme", displayName = "Acme", env = "prod", tier, ring });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(expected, (await ContractTests.Json(response)).GetProperty("ring").GetString());
        Assert.Equal(expected, OutboxProcessor.SpecOf((await _factory.Fake.GetAsync("acme", CancellationToken.None))!).Ring);
    }

    [Theory]
    [InlineData("standard", "premium", "later")]
    [InlineData("standard", "internal", "internal units")]
    [InlineData("standard", "canary", "ring must be")]
    [InlineData("premium", "early", "premium")]
    public async Task Post_WithARingThatIsNotAllowed_Returns400_WithTheReason(string tier, string ring, string reason)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", new { id = "acme", displayName = "Acme", env = "prod", tier, ring });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(reason, (await ContractTests.Json(response)).GetProperty("detail").GetString());
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Theory]
    [InlineData(null, null, "customer", "standard")]
    [InlineData("customer", "early", "customer", "early")]
    [InlineData("internal", null, "internal", "internal")]
    [InlineData("internal", "internal", "internal", "internal")]
    public async Task Post_KeepsTheClass_InTheRowTheFileAndTheEvent(string? tenantClass, string? ring, string expectedClass, string expectedRing)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants",
            new Dictionary<string, string?> { ["id"] = "acme", ["displayName"] = "Acme", ["env"] = "prod", ["tier"] = "standard", ["class"] = tenantClass, ["ring"] = ring });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await ContractTests.Json(response);
        Assert.Equal((expectedClass, expectedRing), (json.GetProperty("class").GetString(), json.GetProperty("ring").GetString()));
        var spec = OutboxProcessor.SpecOf((await _factory.Fake.GetAsync("acme", CancellationToken.None))!);
        Assert.Equal((expectedClass, expectedRing), (spec.Class, spec.Ring));
        Assert.Equal($$"""{"class":"{{expectedClass}}","ring":"{{expectedRing}}"}""", Assert.Single(_factory.Fake.Events).Detail!.ToJsonString());
    }

    [Theory]
    [InlineData("internal", "standard", "standard", "later")]
    [InlineData("internal", "standard", "early", "later")]
    [InlineData("internal", "premium", null, "internal units")]
    [InlineData("synthetic", "standard", null, "class must be")]
    public async Task Post_WithAClassThatDoesNotFit_Returns400(string tenantClass, string tier, string? ring, string reason)
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants",
            new Dictionary<string, string?> { ["id"] = "acme", ["displayName"] = "Acme", ["env"] = "prod", ["tier"] = tier, ["class"] = tenantClass, ["ring"] = ring });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(reason, (await ContractTests.Json(response)).GetProperty("detail").GetString());
        Assert.Empty(_factory.Fake.Outbox);
    }

    [Theory]
    [InlineData("ring", "early")]
    [InlineData("ring", "standard")]
    [InlineData("tier", "premium")]
    public async Task AnInternalTenant_ChangesNeitherRingNorTier(string field, string value)
    {
        _factory.Fake.Seed(new Tenant("hq", "HQ", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow) { Class = TenantClasses.Internal, Ring = Rings.Internal });

        var response = await _factory.ClientAs("operator").PutAsJsonAsync($"/tenants/hq/{field}", new Dictionary<string, string> { [field] = value });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
    }

    private void Seed(string state = TenantStates.Ready, string tier = Tiers.Standard, string ring = Rings.Standard) =>
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, tier, "pool-a", state, 1, DateTimeOffset.UtcNow) { Ring = ring });

    private Task<HttpResponseMessage> Put(string ring, string role = "operator") =>
        _factory.ClientAs(role, "olga").PutAsJsonAsync("/tenants/acme/ring", new { ring });

    [Fact]
    public async Task Put_ChangesTheRing_AndRecordsWhoAndFromWhat()
    {
        Seed();

        var response = await Put("early");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await ContractTests.Json(response);
        Assert.Equal(("early", "ready"), (json.GetProperty("ring").GetString(), json.GetProperty("state").GetString()));
        Assert.Equal(new OutboxEntry("acme", 1, OutboxKinds.ChangeRing), Assert.Single(_factory.Fake.Outbox));
        var change = Assert.Single(_factory.Fake.Events);
        Assert.Equal((EventKinds.ChangeRing, "olga"), (change.Kind, change.Subject));
        Assert.Equal("""{"from":"standard","to":"early"}""", change.Detail!.ToJsonString());
    }

    [Theory]
    [InlineData("premium", HttpStatusCode.Conflict)]
    [InlineData("internal", HttpStatusCode.Conflict)]
    [InlineData("standard", HttpStatusCode.Conflict)] // it is there already
    [InlineData("canary", HttpStatusCode.BadRequest)]
    public async Task Put_ARingThatIsNotAllowed_IsRefused_AndChangesNothing(string ring, HttpStatusCode code)
    {
        Seed();

        Assert.Equal(code, (await Put(ring)).StatusCode);
        Assert.Empty(_factory.Fake.Outbox);
        Assert.Empty(_factory.Fake.Events);
    }

    [Theory]
    [InlineData("reader")]
    [InlineData("offboarder")]
    public async Task Put_WithoutTheOperatorRole_Returns403(string role)
    {
        Seed();

        Assert.Equal(HttpStatusCode.Forbidden, (await Put("early", role)).StatusCode);
    }

    [Theory]
    [InlineData(TenantStates.Migrating)]
    [InlineData(TenantStates.Deleting)]
    [InlineData(TenantStates.Deleted)]
    public async Task Put_DuringATierChangeOrADeletion_Returns409(string state)
    {
        Seed(state);

        Assert.Equal(HttpStatusCode.Conflict, (await Put("early")).StatusCode);
    }

    /// <summary>
    /// The opt-in for `early` is a standard tenant's: ADR 0009 gives a premium tenant only releases that
    /// have become current, so it does not survive the change of tier.
    /// </summary>
    [Theory]
    [InlineData(Rings.Standard)]
    [InlineData(Rings.Early)]
    public async Task ATierChangeToPremium_MovesTheRingToPremium(string before)
    {
        Seed(ring: before);

        var response = await _factory.ClientAs("operator").PutAsJsonAsync("/tenants/acme/tier", new { tier = "premium" });

        Assert.Equal(before, (await ContractTests.Json(response)).GetProperty("ring").GetString()); // not before the copy begins
        var row = (await _factory.Fake.GetAsync("acme", CancellationToken.None))!;
        Assert.True(await _factory.Fake.StartCopyAsync(row, Tiers.Premium, Rings.AfterTierChange(row.Class, Tiers.Premium, row.Ring), [], CancellationToken.None));
        Assert.Equal((Tiers.Premium, Rings.Premium), ((await _factory.Fake.GetAsync("acme", CancellationToken.None))! is var copied ? (copied.Tier, copied.Ring) : default));
    }

    /// <summary>A ring chosen earlier than the default stays where the new tier allows it.</summary>
    [Theory]
    [InlineData("standard", "early", "early")]
    [InlineData("standard", "premium", "standard")]
    [InlineData("premium", "early", "premium")]
    public void AfterATierChange_AnEarlierRingStays_WhereItIsAllowed(string newTier, string ring, string expected) =>
        Assert.Equal(expected, Rings.AfterTierChange("customer", newTier, ring));

    /// <summary>
    /// The example tenant files are this renderer's own output, byte for byte. The tenant chart is
    /// rendered from them (charts:check) and the release writer promotes them to production
    /// (reference/gitops/tenant-file.test.mjs, release-files:check), so the three cannot drift apart.
    /// </summary>
    [Theory]
    [InlineData("standard", "acme", Tiers.Standard, Rings.Standard, null)]
    [InlineData("premium", "globex", Tiers.Premium, Rings.Premium, null)]
    [InlineData("internal", "ops-hq", Tiers.Standard, Rings.Internal, null)]
    [InlineData("premium-move", "acme", Tiers.Premium, Rings.Premium, MovePhases.Copy)]
    public void TheExampleTenantFiles_AreWhatTheServiceWrites(string file, string id, string tier, string ring, string? phase)
    {
        var tenant = new Tenant(id, id, TenantEnvironments.Prod, tier, "in-cluster", phase is null ? TenantStates.Ready : TenantStates.Migrating, 1, DateTimeOffset.UtcNow, phase)
        {
            Ring = ring,
            Class = file == "internal" ? TenantClasses.Internal : TenantClasses.Customer,
        };

        Assert.Equal(File.ReadAllText(Path.Combine(Examples(), $"{file}.yaml")), GitCliWriter.Render(OutboxProcessor.SpecOf(tenant)));
    }

    private static string Examples([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../../../charts/tenant/examples"));
}

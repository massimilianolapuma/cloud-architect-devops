using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using TenantManager.Api.Domain;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// `Logins:Enabled` (ADR 0014): a hub whose fence and whose tenant chart do not know the logins of the releases must not get a list, because
/// nobody could then close that tenant. Off unless somebody says so. It is about new requests only: what is there goes on.
/// </summary>
public sealed class LoginsSettingTests : IDisposable
{
    private readonly ApiFactory _off = new(logins: false);
    private readonly ApiFactory _on = new();

    public void Dispose()
    {
        _off.Dispose();
        _on.Dispose();
    }

    private static Tenant Acme(LoginList? logins = null, LoginList? leave = null) =>
        new("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow) { Logins = logins, LoginsLeave = leave };

    [Theory]
    [InlineData("releaser")]
    [InlineData("operator")]
    public async Task Off_NobodyGetsAList_AndTheAnswerSaysWhy(string role)
    {
        foreach (var (factory, answer) in new[] { (_off, HttpStatusCode.Conflict), (_on, HttpStatusCode.Accepted) }) // the second one is the control
        {
            factory.Fake.Seed(Acme());
            var response = await factory.ClientAs(role).PutAsJsonAsync("/tenants/acme/logins", new { logins = new[] { "1.8", "owner" } });
            Assert.Equal(answer, response.StatusCode);
            Assert.Equal(answer == HttpStatusCode.Accepted ? 1 : 0, factory.Fake.Outbox.Count);
            if (answer == HttpStatusCode.Conflict)
            {
                Assert.Contains("Logins:Enabled", (await ContractTests.Json(response)).GetProperty("detail").GetString());
            }
        }
        // What is no list, and whoever has no role for it, get the answers of always.
        Assert.Equal(HttpStatusCode.BadRequest, (await _off.ClientAs("operator").PutAsJsonAsync("/tenants/acme/logins", new { logins = new[] { "v1" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _off.ClientAs("reader").PutAsJsonAsync("/tenants/acme/logins", new { logins = new[] { "1.8" } })).StatusCode);
    }

    /// <summary>It was turned off, or the registry came from elsewhere: a tenant with a list is closed and opened, and offboarded, as any other.</summary>
    [Fact]
    public async Task Off_ATenantThatHasAList_IsStillSuspendedResumedAndOffboarded_AndItsListSettles()
    {
        _off.Fake.Seed(Acme(["1.8"], ["1.7"]));
        Assert.True(await _off.Fake.SettleLoginsAsync((await _off.Fake.GetAsync("acme", default))!, [], default));

        Assert.Equal(HttpStatusCode.Accepted, (await _off.ClientAs("operator").PostAsync("/tenants/acme/suspension", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _off.ClientAs("operator").DeleteAsync("/tenants/acme/suspension")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _off.ClientAs("offboarder", "ann").DeleteAsync("/tenants/acme")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _off.ClientAs("offboarder", "bob").PostAsync("/tenants/acme/offboarding/approval", null)).StatusCode);

        var row = (await _off.Fake.GetAsync("acme", default))!;
        Assert.Equal((TenantStates.Suspended, "1.8", "none"), (row.State, $"{row.Logins}", $"{row.LoginsLeave}"));
    }

    /// <summary>With one Application for each tenant no login could be made: then the service does not start at all.</summary>
    [Theory]
    [InlineData("true", "", true)]
    [InlineData("true", null, true)]
    [InlineData("true", "products", false)]
    [InlineData("false", "", false)]
    [InlineData(null, null, false)]
    public void OnWithoutAProjectOfTheProducts_TheServiceDoesNotStart(string? enabled, string? project, bool stops)
    {
        using var factory = new ApiFactory(logins: false).WithWebHostBuilder(b =>
        {
            foreach (var (name, value) in new[] { ("Observer:ProductsProject", project), ("Logins:Enabled", enabled) })
            {
                if (value is not null)
                {
                    b.UseSetting(name, value);
                }
            }
        });
        var why = Record.Exception(() => factory.CreateClient().Dispose());
        Assert.Equal(stops, why is not null);
        if (stops)
        {
            Assert.Contains("Logins:Enabled", why!.ToString());
            Assert.Contains("Observer:ProductsProject is empty", why.ToString());
        }
    }
}

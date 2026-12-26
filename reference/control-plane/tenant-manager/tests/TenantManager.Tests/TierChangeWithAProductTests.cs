using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
using TenantManager.Tests.Observer;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// The quick answer to <c>PUT /tenants/{id}/tier</c>: a tenant whose product the service can see is refused before anything
/// is written. It is a courtesy; that no product is there is found out by the first phase of the change (TwoPartsTests).
/// </summary>
public sealed class TierChangeWithAProductTests : IDisposable
{
    private readonly ApiFactory _factory = new();
    private readonly FakeCluster _cluster = new();
    private readonly ObserverOptions _options = new() { Enabled = true, PlaceholderChart = "sha256:empty" };
    private readonly WebApplicationFactory<Program> _service;

    public TierChangeWithAProductTests()
    {
        _service = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton<IClusterReader>(_cluster);
            services.AddSingleton<ITenantRepository>(new FakeFiles());
            services.AddSingleton(_options);
        }));
        _factory.Fake.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        _service.Dispose();
        _factory.Dispose();
    }

    private static ApplicationState App(string name, string project, string chart, string wanted) =>
        new(DateTimeOffset.UtcNow, false, "Synced", [], "Healthy", null, null, [], null) { Name = name, Project = project, WantedChart = wanted, Product = new ProductDeployment(chart, DateTimeOffset.UtcNow) };

    private async Task<HttpResponseMessage> Put(string id = "acme")
    {
        var client = _service.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", _factory.Tokens.For("operator", "olga"));
        return await client.PutAsJsonAsync($"/tenants/{id}/tier", new { tier = "premium" });
    }

    private async Task IsRefused(string why)
    {
        var response = await Put();
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(why, (await ContractTests.Json(response)).GetProperty("detail").GetString());
        Assert.Empty(_factory.Fake.Outbox);
        Assert.Empty(_factory.Fake.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATenantWhoseProductIsSeen_IsRefused_AndNothingIsWritten(bool apart)
    {
        void Holds(string chart, string wanted)
        {
            _options.ProductsProject = apart ? "products" : "";
            _cluster.App = apart ? App("tenant-acme", "tenants", "sha256:empty", "sha256:empty") : App("tenant-acme", "tenants", chart, wanted);
            _cluster.ProductApp = apart ? App("tenant-acme--product", "products", chart, wanted) : null;
        }

        Holds("sha256:build", "sha256:build");
        await IsRefused("A tier change with a product is not built");
        Holds("sha256:empty", "sha256:build"); // on its way
        await IsRefused("the tenant has a product");
        Holds("sha256:build", "sha256:empty");
        await IsRefused("the tenant has a product");

        Holds("sha256:empty", "sha256:empty");
        Assert.Equal(HttpStatusCode.Accepted, (await Put()).StatusCode);
    }

    [Fact]
    public async Task WhoeverCannotReadTheApplicationThatHoldsTheProduct_Refuses()
    {
        _options.ProductsProject = "products";
        _cluster.App = App("tenant-acme", "tenants", "sha256:empty", "sha256:empty");
        await IsRefused("cannot be read");

        _cluster.ProductApp = App("tenant-acme--product", "products", "sha256:empty", "sha256:empty");
        _cluster.Down = true;
        await IsRefused("cannot be read");
    }

    /// <summary>What is wrong with the request itself is said first, whatever the cluster shows.</summary>
    [Fact]
    public async Task ARequestThatCannotBe_GetsItsOwnAnswer()
    {
        _cluster.Down = true;
        Assert.Equal(HttpStatusCode.NotFound, (await Put("nobody")).StatusCode);
        _factory.Fake.Seed((await _factory.Fake.GetAsync("acme", default))! with { State = TenantStates.Suspended });
        await IsRefused("only from state ready");
    }
}

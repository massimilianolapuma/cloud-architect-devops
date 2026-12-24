using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Recovery;

/// <summary>The start in which the service writes nothing to Git, purges nothing, and its API refuses changes.</summary>
public sealed class RecoveryModeTests
{
    /// <summary>The service as it is deployed: a tenants repository, a registry and an observer are configured.</summary>
    private sealed class Service(string? enabled, string? contact = "the platform's on-call, +39 000") : WebApplicationFactory<Program>
    {
        private readonly TestTokens _tokens = new();

        public InMemoryTenantRegistry Registry { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Auth:SigningKey", _tokens.KeyBase64);
            builder.UseSetting("Auth:Issuer", TestTokens.Issuer);
            builder.UseSetting("Auth:Audience", TestTokens.Audience);
            builder.UseSetting("ConnectionStrings:Registry", "Host=registry.invalid");
            builder.UseSetting("GitOps:Remote", "/nowhere/tenants.git");
            builder.UseSetting("GitOps:WorkDir", "/nowhere/work");
            builder.UseSetting("GitOps:SigningKey", "0000");
            builder.UseSetting("Observer:Enabled", "true");
            if (enabled is not null)
            {
                builder.UseSetting("Recovery:Enabled", enabled);
            }
            if (contact is not null)
            {
                builder.UseSetting("Recovery:Contact", contact);
            }
            builder.ConfigureTestServices(services =>
            {
                Workers = services.Where(s => s.ServiceType == typeof(IHostedService)).Select(s => s.ImplementationType).OfType<Type>()
                    .Where(t => t.Assembly == typeof(Program).Assembly).ToList();
                Writers = services.Count(s => s.ServiceType == typeof(IGitOpsWriter) || s.ServiceType == typeof(IApplicationSyncer));
                foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType is { } t && Workers.Contains(t)).ToList())
                {
                    services.Remove(worker); // named above; not run in a test
                }
                services.RemoveAll<ITenantRegistry>();
                services.AddSingleton<ITenantRegistry>(Registry);
                services.RemoveAll<IRecoveryStore>();
                services.AddSingleton<IRecoveryStore>(Registry);
            });
        }

        public IReadOnlyList<Type> Workers { get; private set; } = [];

        public int Writers { get; private set; }

        public HttpClient ClientAs(string? role)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = role is null ? null : new AuthenticationHeaderValue("Bearer", _tokens.For(role));
            return client;
        }
    }

    [Fact]
    public void InTheMode_NoWorkerRuns_AndNothingThatWritesToGitOrStartsASyncExists()
    {
        using var service = new Service("true");
        service.CreateClient();

        Assert.Empty(service.Workers);
        Assert.Equal(0, service.Writers);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void WithoutTheMode_TheThreeWorkersRunAsBefore(string? enabled)
    {
        using var service = new Service(enabled, contact: null);
        service.CreateClient();

        Assert.Equal([typeof(OutboxWorker), typeof(ReconcilerWorker), typeof(ObserverWorker)], service.Workers);
        Assert.Equal(2, service.Writers);
    }

    public static TheoryData<string, string, string> Changes => new()
    {
        { "POST", "/tenants", "operator" },
        { "PUT", "/tenants/acme/tier", "operator" },
        { "PUT", "/tenants/acme/ring", "operator" },
        { "PUT", "/tenants/acme/cluster", "operator" },
        { "PUT", "/tenants/acme/env", "operator" },
        { "POST", "/tenants/acme/suspension", "operator" },
        { "DELETE", "/tenants/acme/suspension", "operator" },
        { "DELETE", "/tenants/acme", "offboarder" },
        { "POST", "/tenants/acme/offboarding/approval", "offboarder" },
        { "POST", "/tenants/acme/held-purge/confirmation", "offboarder" },
        { "POST", "/tenants/acme/held-purge/withdrawal", "offboarder" },
        { "POST", "/tenants/acme/held-purge/withdrawal/approval", "offboarder" },
        { "POST", "/tenants/acme/held-purge/withdrawal/refusal", "offboarder" },
        { "POST", "/tenants/acme/data-restoration", "offboarder" },
        { "POST", "/data-restorations", "offboarder" },
    };

    private static readonly Tenant Acme = new("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow) { Version = 1 };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task InTheMode_EveryChangeIsRefused_AndSaysWhomToCall(string method, string path, string role)
    {
        using var service = new Service("true");
        service.Registry.Seed(Acme);
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent("""{"id":"globex","displayName":"G","env":"prod","tier":"standard"}""", Encoding.UTF8, "application/json"),
        };

        var response = await service.ClientAs(role).SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var detail = (await ContractTests.Json(response)).GetProperty("detail").GetString();
        Assert.Contains("the platform is being recovered", detail);
        Assert.Contains("the platform's on-call, +39 000", detail);
        Assert.Empty(service.Registry.Events);
        Assert.Equal(Acme, Assert.Single(await service.Registry.ListAsync(CancellationToken.None)));
    }

    /// <summary>The list above is every call that is not a read: a new one has to be added to it.</summary>
    [Fact]
    public void TheListOfChanges_IsComplete()
    {
        using var service = new Service("true");
        service.CreateClient();

        var changes = service.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>())
            .Count(m => m is not null && !m.HttpMethods.Contains("GET"));

        Assert.Equal(Changes.Count, changes);
    }

    [Fact]
    public async Task InTheMode_ReadsWork_AndTheRolesStillCount()
    {
        using var service = new Service("true");
        service.Registry.Seed(Acme);

        Assert.Equal(HttpStatusCode.OK, (await service.ClientAs("reader").GetAsync("/tenants/acme")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await service.ClientAs("reader").GetAsync("/tenants/acme/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await service.ClientAs("reader").PostAsync("/tenants/acme/suspension", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await service.ClientAs(null).PostAsync("/tenants/acme/suspension", null)).StatusCode);
    }

    /// <summary>The Job that makes the last known list every hour asks the service for it, also outside a recovery.</summary>
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task TheKnownList_IsWrittenByTheService_AndTheComparisonReadsIt(string enabled)
    {
        using var service = new Service(enabled);
        service.Registry.Seed(Acme);

        Assert.Equal(HttpStatusCode.Unauthorized, (await service.ClientAs(null).GetAsync("/known-list")).StatusCode);
        var response = await service.ClientAs("reader").GetAsync("/known-list");

        var tenant = Assert.Single(KnownList.Parse(await response.Content.ReadAsStringAsync()).Tenants);
        Assert.Equal(("acme", new Voice("last known list", 1, Closedness.Active)), (tenant.Id, tenant.Voice));
    }

    [Theory]
    [InlineData("true", null)] // nobody to call
    [InlineData("yes", "somebody")] // not a boolean: never read as "off"
    public void ASettingThatCannotBeRead_StopsTheStart(string enabled, string? contact)
    {
        using var service = new Service(enabled, contact);

        Assert.ThrowsAny<Exception>(service.CreateClient);
    }
}

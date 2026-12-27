using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Support;

/// <summary>
/// The API with in-memory configuration: a per-factory signing key, a grace
/// period of 0 days (as in the proof), and either the fake registry or the
/// PostgreSQL one when a connection string is given.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string? _connectionString;
    private readonly int _graceDays;
    private readonly bool _logins;

    public ApiFactory(string? connectionString = null, int graceDays = 0, bool logins = true)
    {
        _connectionString = connectionString;
        _graceDays = graceDays;
        _logins = logins;
    }

    public TestTokens Tokens { get; } = new();

    public InMemoryTenantRegistry Fake { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Auth:SigningKey", Tokens.KeyBase64);
        builder.UseSetting("Auth:Issuer", TestTokens.Issuer);
        builder.UseSetting("Auth:Audience", TestTokens.Audience);
        builder.UseSetting("Offboarding:GraceDays", _graceDays.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Placement:StandardCluster", "pool-a");
        builder.UseSetting("Placement:PremiumCluster", "pool-a");
        if (_logins)
        {
            builder.UseSetting("Observer:ProductsProject", "products");
            builder.UseSetting("Logins:Enabled", "true");
        }
        if (_connectionString is not null)
        {
            builder.UseSetting("ConnectionStrings:Registry", _connectionString);
            builder.UseSetting("Registry:ApplySchema", "true");
        }
        else
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITenantRegistry>();
                services.AddSingleton<ITenantRegistry>(Fake);
            });
        }
    }

    public HttpClient ClientAs(string role, string subject = "alice")
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Tokens.For(role, subject));
        return client;
    }
}

internal static class ServiceCollectionTestExtensions
{
    public static void RemoveAll<T>(this IServiceCollection services)
    {
        foreach (var d in services.Where(d => d.ServiceType == typeof(T)).ToList())
        {
            services.Remove(d);
        }
    }
}

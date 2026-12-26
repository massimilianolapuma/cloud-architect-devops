using TenantManager.Api.Domain;

namespace TenantManager.Api.Registry;

/// <summary>The first thing at the start of a service that writes: rows that do not fit the setting of the products stop it (<see cref="ProductLayout.WhyNotStart"/>).</summary>
public sealed class ProductLayoutCheck(ITenantRegistry registry, ProductLayout layout) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (layout.WhyNotStart(await registry.ListAsync(cancellationToken)) is { } why)
        {
            throw new InvalidOperationException(why);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => layout.Apart ? Task.CompletedTask : registry.ListAsync(cancellationToken);
}

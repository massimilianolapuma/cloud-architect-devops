using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;

namespace TenantManager.Api.Observer;

/// <summary>
/// The two parts of a tenant as Argo CD has them at one look: the platform's Application, the product's, and the tenant
/// file at the revision that each of them compared. With one Application (<see cref="ObserverOptions.ProductsProject"/>
/// empty) both parts are that one. Everybody who asks whether something is applied asks
/// <see cref="ObserverRules.Evaluate(Tenant, TenantSpec, TenantParts, IReadOnlyList{JobState})"/> with this.
/// An Application of another project is nobody's part here, so it is as if it were not there.
/// </summary>
public sealed record TenantParts(bool Apart, ApplicationState? Platform, string? PlatformFile, ApplicationState? Product, string? ProductFile)
{
    /// <summary>The Applications that count for the tenant as it is, each with the file that it compared: the product's not while it waits for the platform's.</summary>
    public IReadOnlyList<(ApplicationState? App, string? File)> Asked(Tenant tenant) =>
        Apart && !tenant.ProductWaits ? [(Platform, PlatformFile), (Product, ProductFile)] : [(Platform, PlatformFile)];

    /// <summary>What an Application says against "no product is there"; null when it shows none, which is not yet a proof that there is none.</summary>
    public static string? WhyAProduct(ApplicationState? holder, string? placeholder) =>
        string.IsNullOrEmpty(placeholder) ? "nobody can tell whether the tenant has a product: the placeholder chart is not set (Observer:PlaceholderChart)"
        : holder?.WantedChart is { } wanted && wanted != placeholder ? $"the tenant has a product: {holder.Name} is to have chart {wanted}"
        : holder?.Product is { } there && there.Chart != placeholder ? $"the tenant has a product: {holder.Name} has chart {there.Chart}"
        : null;

    /// <summary>The placeholder is what Argo CD compared, and what it is to have.</summary>
    public bool IsOnThePlaceholder(string? placeholder) =>
        !string.IsNullOrEmpty(placeholder) && Product?.WantedChart == placeholder && Product.Product?.Chart == placeholder;

    public static async Task<TenantParts> ReadAsync(IClusterReader cluster, ITenantRepository repository, ObserverOptions options, string tenantId, CancellationToken ct)
    {
        var app = await PartAsync(cluster, ArgoOwner.ApplicationOf(tenantId), options.Project, ct);
        var file = await FileAsync(app);
        if (!options.ProductApart)
        {
            return new TenantParts(false, app, file, app, file);
        }
        var product = await ProductAsync(cluster, options, tenantId, ct);
        return new TenantParts(true, app, file, product, await FileAsync(product));

        async Task<string?> FileAsync(ApplicationState? part) => part?.TenantsRevision is { } commit ? await repository.FileAtAsync(commit, tenantId, ct) : null;
    }

    /// <summary>The Application that holds the tenant's product: its own, or with one Application that one.</summary>
    public static Task<ApplicationState?> ProductAsync(IClusterReader cluster, ObserverOptions options, string tenantId, CancellationToken ct) => options.ProductApart
        ? PartAsync(cluster, ArgoOwner.ProductOf(tenantId), options.ProductsProject, ct)
        : PartAsync(cluster, ArgoOwner.ApplicationOf(tenantId), options.Project, ct);

    private static async Task<ApplicationState?> PartAsync(IClusterReader cluster, string name, string project, CancellationToken ct) =>
        await cluster.GetApplicationAsync(name, ct) is { } any && any.Project == project ? any : null;
}

using System.Text.Json;
using TenantManager.Api.Domain;
using TenantManager.Api.Moves;

namespace ProviderMigration.StageA;

/// <summary>
/// The cluster of one hub as a file says it is (<c>HUB_CLUSTER</c>). It is read again for every question, as the
/// service expects. No cluster is behind it: what a chart, a Job or Argo CD does is not shown by stage A.
/// </summary>
internal sealed class StandInCluster(string file) : IMoveCluster
{
    private static readonly JsonSerializerOptions Form = new(JsonSerializerDefaults.Web);

    /// <param name="ArrivalIsGone">Generations of which nothing is left, by tenant: <c>acme/2</c>.</param>
    /// <param name="OldCopyIsGone">Tenants whose old database and credential are gone.</param>
    private sealed record Said(bool Down, string? Build, IReadOnlyList<MoveJob>? Jobs, IReadOnlyList<string>? ArrivalIsGone, IReadOnlyList<string>? OldCopyIsGone);

    private async Task<Said> ReadAsync(CancellationToken ct)
    {
        var said = JsonSerializer.Deserialize<Said>(await File.ReadAllTextAsync(file, ct), Form) ?? throw new InvalidOperationException("the stand-in cluster says nothing");
        return said.Down ? throw new HttpRequestException("no route to the API server (stand-in)") : said;
    }

    public async Task<IReadOnlyList<MoveJob>> JobsAsync(string tenantId, CancellationToken ct) =>
        [.. ((await ReadAsync(ct)).Jobs ?? []).Where(j => j.Tenant == tenantId)];

    public async Task<string?> BuildAsync(string tenantId, CancellationToken ct) => (await ReadAsync(ct)).Build;

    public async Task<bool?> OldCopyIsGoneAsync(Tenant tenant, CancellationToken ct) => (await ReadAsync(ct)).OldCopyIsGone?.Contains(tenant.Id) == true;

    public async Task<bool?> ArrivalIsGoneAsync(Tenant tenant, CancellationToken ct) => (await ReadAsync(ct)).ArrivalIsGone?.Contains($"{tenant.Id}/{tenant.Generation}") == true;
}

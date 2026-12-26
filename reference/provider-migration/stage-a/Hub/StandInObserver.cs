using System.Text.Json;
using Microsoft.Extensions.Hosting;
using TenantManager.Api.Registry;

namespace ProviderMigration.StageA;

/// <summary>
/// What the service's observer writes once the cluster is as the tenant file says. Each file in <c>HUB_OBSERVED</c>,
/// <c>{ "id", "state", "kind" }</c>, is one transition; it is written with the service's own method and then renamed
/// to <c>*.done</c>, or to <c>*.refused</c> if the row had changed.
/// </summary>
internal sealed class StandInObserver(ITenantRegistry registry, string folder) : BackgroundService
{
    private sealed record Seen(string Id, string State, string Kind);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var form = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var file in Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal))
            {
                var seen = JsonSerializer.Deserialize<Seen>(await File.ReadAllTextAsync(file, stoppingToken), form)!;
                var row = await registry.GetAsync(seen.Id, stoppingToken);
                var done = row is not null && await ((ILifecycleStore)registry).TransitionAsync(row, seen.State, null, seen.Kind, null, null, null, stoppingToken);
                File.Move(file, Path.ChangeExtension(file, done ? ".done" : ".refused"), overwrite: true);
            }
            await Task.Delay(100, stoppingToken);
        }
    }
}

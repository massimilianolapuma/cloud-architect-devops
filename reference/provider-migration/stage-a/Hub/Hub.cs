using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ProviderMigration.StageA;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

// Starts the service's own program, unchanged, and adds to its services what stage A has no cluster for. The host says
// "HostBuilding" just before it is built; that is the way that the test host of ASP.NET Core uses too.
var cluster = Need("HUB_CLUSTER");
var observed = Need("HUB_OBSERVED");
var memory = Environment.GetEnvironmentVariable("HUB_MEMORY");

using var hosting = DiagnosticListener.AllListeners.Subscribe(new Watch<DiagnosticListener>(listener =>
{
    if (listener.Name == "Microsoft.Extensions.Hosting")
    {
        listener.Subscribe(new Watch<KeyValuePair<string, object?>>(e =>
        {
            if (e is { Key: "HostBuilding", Value: IHostBuilder builder })
            {
                builder.ConfigureServices((_, services) =>
                {
                    if (memory is not null)
                    {
                        services.AddSingleton(_ => FileRegistry.Open(memory));
                    }
                    services.AddSingleton<IMoveCluster>(new StandInCluster(cluster));
                    services.AddHostedService(sp => new StandInObserver(sp.GetRequiredService<ITenantRegistry>(), observed));
                });
            }
        }));
    }
}));

return await (Task<int>)InvokeService(args);

static object InvokeService(string[] args)
{
    var entry = typeof(MoveOptions).Assembly.EntryPoint!;
    // The entry point waits for the async one behind it, so it gives the exit code when the service has ended.
    return Task.Run(() => (int)(entry.Invoke(null, [args]) ?? 0));
}

static string Need(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set");

internal sealed class Watch<T>(Action<T> next) : IObserver<T>
{
    public void OnNext(T value) => next(value);

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }
}

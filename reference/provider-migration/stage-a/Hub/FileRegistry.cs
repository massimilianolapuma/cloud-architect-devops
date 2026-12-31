using System.Reflection;
using System.Text.Json;
using TenantManager.Api.Domain;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace ProviderMigration.StageA;

/// <summary>
/// The registry of the service's tests, written to a file after every change, so that a killed service finds its rows
/// again. Only for the check of these scripts without a machine; the proof uses PostgreSQL. It shows nothing of a
/// transaction, a constraint or two requests at once.
/// </summary>
public class FileRegistry : DispatchProxy
{
    private sealed record Saved(List<Tenant> Rows, List<TenantEvent> Events, OnboardingClosing Closing);

    private InMemoryTenantRegistry _inner = null!;
    private string _file = "";

    public static ITenantRegistry Open(string file)
    {
        var inner = new InMemoryTenantRegistry();
        if (File.Exists(file))
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file))!;
            saved.Rows.ForEach(inner.Seed);
            saved.Events.ForEach(e => inner.AddEvent(e.TenantId, e.Generation, e.Kind, e.Subject, e.CommitSha, e.Detail));
            if (saved.Closing is { Paper: { } paper, Number: var number })
            {
                inner.CloseOnboardingAsync(number, _ => paper, new Audit("stand-in", "load"), CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        // One proxy for both interfaces: ILifecycleStore is asked of the same object.
        var proxy = (FileRegistry)Create(typeof(IBoth), typeof(FileRegistry));
        (proxy._inner, proxy._file) = (inner, file);
        return (ITenantRegistry)(object)proxy;
    }

    public interface IBoth : ITenantRegistry, ILifecycleStore;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = targetMethod!.Invoke(_inner, args);
        ((Task)result!).GetAwaiter().GetResult(); // the registry in memory has always ended already
        if (!targetMethod.Name.StartsWith("Get", StringComparison.Ordinal) && !targetMethod.Name.StartsWith("List", StringComparison.Ordinal))
        {
            lock (_inner)
            {
                var saved = new Saved([.. _inner.ListAsync(CancellationToken.None).Result], [.. _inner.Events], _inner.ClosingAsync(CancellationToken.None).Result);
                File.WriteAllText(_file + ".new", JsonSerializer.Serialize(saved));
                File.Move(_file + ".new", _file, overwrite: true);
            }
        }
        return result;
    }
}

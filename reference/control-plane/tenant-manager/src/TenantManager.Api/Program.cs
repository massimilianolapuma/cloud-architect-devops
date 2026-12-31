using Npgsql;
using TenantManager.Api.Auth;
using TenantManager.Api.Domain;
using TenantManager.Api.Endpoints;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Observer;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;

if (RecoveryCommand.Is(args))
{
    // Steps 11 and 12 of a recovery of the platform: a command, with the service's settings and no server.
    await using var recoveryDb = new LazyDataSource();
    return await RecoveryCommand.RunAsync(args,
        new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true).AddEnvironmentVariables().Build(),
        Console.Out, recoveryDb.Open, CancellationToken.None);
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddTenantManagerAuth(builder.Configuration);
builder.Services.AddSingleton<ReconciliationStatus>();
builder.Services.AddSingleton<ProductStatus>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Placement").Get<PlacementOptions>() ?? new PlacementOptions());

var observer = builder.Configuration.GetSection("Observer").Get<ObserverOptions>() ?? new ObserverOptions();
builder.Services.AddSingleton(new ProductLayout(observer.ProductApart));
var logins = builder.Configuration.GetSection("Logins").Get<LoginsOptions>() ?? new LoginsOptions();
if (logins.WhyNotStart(observer.ProductsProject) is { } whyNotStart)
{
    throw new InvalidOperationException(whyNotStart);
}
builder.Services.AddSingleton(logins);
builder.Services.AddSingleton(new LoginsRequests());

var recovery = RecoveryOptions.From(builder.Configuration);

var connectionString = builder.Configuration.GetConnectionString("Registry");
if (!string.IsNullOrEmpty(connectionString))
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
    builder.Services.AddSingleton<PostgresTenantRegistry>();
    builder.Services.AddSingleton<ITenantRegistry>(sp => sp.GetRequiredService<PostgresTenantRegistry>());
    builder.Services.AddSingleton<ILifecycleStore>(sp => sp.GetRequiredService<PostgresTenantRegistry>());
    builder.Services.AddSingleton<IRecoveryStore, PostgresRecoveryStore>();
}
else
{
    // No in-memory registry outside the tests: without a database the service
    // refuses to serve rather than lose tenants.
    builder.Services.AddSingleton<ITenantRegistry>(_ =>
        throw new InvalidOperationException("ConnectionStrings:Registry is not set"));
}

// The outbox worker runs only where a tenants repository is configured; it
// needs the registry database, the repository and the service's signing key.
var gitOps = builder.Configuration.GetSection("GitOps").Get<GitOpsOptions>();
// After a disaster (Recovery:Enabled) nothing of this is even registered: no writer, no worker, no observer.
if (!recovery.Enabled && !string.IsNullOrEmpty(gitOps?.Remote))
{
    if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(gitOps.WorkDir) || string.IsNullOrEmpty(gitOps.SigningKey))
    {
        throw new InvalidOperationException(
            "GitOps:Remote needs ConnectionStrings:Registry, GitOps:WorkDir and GitOps:SigningKey");
    }
    builder.Services.AddHostedService<ProductLayoutCheck>(); // the first of them, so before anything writes
    builder.Services.AddSingleton(gitOps);
    builder.Services.AddSingleton<PostgresOutbox>();
    builder.Services.AddSingleton<IOutboxStore>(sp => sp.GetRequiredService<PostgresOutbox>());
    builder.Services.AddSingleton<IPurgeVerificationLookup>(sp => sp.GetRequiredService<PostgresOutbox>());
    builder.Services.AddSingleton<PostgresRepositoryHeads>();
    builder.Services.AddSingleton<IRepositoryHeads>(sp => new GuardedHeads(sp.GetRequiredService<PostgresRepositoryHeads>(), sp.GetRequiredService<MoveGuard>()));
    builder.Services.AddSingleton<IWriterLease, PostgresWriterLease>();
    builder.Services.AddSingleton<IGitOpsWriter, GitCliWriter>();
    builder.Services.AddSingleton<OutboxProcessor>();
    builder.Services.AddHostedService<OutboxWorker>();

    // The reconciler of design D3: reads the repository in a clone of its own.
    builder.Services.AddSingleton(builder.Configuration.GetSection("Reconciler").Get<ReconcilerOptions>() ?? new ReconcilerOptions());
    builder.Services.AddSingleton<ITenantRepository, GitTenantRepository>();
    builder.Services.AddSingleton<TenantReconciler>();
    builder.Services.AddHostedService<ReconcilerWorker>();

    // The observer of design D7, D9 and D10: needs the cluster's API, so only in a pod.
    if (observer.Enabled)
    {
        builder.Services.AddSingleton(observer);
        builder.Services.AddSingleton(_ => KubernetesApi.InPod());
        builder.Services.AddSingleton<IClusterReader, KubernetesClusterReader>();
        builder.Services.AddSingleton<IApplicationSyncer, KubernetesSyncStarter>();
        builder.Services.AddSingleton<TenantObserver>();
        builder.Services.AddHostedService<ObserverWorker>();
    }
}

// The moves between hubs (ADR 0018): only where this hub has a name, its peers and a record store. Without
// the observer nothing reads the cluster, and the steps that need a Job's result answer 503.
if (MoveOptions.From(builder.Configuration) is { } moveOptions)
{
    if (string.IsNullOrEmpty(moveOptions.StoreRemote) || string.IsNullOrEmpty(moveOptions.StoreWorkDir))
    {
        throw new InvalidOperationException("Moves:Hub needs Moves:StoreRemote and Moves:StoreWorkDir");
    }
    builder.Services.AddSingleton(moveOptions);
    builder.Services.AddSingleton<IMoveSeal>(_ => new GnupgSeal(moveOptions.SigningKey, moveOptions.GnupgHome));
    builder.Services.AddSingleton<IRecordStore>(sp => new GitRecordStore(moveOptions.Hub, moveOptions.StoreRemote, moveOptions.StoreWorkDir, sp.GetService<IRecordStoreHeads>()));
    builder.Services.AddSingleton<MoveBook>();
    builder.Services.AddSingleton<MoveService>();
    if (builder.Services.Any(s => s.ServiceType == typeof(IClusterReader)))
    {
        builder.Services.AddSingleton<IMoveCluster, KubernetesMoveCluster>();
    }
}

builder.Services.AddSingleton<MoveGuard>();
if (!string.IsNullOrEmpty(connectionString))
{
    builder.Services.AddSingleton<IRecordStoreHeads, PostgresRecordStoreHeads>();
    builder.Services.AddSingleton<IMovePapers, PostgresMovePapers>();
}

var app = builder.Build();

if (!string.IsNullOrEmpty(connectionString) && app.Configuration.GetValue("Registry:ApplySchema", false))
{
    await RegistrySchema.ApplyAsync(app.Services.GetRequiredService<NpgsqlDataSource>(),
        app.Configuration.GetSection("Registry:Migration").Get<RegistryMigrationOptions>() ?? new RegistryMigrationOptions(),
        CancellationToken.None);
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.UseRecoveryMode(recovery);
app.UseMoveGuard();
app.MapTenantEndpoints();
app.MapMoveEndpoints();

app.Run();
return 0;

/// <summary>Entry point, public for the integration tests.</summary>
public partial class Program;

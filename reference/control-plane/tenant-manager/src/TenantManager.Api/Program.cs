using Npgsql;
using TenantManager.Api.Auth;
using TenantManager.Api.Endpoints;
using TenantManager.Api.GitOps;
using TenantManager.Api.Registry;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddTenantManagerAuth(builder.Configuration);

var connectionString = builder.Configuration.GetConnectionString("Registry");
if (!string.IsNullOrEmpty(connectionString))
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
    builder.Services.AddSingleton<ITenantRegistry, PostgresTenantRegistry>();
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
if (!string.IsNullOrEmpty(gitOps?.Remote))
{
    if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(gitOps.WorkDir) || string.IsNullOrEmpty(gitOps.SigningKey))
    {
        throw new InvalidOperationException(
            "GitOps:Remote needs ConnectionStrings:Registry, GitOps:WorkDir and GitOps:SigningKey");
    }
    builder.Services.AddSingleton(gitOps);
    builder.Services.AddSingleton(builder.Configuration.GetSection("Placement").Get<PlacementOptions>() ?? new PlacementOptions());
    builder.Services.AddSingleton<PostgresOutbox>();
    builder.Services.AddSingleton<IOutboxStore>(sp => sp.GetRequiredService<PostgresOutbox>());
    builder.Services.AddSingleton<IPurgeVerificationLookup>(sp => sp.GetRequiredService<PostgresOutbox>());
    builder.Services.AddSingleton<IGitOpsWriter, GitCliWriter>();
    builder.Services.AddSingleton<OutboxProcessor>();
    builder.Services.AddHostedService<OutboxWorker>();
}

var app = builder.Build();

if (!string.IsNullOrEmpty(connectionString) && app.Configuration.GetValue("Registry:ApplySchema", false))
{
    await RegistrySchema.ApplyAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), CancellationToken.None);
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.MapTenantEndpoints();

app.Run();

/// <summary>Entry point, public for the integration tests.</summary>
public partial class Program;

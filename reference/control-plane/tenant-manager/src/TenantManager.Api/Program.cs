using Npgsql;
using TenantManager.Api.Auth;
using TenantManager.Api.Endpoints;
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

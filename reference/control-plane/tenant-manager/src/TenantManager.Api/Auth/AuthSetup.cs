using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace TenantManager.Api.Auth;

/// <summary>
/// Bearer tokens with one of three roles (ADR 0006, CP-D12): <c>reader</c>,
/// <c>operator</c> (onboarding, tier change), <c>offboarder</c>. Two ways to
/// trust a token: <c>Auth:Authority</c>, the platform's OIDC identity provider;
/// or <c>Auth:SigningKey</c>, a symmetric key given at startup, which the proof
/// generates for each run and never writes to disk.
/// </summary>
public static class AuthSetup
{
    public const string Read = "read";
    public const string Operate = "operate";
    public const string Offboard = "offboard";

    public static IServiceCollection AddTenantManagerAuth(this IServiceCollection services, IConfiguration config)
    {
        var authority = config["Auth:Authority"];
        var signingKey = config["Auth:SigningKey"];
        var audience = config["Auth:Audience"] ?? "tenant-manager";

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    NameClaimType = "sub",
                    RoleClaimType = "role",
                    ValidAudience = audience,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                };
                if (!string.IsNullOrEmpty(authority))
                {
                    options.Authority = authority;
                }
                else if (!string.IsNullOrEmpty(signingKey))
                {
                    var key = Convert.FromBase64String(signingKey);
                    if (key.Length < 32)
                    {
                        throw new InvalidOperationException("Auth:SigningKey must be at least 32 bytes");
                    }
                    options.TokenValidationParameters.ValidIssuer = config["Auth:Issuer"]
                        ?? throw new InvalidOperationException("Auth:Issuer is required with Auth:SigningKey");
                    options.TokenValidationParameters.IssuerSigningKey = new SymmetricSecurityKey(key);
                    options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.HmacSha256];
                }
                else
                {
                    throw new InvalidOperationException("set Auth:Authority or Auth:SigningKey");
                }
                options.Events = new JwtBearerEvents
                {
                    // Every event names who asked, and some acts need two people, told apart by the subject
                    // exactly as it is: a token without one, or with space around it, is refused.
                    OnTokenValidated = context =>
                    {
                        var subject = context.Principal?.FindFirst("sub")?.Value;
                        if (string.IsNullOrWhiteSpace(subject) || subject != subject.Trim())
                        {
                            context.Fail("token has no usable subject");
                        }
                        return Task.CompletedTask;
                    },
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Read, p => p.RequireRole("reader", "operator", "offboarder"))
            .AddPolicy(Operate, p => p.RequireRole("operator"))
            .AddPolicy(Offboard, p => p.RequireRole("offboarder"));

        return services;
    }
}

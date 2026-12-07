using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace TenantManager.Tests.Support;

/// <summary>
/// Issues HS256 tokens with a key generated for one test factory. The key lives
/// only in memory, as the plan requires for the proof's signing key.
/// </summary>
public sealed class TestTokens
{
    public const string Issuer = "cad-tenant-manager-test";
    public const string Audience = "tenant-manager";

    private readonly SymmetricSecurityKey _key;

    public TestTokens()
    {
        KeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _key = new SymmetricSecurityKey(Convert.FromBase64String(KeyBase64));
    }

    public string KeyBase64 { get; }

    public string For(string role, string subject = "alice")
    {
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: [new Claim("sub", subject), new Claim("role", role)],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

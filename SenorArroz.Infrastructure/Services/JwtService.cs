using Microsoft.Extensions.Configuration;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Auth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Interfaces.Services;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace SenorArroz.Infrastructure.Services;

public class JwtService : IJwtService
{
    private readonly IConfiguration _configuration;
    private readonly string _secretKey;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly int _accessTokenExpirationMinutes;
    private readonly IClock _clock;

    public JwtService(IConfiguration configuration, IClock clock)
    {
        _configuration = configuration;
        _clock = clock;
        _secretKey = _configuration["JwtSettings:SecretKey"] ?? throw new InvalidOperationException("JWT SecretKey not configured");
        _issuer = _configuration["JwtSettings:Issuer"] ?? throw new InvalidOperationException("JWT Issuer not configured");
        _audience = _configuration["JwtSettings:Audience"] ?? throw new InvalidOperationException("JWT Audience not configured");
        _accessTokenExpirationMinutes = int.Parse(_configuration["JwtSettings:AccessTokenExpirationMinutes"] ?? "720");
    }

    public string GenerateAccessToken(
        User user,
        Guid? sessionId = null,
        string? deviceInstallationId = null) =>
        GenerateAccessToken(user, sessionId, deviceInstallationId, user.Role?.ToString() ?? string.Empty);

    public string GenerateAccessToken(
        User user,
        Guid? sessionId,
        string? deviceInstallationId,
        string effectiveRole)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = Encoding.ASCII.GetBytes(_secretKey);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.Name),
            new(ClaimTypes.Role, effectiveRole),
            new("branch_id", user.BranchId.ToString()),
            new("tenant_id", user.TenantId.ToString()),
            new("tenant_public_id", user.Tenant.PublicId.ToString("D")),
            new("tenant_access_version", user.Tenant.AccessVersion.ToString()),
            new(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Iat, new DateTimeOffset(_clock.UtcNow).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
        };
        if (sessionId.HasValue)
            claims.Add(new Claim("session_id", sessionId.Value.ToString("D")));
        if (!string.IsNullOrWhiteSpace(deviceInstallationId))
            claims.Add(new Claim("device_id", deviceInstallationId.Trim()));

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = _clock.UtcNow.AddMinutes(StaffMfaService.Required(_configuration, user.TenantId, user.Id)
                ? Math.Min(StaffMfaService.IdleMinutes, _accessTokenExpirationMinutes) : _accessTokenExpirationMinutes),
            Issuer = _issuer,
            Audience = _audience,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };

        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }

    public string GenerateRefreshToken()
    {
        var randomBytes = new byte[64];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomBytes);
        return Convert.ToBase64String(randomBytes);
    }

    public int? GetUserIdFromExpiredToken(string token)
    {
        var principal = GetPrincipalFromExpiredToken(token);
        var userIdClaim = principal?.FindFirst(ClaimTypes.NameIdentifier);
        return userIdClaim != null && int.TryParse(userIdClaim.Value, out var userId) ? userId : null;
    }

    public string? GetRoleFromExpiredToken(string token) =>
        GetPrincipalFromExpiredToken(token)?.FindFirst(ClaimTypes.Role)?.Value;

    public Guid? GetSessionIdFromExpiredToken(string token)
    {
        var value = GetPrincipalFromExpiredToken(token)?.FindFirst("session_id")?.Value;
        return Guid.TryParse(value, out var sessionId) ? sessionId : null;
    }

    public int? GetTenantIdFromExpiredToken(string token)
    {
        var value = GetPrincipalFromExpiredToken(token)?.FindFirst("tenant_id")?.Value;
        return int.TryParse(value, out var tenantId) && tenantId > 0 ? tenantId : null;
    }

    public string? GetDeviceInstallationIdFromExpiredToken(string token) =>
        GetPrincipalFromExpiredToken(token)?.FindFirst("device_id")?.Value;

    public bool IsTokenExpired(string token)
    {
        var tokenHandler = new JwtSecurityTokenHandler();

        try
        {
            var jsonToken = tokenHandler.ReadJwtToken(token);
            return jsonToken.ValidTo < _clock.UtcNow;
        }
        catch
        {
            return true;
        }
    }

    private ClaimsPrincipal? GetPrincipalFromExpiredToken(string token)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = Encoding.ASCII.GetBytes(_secretKey);

        try
        {
            var validationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ValidateIssuer = true,
                ValidIssuer = _issuer,
                ValidateAudience = true,
                ValidAudience = _audience,
                ValidateLifetime = false,
                ClockSkew = TimeSpan.Zero
            };

            var principal = tokenHandler.ValidateToken(token, validationParameters, out var validatedToken);
            if (validatedToken is not JwtSecurityToken jwtToken
                || !jwtToken.Header.Alg.Equals(
                    SecurityAlgorithms.HmacSha256,
                    StringComparison.InvariantCultureIgnoreCase))
            {
                return null;
            }

            return principal;
        }
        catch
        {
            return null;
        }
    }
}

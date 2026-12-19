using AutoMapper;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc;
using SenorArroz.Application.Features.Auth.Commands;
using SenorArroz.Application.Features.Auth;
using SenorArroz.Application.Features.Auth.Queries;
using SenorArroz.Application.Features.Auth.DTOs;
using SenorArroz.API.Infrastructure;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Interfaces.Repositories;
using System.ComponentModel.DataAnnotations;

using System.Security.Claims;

namespace SenorArroz.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private const string TrustedDeviceCookie = "__Host-staff-trusted-device";
    private readonly IMediator _mediator;
    private readonly IMapper _mapper;
    private readonly IDeliveryAppVersionPolicy _deliveryAppVersionPolicy;

    public AuthController(
        IMediator mediator,
        IMapper mapper,
        IDeliveryAppVersionPolicy deliveryAppVersionPolicy)
    {
        _mediator = mediator;
        _mapper = mapper;
        _deliveryAppVersionPolicy = deliveryAppVersionPolicy;
    }

    [HttpGet("delivery-app-version")]
    [AllowAnonymous]
    public ActionResult<DeliveryAppVersionEvaluation> GetDeliveryAppVersion()
    {
        return Ok(_deliveryAppVersionPolicy.Evaluate(
            DeliveryAppVersionHeaders.Read(Request, allowQuery: true)));
    }

    /// <summary>
    /// Iniciar sesión
    /// </summary>
    /// <param name="loginDto">Credenciales de login</param>
    /// <returns>Token de acceso y refresh token</returns>
    [HttpPost("login")]
    [EnableRateLimiting("auth-sensitive")]
    [Produces("application/json")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<ActionResult<AuthResponseDto>> Login([FromBody] LoginDto loginDto)
    {
        var command = _mapper.Map<LoginCommand>(loginDto);
        command.IpAddress = GetIpAddress();
        command.DeliveryAppVersion = DeliveryAppVersionHeaders.Read(Request);
        command.IsWebClient = DeliveryAppVersionHeaders.IsWebClient(Request);
        if (command.IsWebClient)
            command.TrustedDeviceToken = Request.Cookies[TrustedDeviceCookie];

        var result = await _mediator.Send(command);
        if (command.IsWebClient && result.TrustedDeviceToken is { } token)
        {
            Response.Cookies.Append(TrustedDeviceCookie, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = TimeSpan.FromHours(result.TrustedDeviceHours)
            });
            result.TrustedDeviceToken = null;
        }
        return result.Mfa is null ? Ok(result) : Ok(new { result.Mfa });
    }

    [HttpDelete("mfa/trusted-devices")]
    [Authorize]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> RevokeTrustedDevices([FromServices] StaffMfaService mfa,
        [FromServices] IAuthRepository auth, CancellationToken ct)
    {
        var identity = await GetMfaIdentityAsync(auth, ct);
        if (identity is not { } current) return Unauthorized();
        await mfa.RevokeTrustedDevicesAsync(current.User, ct);
        return NoContent();
    }

    [HttpPost("activity")]
    [Authorize(Roles = "Admin,Superadmin")]
    public IActionResult RecordActivity() => NoContent();

    [HttpGet("mfa")]
    [Authorize]
    public async Task<ActionResult<StaffMfaSettingsDto>> GetMfa([FromServices] StaffMfaService mfa,
        [FromServices] IAuthRepository auth, CancellationToken ct)
    {
        var identity = await GetMfaIdentityAsync(auth, ct);
        if (identity is not { } current) return Unauthorized();
        return Ok(await mfa.SettingsAsync(current.User, current.Session, ct));
    }

    [HttpPost("mfa/email/start")]
    [Authorize]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<ActionResult<StaffMfaChallengeDto>> StartMfaEmail([FromBody] StaffMfaEmailStart input,
        [FromServices] StaffMfaService mfa, [FromServices] IAuthRepository auth, CancellationToken ct)
    {
        var identity = await GetMfaIdentityAsync(auth, ct);
        if (identity is not { } current) return Unauthorized();
        return Ok(await mfa.StartEmailAsync(current.User, current.Session, input.Password, ct));
    }

    [HttpPost("mfa/email/verify")]
    [Authorize]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> VerifyMfaEmail([FromBody] StaffMfaEmailVerify input,
        [FromServices] StaffMfaService mfa, [FromServices] IAuthRepository auth, CancellationToken ct)
    {
        var identity = await GetMfaIdentityAsync(auth, ct);
        if (identity is not { } current) return Unauthorized();
        await mfa.VerifyEmailAsync(current.User, current.Session, input.Id, input.CodeId, input.Code, ct);
        return NoContent();
    }

    public sealed record StaffMfaEmailStart([property: Required, MaxLength(150)] string Password);
    public sealed record StaffMfaEmailVerify(Guid Id, Guid CodeId, [property: Required, MaxLength(6)] string Code);

    private async Task<(SenorArroz.Domain.Entities.User User, Guid Session)?> GetMfaIdentityAsync(
        IAuthRepository auth, CancellationToken ct)
    {
        if (GetCurrentUserId() is not { } userId || !Guid.TryParse(User.FindFirstValue("session_id"), out var session) ||
            !int.TryParse(User.FindFirstValue("tenant_id"), out var tenantId)) return null;
        var user = await auth.GetUserByIdWithBranchAsync(userId, ct);
        return user is not null && user.TenantId == tenantId ? (user, session) : null;
    }

    /// <summary>
    /// Renovar token de acceso
    /// </summary>
    /// <param name="refreshTokenDto">Refresh token</param>
    /// <returns>Nuevo token de acceso y refresh token</returns>
    [HttpPost("refresh")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<ActionResult<AuthResponseDto>> RefreshToken([FromBody] RefreshTokenDto refreshTokenDto)
    {
        var authHeader = Request.Headers.Authorization.FirstOrDefault();
        if (authHeader == null || !authHeader.StartsWith("Bearer "))
        {
            return BadRequest("Token de acceso requerido");
        }

        var token = authHeader["Bearer ".Length..].Trim();

        var command = new RefreshTokenCommand
        {
            Token = token,
            RefreshToken = refreshTokenDto.RefreshToken,
            IpAddress = GetIpAddress(),
            DeliveryAppVersion = DeliveryAppVersionHeaders.Read(Request),
            IsWebClient = DeliveryAppVersionHeaders.IsWebClient(Request)
        };

        var result = await _mediator.Send(command);
        return Ok(result);
    }

    /// <summary>
    /// Cerrar sesión
    /// </summary>
    /// <param name="refreshTokenDto">Refresh token a revocar</param>
    /// <returns>Confirmación de logout</returns>
    [HttpPost("logout")]
    [Authorize]
    public async Task<ActionResult> Logout([FromBody] RefreshTokenDto refreshTokenDto)
    {
        var command = new LogoutCommand
        {
            RefreshToken = refreshTokenDto.RefreshToken,
            IpAddress = GetIpAddress()
        };

        var result = await _mediator.Send(command);

        if (result)
            return Ok(new { message = "Sesión cerrada exitosamente" });

        return BadRequest("Error al cerrar sesión");
    }

    /// <summary>
    /// Cambiar contraseña
    /// </summary>
    /// <param name="changePasswordDto">Datos para cambio de contraseña</param>
    /// <returns>Confirmación del cambio</returns>
    [HttpPost("change-password")]
    [Authorize]
    public async Task<ActionResult> ChangePassword([FromBody] ChangePasswordDto changePasswordDto)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
            return Unauthorized();

        var command = _mapper.Map<ChangePasswordCommand>(changePasswordDto);
        command.UserId = userId.Value;

        var result = await _mediator.Send(command);

        if (result)
            return Ok(new { message = "Contraseña cambiada exitosamente" });

        return BadRequest("Error al cambiar la contraseña. Verifica tu contraseña actual.");
    }

    /// <summary>
    /// Obtener información del usuario autenticado
    /// </summary>
    /// <returns>Información del usuario</returns>
    [HttpGet("me")]
    [Authorize]
    public ActionResult<object> GetCurrentUser()
    {
        var userId = GetCurrentUserId();
        var userEmail = User.FindFirst(ClaimTypes.Email)?.Value;
        var userName = User.FindFirst(ClaimTypes.Name)?.Value;
        var userRole = User.FindFirst(ClaimTypes.Role)?.Value;
        var branchId = User.FindFirst("branch_id")?.Value;

        return Ok(new
        {
            id = userId,
            email = userEmail,
            name = userName,
            role = userRole,
            branchId = branchId != null ? int.Parse(branchId) : 0
        });
    }

    /// <summary>
    /// Validar si el token actual es válido
    /// </summary>
    /// <returns>Estado del token</returns>
    [HttpGet("validate")]
    [Authorize]
    public ActionResult ValidateToken()
    {
        return Ok(new
        {
            valid = true,
            message = "Token válido",
            expiresAt = User.FindFirst("exp")?.Value
        });
    }

    #region Private Methods

    private string GetIpAddress()
    {
        // Intentar obtener la IP real del cliente
        var ipAddress = Request.Headers["X-Forwarded-For"].FirstOrDefault();

        if (string.IsNullOrEmpty(ipAddress))
            ipAddress = Request.Headers["X-Real-IP"].FirstOrDefault();

        if (string.IsNullOrEmpty(ipAddress))
            ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();

        return ipAddress ?? "unknown";
    }

    private int? GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier);
        return userIdClaim != null && int.TryParse(userIdClaim.Value, out var userId) ? userId : null;
    }

    /// <summary>
    /// Solicitar recuperación de contraseña
    /// </summary>
    /// <param name="forgotPasswordDto">Email del usuario</param>
    /// <returns>Confirmación de envío</returns>
    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<ActionResult> ForgotPassword([FromBody] ForgotPasswordDto forgotPasswordDto, IConfiguration _configuration)
    { 

        if (string.IsNullOrEmpty(_configuration["FrontendSettings:ResetPasswordUrl"]))
        {
            return BadRequest("No se ha configurado la ruta para recuperar la contraseña");
        }
        
        var resetUrl = _configuration["FrontendSettings:ResetPasswordUrl"]??string.Empty; 

        var command = new ForgotPasswordCommand
        {
            Email = forgotPasswordDto.Email,
            ResetUrl = resetUrl
        };

        var result = await _mediator.Send(command);

        // Always return success to prevent email enumeration
        return Ok(new
        {
            message = "Si el email existe en nuestro sistema, se procesó la solicitud de recuperación."
        });
    }

    /// <summary>
    /// Validar token de recuperación
    /// </summary>
    /// <param name="validateTokenDto">Token y email</param>
    /// <returns>Estado del token</returns>
    [HttpPost("validate-reset-token")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<ActionResult> ValidateResetToken([FromBody] ValidateResetTokenDto validateTokenDto)
    {
        var query = new ValidateResetTokenQuery
        {
            Token = validateTokenDto.Token,
            Email = validateTokenDto.Email
        };

        var result = await _mediator.Send(query);

        if (!result.IsValid)
        {
            return BadRequest(new { message = result.Message });
        }

        return Ok(new
        {
            message = result.Message,
            userName = result.UserName,
            expiresAt = result.ExpiresAt
        });
    }

    /// <summary>
    /// Restablecer contraseña
    /// </summary>
    /// <param name="resetPasswordDto">Datos para restablecer contraseña</param>
    /// <returns>Confirmación del restablecimiento</returns>
    [HttpPost("reset-password")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<ActionResult> ResetPassword([FromBody] ResetPasswordDto resetPasswordDto)
    {
        var command = new ResetPasswordCommand
        {
            Token = resetPasswordDto.Token,
            Email = resetPasswordDto.Email,
            NewPassword = resetPasswordDto.NewPassword,
            IpAddress = GetIpAddress()
        };

        var result = await _mediator.Send(command);

        if (result)
        {
            return Ok(new
            {
                message = "Contraseña restablecida exitosamente. La confirmación quedó en cola para envío."
            });
        }

        return BadRequest("Error al restablecer la contraseña");
    }


    #endregion
}

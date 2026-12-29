using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Auth.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Helpers;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Domain.Interfaces.Services;

namespace SenorArroz.Application.Features.Auth.Commands
{
    public sealed record PosLoginSucceeded(int TenantId, int BranchId, int UserId) : INotification;

    public class LoginHandler(
        IAuthRepository authRepository,
        IRefreshTokenRepository refreshTokenRepository,
        IJwtService jwtService,
        IMapper mapper,
        IClock clock,
        IApplicationDbContext db,
        IDeliveryAppVersionPolicy deliveryAppVersionPolicy,
        StaffMfaService? staffMfa = null,
        IPublisher? publisher = null) : IRequestHandler<LoginCommand, AuthResponseDto>
    {
        private readonly IAuthRepository _authRepository = authRepository;
        private readonly IRefreshTokenRepository _refreshTokenRepository = refreshTokenRepository;
        private readonly IJwtService _jwtService = jwtService;
        private readonly IMapper _mapper = mapper;
        private readonly IClock _clock = clock;
        private readonly IApplicationDbContext _db = db;
        private readonly IDeliveryAppVersionPolicy _deliveryAppVersionPolicy = deliveryAppVersionPolicy;

        public async Task<AuthResponseDto> Handle(LoginCommand request, CancellationToken cancellationToken)
        {
            // Validar usuario
            var user = await _authRepository.GetUserByEmailAsync(request.Email, cancellationToken) ?? throw new BusinessException("Credenciales inválidas");

            var requiresMfa = staffMfa?.Required(user.TenantId, user.Id) == true;
            if (request.MfaId is null &&
                (string.IsNullOrWhiteSpace(request.Password) || !await _authRepository.ValidatePasswordAsync(user, request.Password)))
                throw new BusinessException("Credenciales inválidas");
            if (!requiresMfa && (request.MfaId is not null || request.RecoveryCode is not null))
                throw new BusinessException("Credenciales inválidas");

            if (!TenantAccessRules.CanAuthenticate(user))
                throw new BusinessException("Credenciales inválidas");

            var isDeliveryman = user.Role == UserRole.Deliveryman;
            // Otros clientes de la API que no envían cabecera web siguen usando
            // su rol habitual. Flutter se identifica por versión/instalación.
            var hasDeliveryAppMetadata = !string.IsNullOrWhiteSpace(request.DeviceInstallationId)
                || request.DeliveryAppVersion?.VersionName is not null
                || request.DeliveryAppVersion?.BuildNumber is not null
                || request.DeliveryAppVersion?.PackageName is not null;
            var isDeliveryAppLogin = !request.IsWebClient && (isDeliveryman || hasDeliveryAppMetadata);
            if (user.Role == UserRole.Kitchen && !user.WebAccessEnabled)
                throw new BusinessException("Esta cuenta registra almuerzos desde la pantalla compartida de cocina.");
            if (request.IsWebClient && isDeliveryman && !user.WebAccessEnabled)
                throw new DeliverymanWebAccessDeniedException();
            if (isDeliveryAppLogin)
            {
                if (!user.CanDeliver)
                    throw new BusinessException("No tienes habilitado el acceso a la app de domicilios.");
                _deliveryAppVersionPolicy.EnsureCompatible(request.DeliveryAppVersion);
            }

            var sessionId = Guid.NewGuid();
            var deviceInstallationId = isDeliveryAppLogin
                ? NormalizeDeviceId(request.DeviceInstallationId)
                : null;

            using var mfaTenant = requiresMfa ? staffMfa!.BeginTenant(user.TenantId) : null;
            await using var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
                ? await _db.Database.BeginTransactionAsync(cancellationToken) : null;
            await DeliveryRouteScope.LockDriversAsync(_db, [user.Id], cancellationToken);
            var trackedUser = await _db.Users.FirstAsync(
                    candidate => candidate.Id == user.Id && candidate.Active,
                    cancellationToken);
            if ((isDeliveryAppLogin || isDeliveryman) && request.MfaId is null)
                await DeliveryRouteScope.EnsureDeliveryLoginAvailableAsync(_db, trackedUser, _clock.UtcNow, cancellationToken);
            var separateDeliverySession = UserSessionRules.HasSeparateDeliverySession(trackedUser);
            DateTime? mfaEnd = null;
            string[]? recoveryCodes = null;
            string? trustedDeviceToken = null;
            var trustedDeviceHours = 0;
            if (requiresMfa)
            {
                if (trackedUser.PasswordHash != user.PasswordHash || trackedUser.Email != user.Email)
                    throw new BusinessException("Las credenciales cambiaron. Vuelve a iniciar sesión.");
                var step = await staffMfa!.LoginAsync(trackedUser, request, isDeliveryAppLogin, deviceInstallationId, cancellationToken);
                if (step.Challenge is not null || step.Error is not null)
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                    if (step.Error is not null) throw new BusinessException(step.Error);
                    await staffMfa.SendAsync(trackedUser, step, cancellationToken);
                    return new AuthResponseDto { Mfa = step.Challenge };
                }
                if ((isDeliveryAppLogin || isDeliveryman) && request.MfaId is not null)
                    await DeliveryRouteScope.EnsureDeliveryLoginAvailableAsync(_db, trackedUser, _clock.UtcNow, cancellationToken);
                var trustedWeb = request.IsWebClient && separateDeliverySession &&
                    (step.UsedTrustedDevice || step.TrustedDeviceToken is not null);
                mfaEnd = await staffMfa.RecordSessionAsync(trackedUser, sessionId,
                    isDeliveryAppLogin && separateDeliverySession, step.UsedTrustedDevice, trustedWeb, cancellationToken);
                if (step.RecoveryCodes is { Length: > 0 }) recoveryCodes = step.RecoveryCodes;
                trustedDeviceToken = step.TrustedDeviceToken;
                trustedDeviceHours = step.TrustedDeviceHours;
            }
            if (isDeliveryAppLogin && separateDeliverySession)
            {
                trackedUser.ActiveDeliverySessionId = sessionId;
                user.ActiveDeliverySessionId = sessionId;
            }
            else
            {
                trackedUser.ActiveSessionId = sessionId;
                user.ActiveSessionId = sessionId;
                if (!separateDeliverySession)
                    trackedUser.ActiveDeliverySessionId = user.ActiveDeliverySessionId = null;
            }

            if (isDeliveryAppLogin || !separateDeliverySession)
            {
                var activeWorkSessions = await _db.DeliveryWorkSessions
                    .Where(candidate => candidate.DeliverymanId == user.Id
                        && candidate.Status == DeliveryWorkSessionStatus.Active
                        && (!isDeliveryAppLogin || deviceInstallationId == null
                            || candidate.DeviceInstallationId != deviceInstallationId))
                    .ToListAsync(cancellationToken);
                foreach (var workSession in activeWorkSessions)
                    workSession.Close(_clock.UtcNow, DeliveryWorkSessionEndReason.UserChange);

                var previousDeviceTokens = await _db.UserDeviceTokens
                    .Where(candidate => candidate.UserId == user.Id)
                    .ToListAsync(cancellationToken);
                _db.UserDeviceTokens.RemoveRange(previousDeviceTokens);
            }
            await _db.SaveChangesAsync(cancellationToken);

            var accessToken = isDeliveryAppLogin && !isDeliveryman
                ? _jwtService.GenerateAccessToken(user, sessionId, deviceInstallationId, "Deliveryman")
                : _jwtService.GenerateAccessToken(user, sessionId, deviceInstallationId);
            var refreshToken = _jwtService.GenerateRefreshToken();

            // Crear refresh token entity
            var refreshTokenEntity = new RefreshToken
            {
                TenantId = user.TenantId,
                UserId = user.Id,
                SessionId = sessionId,
                Token = refreshToken,
                ExpiresAt = mfaEnd ?? _clock.UtcNow.AddDays(7)
            };

            await _refreshTokenRepository.AddAsync(refreshTokenEntity, cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);

            if (request.IsWebClient && publisher is not null && trackedUser.WebAccessEnabled
                && trackedUser.Role is UserRole.Cashier or UserRole.Admin or UserRole.Superadmin)
                await publisher.Publish(new PosLoginSucceeded(trackedUser.TenantId, trackedUser.BranchId, trackedUser.Id), cancellationToken);

            // Mapear respuesta
            var userInfo = _mapper.Map<UserInfoDto>(user);
            if (isDeliveryAppLogin)
                userInfo.Role = "Deliveryman";

            return new AuthResponseDto
            {
                Token = accessToken,
                RefreshToken = refreshToken,
                ExpiresAt = _clock.UtcNow.AddMinutes(requiresMfa ? staffMfa!.TokenLifetimeMinutes : 720),
                User = userInfo,
                RecoveryCodes = recoveryCodes,
                TrustedDeviceToken = trustedDeviceToken,
                TrustedDeviceHours = trustedDeviceHours
            };
        }

        private static string? NormalizeDeviceId(string? value)
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            return normalized is { Length: > 64 } ? normalized[..64] : normalized;
        }
    }
}

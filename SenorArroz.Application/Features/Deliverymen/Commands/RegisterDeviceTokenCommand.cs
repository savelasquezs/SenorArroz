using MediatR;
using Microsoft.Extensions.Logging;
using SenorArroz.Application.Common.Helpers;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Features.Deliverymen.Commands;

public class RegisterDeviceTokenCommand : IRequest
{
    public string Token { get; set; } = string.Empty;
    public string Platform { get; set; } = "android";
}

public class RegisterDeviceTokenHandler : IRequestHandler<RegisterDeviceTokenCommand>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;

    private readonly IFcmPushService? _push;
    private readonly ILogger<RegisterDeviceTokenHandler>? _logger;

    public RegisterDeviceTokenHandler(IApplicationDbContext db, ICurrentUser currentUser, IClock clock,
        IFcmPushService? push = null, ILogger<RegisterDeviceTokenHandler>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _clock = clock;
        _push = push;
        _logger = logger;
    }

    public async Task Handle(RegisterDeviceTokenCommand request, CancellationToken cancellationToken)
    {
        if (!_currentUser.IsAuthenticated)
            throw new UnauthorizedAccessException("Usuario no autenticado.");
        var userId = _currentUser.Id;
        var tenantId = await _db.Users
            .Where(user => user.Id == userId && user.Active)
            .Select(user => (int?)user.TenantId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new BusinessException("Usuario no encontrado.");

        var existing = await _db.UserDeviceTokens
            .FirstOrDefaultAsync(t => t.Token == request.Token, cancellationToken);

        var newLogin = existing is null || existing.UserId != userId;
        if (existing is not null)
        {
            // Actualiza el usuario asociado (puede cambiar de dispositivo) y timestamp
            existing.UserId = userId;
            existing.TenantId = tenantId;
            existing.Platform = request.Platform;
            existing.LastSeenAt = _clock.UtcNow;
        }
        else
        {
            existing = new UserDeviceToken
            {
                TenantId = tenantId,
                UserId = userId,
                Token = request.Token,
                Platform = request.Platform,
                LastSeenAt = _clock.UtcNow,
            };
            _db.UserDeviceTokens.Add(existing);
        }

        var code = newLogin && _push is not null
            ? await DeliveryPhoneVerification.PrepareAsync(_db, existing, _currentUser, _clock.UtcNow, cancellationToken)
            : null;
        await _db.SaveChangesAsync(cancellationToken);
        if (code is null) return;
        try
        {
            await _push!.SendToTokensAsync([request.Token], "¿Usas un celular de domicilios?",
                $"Desde el WhatsApp compartido envía Vincular {code} al chat de Señor Arroz en 10 minutos. Si es personal, ignora este aviso.",
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning("No se pudo notificar la verificación de equipo a {UserId}: {Error}", userId, ex.GetType().Name);
        }
    }
}

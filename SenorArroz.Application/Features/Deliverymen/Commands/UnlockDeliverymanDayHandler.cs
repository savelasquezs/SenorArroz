using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Application.Features.Deliverymen.Commands;

public class UnlockDeliverymanDayHandler : IRequestHandler<UnlockDeliverymanDayCommand, Unit>
{
    private readonly IApplicationDbContext _context;
    private readonly IUserRepository _userRepository;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branchContext;
    private readonly IClock _clock;

    public UnlockDeliverymanDayHandler(
        IApplicationDbContext context,
        IUserRepository userRepository,
        ICurrentUser currentUser,
        IBranchContext branchContext,
        IClock clock)
    {
        _context = context;
        _userRepository = userRepository;
        _currentUser = currentUser;
        _branchContext = branchContext;
        _clock = clock;
    }

    public async Task<Unit> Handle(UnlockDeliverymanDayCommand request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Date) || !DateOnly.TryParse(request.Date, out var day))
            throw new BusinessException("Fecha inválida (use YYYY-MM-DD)");

        var deliveryman = await _userRepository.GetByIdAsync(request.DeliverymanId, cancellationToken);
        if (deliveryman == null)
            throw new BusinessException("El domiciliario no existe");
        _branchContext.EnsureAccess(deliveryman.BranchId);
        if (!deliveryman.CanDeliver && !await _context.Orders.AsNoTracking()
                .AnyAsync(order => order.DeliveryManId == deliveryman.Id, cancellationToken))
            throw new BusinessException("El usuario no es un domiciliario");

        var branchId = Roles.IsSuperadmin(_currentUser.Role)
            ? deliveryman.BranchId
            : _currentUser.BranchId;
        if (!Roles.IsSuperadmin(_currentUser.Role) && deliveryman.BranchId != branchId)
            throw new BusinessException("No tienes permisos");

        await using var transaction = _context.Database.IsRelational() && _context.Database.CurrentTransaction is null
            ? await _context.Database.BeginTransactionAsync(cancellationToken) : null;
        await DeliveryRouteScope.LockDriversAsync(_context, [deliveryman.Id], cancellationToken);
        var user = await _context.Users.SingleAsync(u => u.Id == deliveryman.Id && u.BranchId == branchId, cancellationToken);
        var blockedDate = user.DeliveryLoginBlockedAtUtc is DateTime blockedAt
            ? ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(blockedAt)
            : (DateOnly?)null;
        var unlockAccess = blockedDate.HasValue && (day == blockedDate
            || day == ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow));
        var stateDate = unlockAccess ? blockedDate!.Value : day;
        var state = await _context.DeliverymanDayStates
            .FirstOrDefaultAsync(
                s => s.BranchId == branchId
                     && s.DeliverymanId == request.DeliverymanId
                     && s.Date == stateDate,
                cancellationToken);

        if (state == null && !unlockAccess)
            throw new BusinessException("No hay liquidación registrada para este día");

        if (state != null)
        {
            state.Blocked = false;
            state.UnlockedAt = _clock.UtcNow;
            state.UnlockedById = _currentUser.Id;
        }
        if (unlockAccess) user.DeliveryLoginBlockedAtUtc = null;

        await _context.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return Unit.Value;
    }
}

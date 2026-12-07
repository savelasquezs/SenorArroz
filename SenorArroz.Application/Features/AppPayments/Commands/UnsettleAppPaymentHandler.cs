using SenorArroz.Application.Common.Helpers;
// SenorArroz.Application/Features/AppPayments/Commands/UnsettleAppPaymentHandler.cs
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Application.Features.AppPayments.Commands;

public class UnsettleAppPaymentHandler : IRequestHandler<UnsettleAppPaymentCommand, bool>
{
    private readonly IAppPaymentRepository _appPaymentRepository;
    private readonly IApplicationDbContext _context;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branchContext;

    public UnsettleAppPaymentHandler(
        IAppPaymentRepository appPaymentRepository,
        IApplicationDbContext context,
        ICurrentUser currentUser,
        IBranchContext branchContext)
    {
        _appPaymentRepository = appPaymentRepository;
        _context = context;
        _currentUser = currentUser;
        _branchContext = branchContext;
    }

    public async Task<bool> Handle(UnsettleAppPaymentCommand request, CancellationToken cancellationToken)
    {
        // Validate app payment exists
        var appPayment = await _appPaymentRepository.GetByIdAsync(request.Id, cancellationToken);
        if (appPayment == null)
            return false;
        OrderAccessRules.EnsureAccess(appPayment.Order, _currentUser, _branchContext);
        OrderAccessRules.EnsurePaymentBranch(appPayment.Order, appPayment.App.Bank.BranchId);

        // Check if user has access to this app payment's branch
        if (appPayment.IsReversed)
            throw new BusinessException("No se puede desliquidar un pago revertido.");

        // Check if not settled
        if (!appPayment.IsSetted)
            return true; // Already unsettled

        var settlementBankPayment = await FindSettlementBankPaymentAsync(appPayment, cancellationToken);
        if (settlementBankPayment == null)
            throw new BusinessException("No se encontró el ingreso bancario creado por esta liquidación. No se desliquidó para evitar duplicar caja.");

        if (settlementBankPayment.IsVerified || settlementBankPayment.VerifiedAt.HasValue)
            throw new BusinessException("No se puede desliquidar este pago porque el ingreso bancario de la liquidación ya está verificado.");

        var trackedAppPayment = await _context.AppPayments
            .FirstOrDefaultAsync(ap => ap.Id == appPayment.Id, cancellationToken);
        if (trackedAppPayment == null)
            return false;

        var commissionKey = WompiSettlementAccounting.ExpenseKey(appPayment.Id);
        var commission = await _context.ExpenseHeaders
            .Include(x => x.ExpenseDetails).Include(x => x.ExpenseBankPayments)
            .SingleOrDefaultAsync(x => x.BranchId == appPayment.Order.BranchId
                && x.InventoryOperationKey == commissionKey, cancellationToken);
        if (commission is not null && await _context.CashRegisterClosures.AnyAsync(
            x => x.BranchId == commission.BranchId && x.ClosedAt >= commission.CreatedAt, cancellationToken))
            throw new BusinessException("La comisión de Wompi ya está incluida en un cierre de caja; no se puede desliquidar.");

        var sourceIds = AppSettlementBankPaymentSourceIds.Parse(settlementBankPayment.AppSettlementSourcePaymentIds);
        var remainingSourceIds = sourceIds
            .Where(id => id != appPayment.Id)
            .ToList();

        var settledAmount = commission is not null ? appPayment.Amount : appPayment.ActualSettledAmount ?? appPayment.Amount;
        if (settlementBankPayment.Amount < settledAmount)
            throw new BusinessException("El ingreso bancario de la liquidación es menor al pago que se intenta desliquidar.");

        if (settlementBankPayment.Amount == settledAmount)
        {
            _context.BankPayments.Remove(settlementBankPayment);
        }
        else
        {
            settlementBankPayment.Amount -= settledAmount;
            settlementBankPayment.AppSettlementSourcePaymentIds = AppSettlementBankPaymentSourceIds.Serialize(remainingSourceIds);
        }

        trackedAppPayment.IsSetted = false;
        trackedAppPayment.ActualSettledAmount = null;
        trackedAppPayment.SettlementVariance = null;
        if (commission is not null)
        {
            _context.ExpenseDetails.RemoveRange(commission.ExpenseDetails);
            _context.ExpenseBankPayments.RemoveRange(commission.ExpenseBankPayments);
            _context.ExpenseHeaders.Remove(commission);
        }
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<SenorArroz.Domain.Entities.BankPayment?> FindSettlementBankPaymentAsync(
        SenorArroz.Domain.Entities.AppPayment appPayment,
        CancellationToken cancellationToken)
    {
        var candidates = await _context.BankPayments
            .Where(bp => bp.IsAppSettlement
                && bp.BankId == appPayment.App.BankId
                && !bp.SourceReservationDepositId.HasValue)
            .OrderByDescending(bp => bp.CreatedAt)
            .ToListAsync(cancellationToken);

        var linked = candidates.FirstOrDefault(bp =>
            AppSettlementBankPaymentSourceIds.Parse(bp.AppSettlementSourcePaymentIds).Contains(appPayment.Id));
        if (linked != null)
            return linked;

        return candidates.FirstOrDefault(bp =>
            bp.OrderId == appPayment.OrderId
            && bp.Amount == appPayment.Amount
            && string.IsNullOrWhiteSpace(bp.AppSettlementSourcePaymentIds));
    }
}

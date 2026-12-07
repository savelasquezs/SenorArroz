using SenorArroz.Application.Common.Helpers;
// SenorArroz.Application/Features/AppPayments/Commands/SettleAppPaymentHandler.cs
using MediatR;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Application.Features.AppPayments.Commands;

public class SettleAppPaymentHandler : IRequestHandler<SettleAppPaymentCommand, bool>
{
    private readonly IAppPaymentRepository _appPaymentRepository;
    private readonly IBankPaymentRepository _bankPaymentRepository;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branchContext;
    private readonly IApplicationDbContext _context;

    public SettleAppPaymentHandler(
        IAppPaymentRepository appPaymentRepository,
        IBankPaymentRepository bankPaymentRepository,
        ICurrentUser currentUser,
        IBranchContext branchContext,
        IApplicationDbContext context)
    {
        _appPaymentRepository = appPaymentRepository;
        _bankPaymentRepository = bankPaymentRepository;
        _currentUser = currentUser;
        _branchContext = branchContext;
        _context = context;
    }

    public async Task<bool> Handle(SettleAppPaymentCommand request, CancellationToken cancellationToken)
    {
        if (!Roles.IsSuperadminOrAdminOrCashier(_currentUser.Role))
            throw new BusinessException("Solo administradores y cajeros pueden liquidar pagos de apps.");

        // Validate app payment exists
        var appPayment = await _appPaymentRepository.GetByIdAsync(request.Id, cancellationToken);
        if (appPayment == null)
            return false;
        OrderAccessRules.EnsureAccess(appPayment.Order, _currentUser, _branchContext);
        OrderAccessRules.EnsurePaymentBranch(appPayment.Order, appPayment.App.Bank.BranchId);
        if (appPayment.Order.BranchId != appPayment.App.Bank.BranchId)
            throw new BusinessException("El pago, la app y el banco deben pertenecer a la misma sucursal.");

        // Check if user has access to this app payment's branch

        // Check if already settled
        if (appPayment.IsSetted)
            return true; // Already settled
        if (appPayment.IsReversed)
            throw new BusinessException("No se puede liquidar un pago revertido.");
        if (appPayment.ExpectedNetAmount.HasValue || await WompiSettlementAccounting.IsWompiAsync(_context, appPayment.AppId, cancellationToken))
            throw new BusinessException(
                "Este pago de app debe liquidarse indicando el valor real consignado.");

        // Mark app payment as settled
        var settled = await _appPaymentRepository.SettlePaymentsAsync(new[] { request.Id }, cancellationToken);
        if (!settled)
            return false;

        // Create corresponding bank payment as per specifications
        var bankPayment = new BankPayment
        {
            OrderId = appPayment.OrderId,
            BankId = appPayment.App.BankId, // Use the same bank as the app
            Amount = appPayment.Amount,
            IsAppSettlement = true,
            AppSettlementSourcePaymentIds = AppSettlementBankPaymentSourceIds.Serialize(new[] { appPayment.Id })
        };

        await _bankPaymentRepository.CreateAsync(bankPayment, cancellationToken);

        return true;
    }
}

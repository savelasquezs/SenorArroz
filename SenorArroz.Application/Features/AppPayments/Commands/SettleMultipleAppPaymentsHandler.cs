using SenorArroz.Application.Common.Helpers;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Features.AppPayments.Commands;

public sealed class SettleMultipleAppPaymentsHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IBranchContext branchContext,
    IClock? clock = null)
    : IRequestHandler<SettleMultipleAppPaymentsCommand, bool>
{
    public async Task<bool> Handle(
        SettleMultipleAppPaymentsCommand request,
        CancellationToken ct)
    {
        if (!Roles.IsSuperadminOrAdminOrCashier(currentUser.Role))
            throw new BusinessException("Solo administradores y cajeros pueden liquidar pagos de apps.");

        var ids = request.PaymentIds.Distinct().ToList();
        if (ids.Count == 0)
            throw new BusinessException("Se requiere al menos un pago.");

        var payments = await db.AppPayments
            .Include(x => x.App)
                .ThenInclude(x => x.Bank)
            .Include(x => x.Order)
            .Where(x => ids.Contains(x.Id))
            .OrderBy(x => x.Id)
            .ToListAsync(ct);
        if (payments.Count != ids.Count)
            throw new BusinessException("Uno o más pagos seleccionados no existen.");
        if (payments.Any(x => x.IsSetted))
            throw new BusinessException("Uno o más pagos ya fueron liquidados.");
        if (payments.Any(x => x.IsReversed))
            throw new BusinessException("No se puede liquidar un pago revertido.");

        var branchIds = payments.Select(x => x.Order.BranchId).Distinct().ToList();
        var appIds = payments.Select(x => x.AppId).Distinct().ToList();
        var bankIds = payments.Select(x => x.App.BankId).Distinct().ToList();
        if (branchIds.Count != 1 || appIds.Count != 1 || bankIds.Count != 1)
            throw new BusinessException(
                "La liquidación debe contener pagos de una sola sucursal, app y banco.");
        foreach (var payment in payments)
        {
            OrderAccessRules.EnsureAccess(payment.Order, currentUser, branchContext);
            OrderAccessRules.EnsurePaymentBranch(payment.Order, payment.App.Bank.BranchId);
        }

        var isWompi = await WompiSettlementAccounting.IsWompiAsync(db, appIds[0], ct);
        var containsEstimatedNet = payments.Any(x => x.ExpectedNetAmount.HasValue);
        if ((isWompi || containsEstimatedNet) && !request.ActualAmount.HasValue)
            throw new BusinessException(
                "Ingresa el valor real consignado por la app para liquidar el pago.");
        var expectedTotal = payments.Sum(x => isWompi ? x.Amount : x.ExpectedNetAmount ?? x.Amount);
        var actualTotal = request.ActualAmount ?? expectedTotal;
        if (actualTotal <= 0 || expectedTotal <= 0)
            throw new BusinessException("Los valores de la liquidación deben ser mayores que cero.");
        if (isWompi && (actualTotal > expectedTotal || actualTotal != decimal.Truncate(actualTotal)
            || payments.Any(x => x.Amount <= 0 || x.Amount != decimal.Truncate(x.Amount))))
            throw new BusinessException("El valor recibido de Wompi debe estar en pesos enteros y no superar el importe original.");

        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var allocated = 0m;
        var cumulativeExpected = 0m;
        var settledAt = clock?.UtcNow ?? DateTime.UtcNow;
        for (var index = 0; index < payments.Count; index++)
        {
            var payment = payments[index];
            var expected = isWompi ? payment.Amount : payment.ExpectedNetAmount ?? payment.Amount;
            cumulativeExpected += expected;
            var actual = index == payments.Count - 1
                ? actualTotal - allocated
                : isWompi ? decimal.Round(actualTotal * cumulativeExpected / expectedTotal, 0, MidpointRounding.AwayFromZero) - allocated
                : decimal.Round(
                    actualTotal * expected / expectedTotal,
                    isWompi ? 0 : 2,
                    MidpointRounding.AwayFromZero);
            allocated += actual;
            payment.ActualSettledAmount = actual;
            payment.SettlementVariance = actual - expected;
            payment.IsSetted = true;
            if (isWompi)
                await WompiSettlementAccounting.AddCommissionAsync(db, payment, actual, currentUser.Id, settledAt, ct);
        }

        db.BankPayments.Add(new BankPayment
        {
            OrderId = payments[0].OrderId,
            BankId = bankIds[0],
            // Gross credit minus the linked bank commission equals the actual deposit.
            Amount = isWompi ? expectedTotal : actualTotal,
            IsAppSettlement = true,
            CreatedAt = settledAt,
            UpdatedAt = settledAt,
            AppSettlementSourcePaymentIds =
                AppSettlementBankPaymentSourceIds.Serialize(payments.Select(x => x.Id))
        });
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return true;
    }
}

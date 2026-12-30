using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.CashRegister.DTOs;
using SenorArroz.Application.Features.CashRegister.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Application.Features.CashRegister.Queries;

public class GetCashRegisterExpectedHandler : IRequestHandler<GetCashRegisterExpectedQuery, CashRegisterExpectedDto>
{
    private readonly ICashRegisterClosureRepository _closureRepository;
    private readonly IBankRepository _bankRepository;
    private readonly IApplicationDbContext _context;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;

    public GetCashRegisterExpectedHandler(
        ICashRegisterClosureRepository closureRepository,
        IBankRepository bankRepository,
        IApplicationDbContext context,
        ICurrentUser currentUser,
        IClock clock)
    {
        _closureRepository = closureRepository;
        _bankRepository = bankRepository;
        _context = context;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task<CashRegisterExpectedDto> Handle(GetCashRegisterExpectedQuery request, CancellationToken cancellationToken)
    {
        int branchId = request.BranchId ?? _currentUser.BranchId;

        var lastClosure = await _closureRepository.GetLastByBranchAsync(branchId, cancellationToken);
        bool canSeeHiddenBanks = Roles.IsAdminOrSuperadmin(_currentUser.Role);
        var allBanks = (await _bankRepository.GetByBranchIdAsync(branchId, excludeHiddenBanks: false, cancellationToken)).ToList();
        var hiddenBankIds = allBanks
            .Where(b => b.Type == BankType.CashVault || b.Type == BankType.RealVault)
            .Select(b => b.Id)
            .ToHashSet();

        DateTime since;
        DateTime now;

        if (lastClosure is null)
        {
            since = ColombiaTimeHelper.GetTodayStartInUtcFromUtc(_clock.UtcNow);
            now = ColombiaTimeHelper.GetTodayEndInUtcFromUtc(_clock.UtcNow);
        }
        else
        {
            since = lastClosure.ClosedAt;
            now = _clock.UtcNow;
        }

        decimal openingCash = lastClosure?.ClosingCash ?? 0;

        decimal openingBanksActual = 0;
        decimal openingHiddenBanksActual = 0;
        if (lastClosure != null)
        {
            foreach (var r in lastClosure.BankReconciliations)
            {
                openingBanksActual += r.ActualBalance;
                if (hiddenBankIds.Contains(r.BankId))
                    openingHiddenBanksActual += r.ActualBalance;
            }
        }

        // Snapshot de préstamos en el último cierre; si no hay filas (cuadres previos a esta lógica), no sumar préstamo en apertura global.
        decimal openingInformalFromLastClosure = 0;
        if (lastClosure?.InformalLoans is { Count: > 0 })
            openingInformalFromLastClosure = lastClosure.InformalLoans.Sum(x => x.Amount);

        var openingUnsettledAppsTotal = CashRegisterUnsettledAppsHelper.SumSnapshot(lastClosure?.PendingAppPaymentsSnapshot);

        var openingGlobalTotal = openingCash + openingBanksActual + openingInformalFromLastClosure + openingUnsettledAppsTotal;

        var informalLoansActiveTotal = await _context.BranchInformalLoans
            .Where(l => l.BranchId == branchId && l.DeactivatedAt == null)
            .SumAsync(l => l.Amount, cancellationToken);

        var activeBankLoanBalances = await _context.BranchInformalLoans
            .Where(l => l.BranchId == branchId && l.BankId != null && l.DeactivatedAt == null)
            .GroupBy(l => l.BankId!.Value)
            .Select(group => new { BankId = group.Key, Amount = group.Sum(loan => loan.Amount) })
            .ToDictionaryAsync(row => row.BankId, row => row.Amount, cancellationToken);
        var bankLoanExpenseConversions = await _context.BranchInformalLoanPayments
            .Where(payment => payment.Loan.BranchId == branchId
                && payment.Loan.BankId != null
                && payment.Kind == BranchInformalLoanPaymentKind.Expense)
            .GroupBy(payment => payment.Loan.BankId!.Value)
            .Select(group => new { BankId = group.Key, Amount = group.Sum(payment => payment.Amount) })
            .ToDictionaryAsync(row => row.BankId, row => row.Amount, cancellationToken);

        var expensesInPeriodTotal = await _context.ExpenseHeaders
            .Where(eh => eh.BranchId == branchId && eh.CreatedAt > since && eh.CreatedAt <= now)
            .SumAsync(eh => (decimal)(eh.Total ?? 0), cancellationToken);

        // Candidatos: entregados que podrían caer en el período por instante contable (PrepareAt/CreatedAt) o actividad reciente.
        var lookback = since.AddDays(-400);
        var deliveredCandidates = await _context.Orders
            .AsNoTracking()
            .Where(o => o.BranchId == branchId && o.Status == OrderStatus.Delivered)
            .Where(o =>
                o.UpdatedAt > lookback
                || o.CreatedAt > lookback
                || (o.PrepareAt != null && o.PrepareAt > lookback))
            .Select(o => new
            {
                o.Id,
                o.Total,
                ReservationDepositsTotal = o.Deposits.Sum(d => d.Amount),
                BankPaymentsTotal = o.BankPayments
                    .Where(bp => !bp.SourceReservationDepositId.HasValue
                        && !bp.IsAppSettlement
                        && !o.Deposits.Any(d =>
                            !d.IsEffective
                            && d.BankId == bp.BankId
                            && !d.AppId.HasValue
                            && d.Amount == bp.Amount
                            && d.ReceivedAt <= bp.CreatedAt))
                    .Sum(bp => bp.Amount),
                o.PrepareAt,
                o.CreatedAt,
                o.Status,
            })
            .ToListAsync(cancellationToken);

        decimal salesInPeriodTotal = 0;
        foreach (var row in deliveredCandidates)
        {
            if (CashRegisterPeriodHelper.IsDeliveredSaleInCashRegisterPeriod(row.Status, row.PrepareAt, row.CreatedAt, since, now))
                salesInPeriodTotal += Math.Max(0m, (decimal)row.Total - row.ReservationDepositsTotal - row.BankPaymentsTotal);
        }

        var reservationDepositsInPeriodTotal = await _context.ReservationDeposits
            .Where(d => d.BranchId == branchId && d.ReceivedAt > since && d.ReceivedAt <= now)
            .SumAsync(d => d.Amount, cancellationToken);

        var bankPaymentsInPeriodTotal = await _context.BankPayments
            .Where(bp => bp.Bank.BranchId == branchId
                && !bp.SourceReservationDepositId.HasValue
                && !bp.IsAppSettlement
                && !bp.Order.Deposits.Any(d =>
                    !d.IsEffective
                    && d.BankId == bp.BankId
                    && !d.AppId.HasValue
                    && d.Amount == bp.Amount
                    && d.ReceivedAt <= bp.CreatedAt)
                && bp.CreatedAt > since && bp.CreatedAt <= now)
            .SumAsync(bp => bp.Amount, cancellationToken);

        // Los abonos y transferencias de pedidos se cuentan cuando se reciben. Los BankPayments que representan abonos
        // de reserva se contabilizan por ReservationDeposit.ReceivedAt. Los creados por liquidar apps solo mueven el
        // saldo retenido a banco: afectan el banco, pero no agregan una venta/entrada nueva al global del periodo.
        var expectedGlobalTotal = openingGlobalTotal + salesInPeriodTotal - expensesInPeriodTotal + reservationDepositsInPeriodTotal + bankPaymentsInPeriodTotal;

        var exemptOrderIds = await CashRegisterExemptOrderIds.ActiveExemptOrderIdsAsync(_context, branchId, cancellationToken);

        var todayCol = ColombiaTimeHelper.GetPrepareAtSqlTruncDayUtc(_clock.UtcNow);

        var undeliveredOrdersCount = await _context.Orders
            .Where(o => o.BranchId == branchId
                && o.Status != OrderStatus.Delivered
                && o.Status != OrderStatus.Cancelled
                && o.Status != OrderStatus.AwaitingPayment
                && !exemptOrderIds.Contains(o.Id)
                && !(o.Type == OrderType.Reservation
                     && o.PrepareAt.HasValue
                     && o.PrepareAt.Value.ToUniversalTime().AddHours(-5).Date != todayCol))
            .CountAsync(cancellationToken);

        // Aggregate the same period once per transfer direction, restricted to this branch's bank IDs.
        var bankIds = allBanks.Select(bank => bank.Id).ToArray();
        var incomingTransfersByBank = new Dictionary<int, decimal>();
        var outgoingTransfersByBank = new Dictionary<int, decimal>();
        if (bankIds.Length > 0)
        {
            var periodTransfers = _context.BankTransfers
                .Where(bt => bt.CreatedAt > since && bt.CreatedAt <= now);

            incomingTransfersByBank = await periodTransfers
                .Where(bt => bt.ToBankId.HasValue && bankIds.Contains(bt.ToBankId.Value))
                .GroupBy(bt => bt.ToBankId!.Value)
                .Select(group => new { BankId = group.Key, Amount = group.Sum(bt => bt.Amount) })
                .ToDictionaryAsync(row => row.BankId, row => row.Amount, cancellationToken);

            outgoingTransfersByBank = await periodTransfers
                .Where(bt => bt.FromBankId.HasValue && bankIds.Contains(bt.FromBankId.Value))
                .GroupBy(bt => bt.FromBankId!.Value)
                .Select(group => new { BankId = group.Key, Amount = group.Sum(bt => bt.Amount) })
                .ToDictionaryAsync(row => row.BankId, row => row.Amount, cancellationToken);
        }

        var bankExpected = new List<BankExpectedBalanceDto>();
        foreach (var bank in allBanks)
        {
            decimal openingBalance = 0;
            if (lastClosure != null)
            {
                var prevRecon = lastClosure.BankReconciliations.FirstOrDefault(r => r.BankId == bank.Id);
                openingBalance = prevRecon?.ActualBalance ?? 0;
            }

            var bankPaymentsIn = await _context.BankPayments
                .Where(bp => bp.BankId == bank.Id
                    && !bp.SourceReservationDepositId.HasValue
                    && !bp.Order.Deposits.Any(d =>
                        !d.IsEffective
                        && d.BankId == bp.BankId
                        && !d.AppId.HasValue
                        && d.Amount == bp.Amount
                        && d.ReceivedAt <= bp.CreatedAt)
                    && bp.CreatedAt > since && bp.CreatedAt <= now)
                .SumAsync(bp => bp.Amount, cancellationToken);

            var expensePaymentsOut = await _context.ExpenseBankPayments
                .Where(ebp => ebp.BankId == bank.Id
                    && ebp.ExpenseHeader.BranchId == branchId
                    && ebp.CreatedAt > since && ebp.CreatedAt <= now)
                .SumAsync(ebp => ebp.Amount, cancellationToken);

            var incomingTransfers = incomingTransfersByBank.GetValueOrDefault(bank.Id);
            var outgoingTransfers = outgoingTransfersByBank.GetValueOrDefault(bank.Id);

            var bankDepositPaymentsIn = await _context.ReservationDeposits
                .Where(d => d.BankId == bank.Id
                    && d.ReceivedAt > since && d.ReceivedAt <= now)
                .SumAsync(d => d.Amount, cancellationToken);

            var deliverymanBankIn = await _context.DeliverymanAdvances
                .Where(a => a.BranchId == branchId
                    && a.BankId == bank.Id
                    && a.PaymentMethod == DeliverymanAdvancePaymentMethod.BankTransfer
                    && a.CreatedAt > since && a.CreatedAt <= now)
                .SumAsync(a => a.Amount, cancellationToken);

            var openingInformalLoanDeduction = lastClosure?.BankReconciliations
                .FirstOrDefault(reconciliation => reconciliation.BankId == bank.Id)
                ?.InformalLoanDeduction ?? 0m;
            var informalLoanDeduction = activeBankLoanBalances.GetValueOrDefault(bank.Id)
                + bankLoanExpenseConversions.GetValueOrDefault(bank.Id);
            var informalLoanAdjustment = informalLoanDeduction - openingInformalLoanDeduction;

            var expectedBalance = openingBalance + bankPaymentsIn + bankDepositPaymentsIn - expensePaymentsOut
                + incomingTransfers - outgoingTransfers + deliverymanBankIn - informalLoanAdjustment;

            if (bank.Type == BankType.CashVault)
            {
                var vaultAbonosBank = await _context.CashVaultMovements
                    .Where(m => m.BranchId == branchId && m.BankId == bank.Id
                        && m.CreatedAt > since && m.CreatedAt <= now
                        && m.Kind == CashVaultMovementKind.AbonoToVault)
                    .SumAsync(m => m.Amount, cancellationToken);
                var vaultDescargasBank = await _context.CashVaultMovements
                    .Where(m => m.BranchId == branchId && m.BankId == bank.Id
                        && m.CreatedAt > since && m.CreatedAt <= now
                        && m.Kind == CashVaultMovementKind.WithdrawFromVault)
                    .SumAsync(m => m.Amount, cancellationToken);
                expectedBalance += vaultAbonosBank - vaultDescargasBank;
            }

            bankExpected.Add(new BankExpectedBalanceDto
            {
                BankId = bank.Id,
                BankName = bank.Name,
                BankType = bank.Type,
                OpeningBalance = openingBalance,
                ExpectedBalance = expectedBalance,
                OpeningInformalLoanDeduction = openingInformalLoanDeduction,
                InformalLoanDeduction = informalLoanDeduction,
                InformalLoanAdjustment = informalLoanAdjustment
            });
        }

        var hiddenBankExpected = bankExpected
            .Where(b => b.BankType == BankType.CashVault || b.BankType == BankType.RealVault)
            .ToList();
        var visibleBankExpected = canSeeHiddenBanks
            ? bankExpected
            : bankExpected
                .Where(b => b.BankType != BankType.CashVault && b.BankType != BankType.RealVault)
                .ToList();
        var scopedOpeningGlobalTotal = canSeeHiddenBanks
            ? openingGlobalTotal
            : openingGlobalTotal - openingHiddenBanksActual;
        var scopedExpectedGlobalTotal = canSeeHiddenBanks
            ? expectedGlobalTotal
            : expectedGlobalTotal - hiddenBankExpected.Sum(b => b.ExpectedBalance);

        var (unsettledAppLines, unsettledAppsTotal) =
            await CashRegisterUnsettledAppsHelper.LoadUnsettledForBranchAsync(_context, branchId, cancellationToken);

        var inventoryValue = await _context.InventoryBalances
            .Where(balance => balance.BranchId == branchId && balance.QuantityOnHand > 0)
            .SumAsync(balance => balance.QuantityOnHand * balance.AverageUnitCost, cancellationToken);

        return new CashRegisterExpectedDto
        {
            OpeningCash = openingCash,
            OpeningGlobalTotal = scopedOpeningGlobalTotal,
            OpeningUnsettledAppsTotal = openingUnsettledAppsTotal,
            SalesInPeriodTotal = salesInPeriodTotal,
            ExpensesInPeriodTotal = expensesInPeriodTotal,
            ExpectedGlobalTotal = scopedExpectedGlobalTotal,
            ReservationDepositsAddedToGlobalTotal = reservationDepositsInPeriodTotal,
            BankPaymentsAddedToGlobalTotal = bankPaymentsInPeriodTotal,
            InformalLoansActiveTotal = informalLoansActiveTotal,
            InventoryValue = inventoryValue,
            UndeliveredOrdersCount = undeliveredOrdersCount,
            AsOf = now,
            LastClosureAt = lastClosure?.ClosedAt,
            Banks = visibleBankExpected,
            HiddenBanksForClosureCarry = hiddenBankExpected,
            UnsettledAppLines = unsettledAppLines,
            UnsettledAppsTotal = unsettledAppsTotal
        };
    }
}

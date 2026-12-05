using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Infrastructure.Integrations;

public sealed record BankReconciliationRunStatus(int BankId, DateOnly Date, bool Scanned,
    int Ready, int Pending, int Review, int Reading);

public sealed partial class BankReconciliationService
{
    private DbSet<BankReconciliationRun> Runs => db.Set<BankReconciliationRun>();

    public async Task<BankReconciliationRunStatus> RequestRunAsync(int bankId, DateOnly date, CancellationToken ct)
    {
        var branchId = await RunBranchAsync(bankId, date, ct);
        await using var transaction = await LockAsync(ct);
        var run = await Runs.SingleOrDefaultAsync(x =>
            x.BranchId == branchId && x.BankId == bankId && x.PaymentDate == date, ct);
        var isNew = run is null;
        if (run is null)
        {
            run = new BankReconciliationRun { TenantId = tenant.TenantId, BranchId = branchId, BankId = bankId, PaymentDate = date };
            Runs.Add(run);
        }
        if (isNew || (run.ScannedAt is not null && (await RunStatusAsync(run, ct)).Reading == 0))
        {
            run.AfterPaymentId = 0;
            run.LastPaymentId = await RunPayments(run).Where(p => !p.IsVerified).MaxAsync(p => (int?)p.Id, ct) ?? 0;
            run.ReviewPaymentIds = [];
            run.RequestedAt = clock.UtcNow;
            run.ScannedAt = run.LastPaymentId == 0 ? clock.UtcNow : null;
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return await RunStatusAsync(run, ct);
    }

    public async Task<BankReconciliationRunStatus?> GetRunAsync(int bankId, DateOnly date, CancellationToken ct)
    {
        var branchId = await RunBranchAsync(bankId, date, ct);
        var run = await Runs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.BranchId == branchId && x.BankId == bankId && x.PaymentDate == date, ct);
        return run is null ? null : await RunStatusAsync(run, ct);
    }

    private async Task<int> RunBranchAsync(int bankId, DateOnly date, CancellationToken ct)
    {
        var localToday = DateOnly.FromDateTime(ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(clock.UtcNow));
        if (date == default || date > localToday)
            throw new BusinessException("Selecciona hoy o una fecha anterior.");
        if (branch.EffectiveBranchId is not int branchId || branchId <= 0)
            throw new BusinessException("Selecciona una sucursal para procesar las transferencias.");
        branch.EnsureAccess(branchId);
        if (!(await AvailableBanksAsync(ct)).Contains(bankId))
            throw new BusinessException("La conciliación no está disponible para este banco y sucursal.");
        return branchId;
    }

    private IQueryable<BankPayment> RunPayments(BankReconciliationRun run)
    {
        var from = ColombiaTimeHelper.ConvertColombiaToUtc(run.PaymentDate.ToDateTime(TimeOnly.MinValue));
        var until = ColombiaTimeHelper.ConvertColombiaToUtc(run.PaymentDate.AddDays(1).ToDateTime(TimeOnly.MinValue));
        return db.BankPayments.AsNoTracking().Where(p => p.BankId == run.BankId &&
            p.Bank.BranchId == run.BranchId && p.Bank.Active && p.Bank.Type == BankType.Normal &&
            p.Order.BranchId == run.BranchId && p.CreatedAt >= from && p.CreatedAt < until &&
            !p.IsAppSettlement && p.SourceReservationDepositId == null &&
            p.Order.Type != OrderType.Reservation && p.Order.Status != OrderStatus.Cancelled);
    }

    private async Task<BankReconciliationRunStatus> RunStatusAsync(BankReconciliationRun run, CancellationToken ct)
    {
        var reviewIds = run.ReviewPaymentIds;
        var states = await (from payment in RunPayments(run)
            where payment.Id <= run.LastPaymentId && (!payment.IsVerified || payment.VerifiedAt >= run.RequestedAt)
            join receipt in Receipts.AsNoTracking() on payment.Id equals receipt.BankPaymentId into receipts
            from receipt in receipts.DefaultIfEmpty()
            select new
            {
                State = payment.IsVerified ? "verified" : receipt == null
                    ? (reviewIds.Contains(payment.Id) ? "review" : "missingReceipt") : receipt.Status
            }).GroupBy(x => x.State).Select(g => new { State = g.Key, Count = g.Count() }).ToListAsync(ct);
        var ready = states.Where(x => x.State is "verified" or "proposed").Sum(x => x.Count);
        var reading = states.Where(x => x.State == "pending").Sum(x => x.Count);
        var pending = reading + states.Where(x => x.State is "missingReceipt" or "waitingAlert" or "waitingForSync").Sum(x => x.Count);
        return new(run.BankId, run.PaymentDate, run.ScannedAt is not null, ready, pending,
            states.Sum(x => x.Count) - ready - pending, reading);
    }

    private async Task ScanPendingRunAsync(HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        if (!await Runs.AnyAsync(x => x.ScannedAt == null, ct)) return;
        const int limit = 12;
        await using var transaction = await LockAsync(ct);
        var run = await Runs.Where(x => x.ScannedAt == null)
            .OrderBy(x => x.RequestedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (run is null) return;

        var ids = await RunPayments(run).Where(p => !p.IsVerified && p.Id > run.AfterPaymentId &&
            p.Id <= run.LastPaymentId).OrderBy(p => p.Id).Select(p => p.Id).Take(limit).ToArrayAsync(ct);
        var reviewIds = run.ReviewPaymentIds.ToList();
        foreach (var paymentId in ids)
        {
            if (await DiscoverPaymentAsync(paymentId, changes, ct)) reviewIds.Add(paymentId);
        }
        if (ids.Length > 0)
        {
            run.AfterPaymentId = ids[^1];
            run.ReviewPaymentIds = reviewIds.ToArray();
            await Receipts.Where(x => ids.Contains(x.BankPaymentId) && !x.AutoBlocked && x.AlertId == null &&
                (x.ReadingJson != null || x.ReadingAttempts < 4) && x.NextCheckAt > clock.UtcNow)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextCheckAt, clock.UtcNow), ct);
        }
        if (ids.Length < limit || run.AfterPaymentId == run.LastPaymentId) run.ScannedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }
}

using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Shared.Models;

namespace SenorArroz.Infrastructure.Integrations;

public sealed record BankReconciliationRunStatus(int BankId, DateOnly Date, bool Scanned,
    int Ready, int Pending, int Review, int Reading, int Verified, IReadOnlyDictionary<string, int[]> PaymentIds,
    int[] ReopenedExactIds, bool Confirming);

public sealed record BankReconciliationRunConfirmation(int Confirmed, int Skipped, BankReconciliationRunStatus Run);
public sealed record UnassignedBankAlert(int Id, decimal Amount, string Time, string? Payer, string Format);

public sealed partial class BankReconciliationService
{
    private DbSet<BankReconciliationRun> Runs => db.Set<BankReconciliationRun>();

    public async Task<PagedResult<UnassignedBankAlert>> ListUnassignedAsync(int bankId, DateOnly date, int page, CancellationToken ct)
    {
        await RunBranchAsync(bankId, date, ct);
        const int pageSize = 25;
        var account = Settings!.Banks[bankId];
        var query = UnassignedAlerts().Where(x => x.Account == account.LastFour && x.OperationDate == date);
        var totalCount = await query.CountAsync(ct);
        var totalPages = (int)Math.Ceiling((double)totalCount / pageSize);
        page = Math.Clamp(page, 1, Math.Max(1, totalPages));
        var alerts = await query.OrderBy(x => x.Minute).ThenBy(x => x.Id).Skip((page - 1) * pageSize)
            .Take(pageSize).ToListAsync(ct);
        return new PagedResult<UnassignedBankAlert>
        {
            Page = page, PageSize = pageSize, TotalCount = totalCount, TotalPages = totalPages,
            Items = alerts.Select(x => new UnassignedBankAlert(x.Id, x.Amount, $"{x.Minute / 60:00}:{x.Minute % 60:00}", x.Payer, x.Format)).ToList()
        };
    }

    public async Task<BankReconciliationRunStatus> RequestRunAsync(int bankId, DateOnly date, CancellationToken ct,
        bool confirmMatches = false)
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
        if (isNew || (run.ConfirmRequestedById is null && run.ScannedAt is not null && (await RunStatusAsync(run, ct)).Reading == 0))
        {
            run.AfterPaymentId = 0;
            run.LastPaymentId = await RunPayments(run).Where(p => !p.IsVerified).MaxAsync(p => (int?)p.Id, ct) ?? 0;
            run.ReviewPaymentIds = [];
            run.RequestedAt = clock.UtcNow;
            run.ScannedAt = run.LastPaymentId == 0 ? clock.UtcNow : null;
        }
        if (confirmMatches && run.ConfirmRequestedById is null)
        {
            run.ConfirmRequestedById = user.Id;
            run.ReprocessExact = Roles.IsAdminOrSuperadmin(user.Role);
            run.RequestedAt = clock.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await RunStatusAsync(run, ct);
    }

    public async Task<BankReconciliationRunStatus> GetRunAsync(int bankId, DateOnly date, CancellationToken ct)
    {
        var branchId = await RunBranchAsync(bankId, date, ct);
        var run = await Runs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.BranchId == branchId && x.BankId == bankId && x.PaymentDate == date, ct);
        return await RunStatusAsync(run ?? new BankReconciliationRun
        {
            BranchId = branchId, BankId = bankId, PaymentDate = date, ScannedAt = clock.UtcNow
        }, ct);
    }

    public async Task<(BankReconciliationRunConfirmation Result, IReadOnlyCollection<BankReconciliationChange> Changes)>
        ConfirmRunAsync(int bankId, DateOnly date, int[] paymentIds, CancellationToken ct, bool exactReprocess = false)
    {
        var branchId = await RunBranchAsync(bankId, date, ct);
        if (exactReprocess && !Roles.IsAdminOrSuperadmin(user.Role))
            throw new UnauthorizedAccessException("Solo un administrador puede reprocesar pagos desverificados.");
        var run = await Runs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.BranchId == branchId && x.BankId == bankId && x.PaymentDate == date, ct);
        if (run?.ScannedAt is null) throw new BusinessException("Espera a que termine el lote de este banco y fecha.");

        var requested = paymentIds.Distinct().ToArray();
        var changes = new HashSet<BankReconciliationChange>();
        var confirmed = await ConfirmRunPaymentsAsync(run, requested, user.Id, exactReprocess, changes, ct, ensureAccess: true);
        return (new(confirmed, requested.Length - confirmed, await RunStatusAsync(run, ct)), changes);
    }

    private async Task<int> ConfirmRunPaymentsAsync(BankReconciliationRun run, int[] requested, int confirmedBy,
        bool exactReprocess, HashSet<BankReconciliationChange> changes, CancellationToken ct, bool ensureAccess)
    {
        if (requested.Length == 0) return 0;
        var candidates = await (from payment in RunPayments(run)
            join receipt in Receipts.AsNoTracking() on payment.Id equals receipt.BankPaymentId
            where requested.Contains(payment.Id) && payment.Id <= run.LastPaymentId && !payment.IsVerified &&
                receipt.Status == "proposed" && !receipt.AutoBlocked && receipt.AlertId == null &&
                (exactReprocess ? receipt.RequiresManualConfirmation && receipt.Rule == "amountMinute" :
                    ensureAccess || !receipt.RequiresManualConfirmation)
            orderby payment.Id
            select payment.Id).ToArrayAsync(ct);
        var confirmed = 0;
        foreach (var id in candidates)
        {
            await using var transaction = await LockAsync(ct);
            if (!ensureAccess && !await Runs.AnyAsync(x => x.Id == run.Id && x.RequestedAt == run.RequestedAt &&
                x.ConfirmRequestedById == confirmedBy, ct))
                break;
            await LockPaymentAsync(id, ct);
            if (!await RunPayments(run).AnyAsync(p => p.Id == id && p.Id <= run.LastPaymentId && !p.IsVerified, ct))
                continue;
            var payment = await PaymentAsync(id, ct);
            if (payment is null || payment.IsVerified || !Eligible(payment) || Account(payment) is not { } account)
                continue;
            var receipt = await Receipts.SingleOrDefaultAsync(x => x.BankPaymentId == id, ct);
            if (receipt is not { Status: "proposed", AutoBlocked: false, AlertId: null } ||
                (exactReprocess ? !receipt.RequiresManualConfirmation || receipt.Rule != "amountMinute" :
                    !ensureAccess && receipt.RequiresManualConfirmation) ||
                Reading(receipt) is not { } reading || !await WhatsAppEvidenceStillVisibleAsync(receipt.MessageId, ct) ||
                !await ReceiptStillAppliesAsync(payment, receipt, ct))
            {
                db.ChangeTracker.Clear();
                continue;
            }

            if (ensureAccess) EnsureAccess(payment);
            await EvaluateAsync(payment, receipt, reading, account, ct, confirmedBy, exactReprocess);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            if (payment.IsVerified) confirmed++;
            changes.Add(Change(payment));
            db.ChangeTracker.Clear();
        }
        return confirmed;
    }

    private async Task ConfirmPendingRunAsync(HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        var runs = await Runs.AsNoTracking().Where(x => x.ConfirmRequestedById != null && x.ScannedAt != null)
            .OrderBy(x => x.RequestedAt).ThenBy(x => x.Id).ToListAsync(ct);
        foreach (var run in runs)
        {
            if (run.ConfirmRequestedById is not int confirmedBy) continue;
            var status = await RunStatusAsync(run, ct);
            await ConfirmRunPaymentsAsync(run, status.PaymentIds["ready"], confirmedBy, false, changes, ct, ensureAccess: false);
            if (run.ReprocessExact)
                await ConfirmRunPaymentsAsync(run, status.ReopenedExactIds, confirmedBy, true, changes, ct, ensureAccess: false);
            if (status.Reading == 0)
            {
                await Runs.Where(x => x.Id == run.Id && x.RequestedAt == run.RequestedAt && x.ConfirmRequestedById == confirmedBy)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmRequestedById, (int?)null), ct);
            }
        }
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
            join receipt in Receipts.AsNoTracking() on payment.Id equals receipt.BankPaymentId into receipts
            from receipt in receipts.DefaultIfEmpty()
            select new
            {
                payment.Id,
                ReopenedExact = !payment.IsVerified && payment.Id <= run.LastPaymentId && receipt != null && receipt.Status == "proposed" &&
                    receipt.RequiresManualConfirmation && receipt.Rule == "amountMinute" && !receipt.AutoBlocked && receipt.AlertId == null,
                State = payment.IsVerified ? "verified" : receipt == null || receipt.MessageId == null && !receipt.AutoBlocked
                    ? (reviewIds.Contains(payment.Id) ? "review" : "missingReceipt") : receipt.Status
            }).ToListAsync(ct);
        int[] InGroup(string group) => states.Where(x => Group(x.State) == group)
            .Select(x => x.Id).Order().ToArray();
        var paymentIds = new Dictionary<string, int[]>
        {
            ["ready"] = InGroup("ready"), ["verified"] = InGroup("verified"),
            ["pending"] = InGroup("pending"), ["review"] = InGroup("review")
        };
        return new(run.BankId, run.PaymentDate, run.ScannedAt is not null, paymentIds["ready"].Length,
            paymentIds["pending"].Length, paymentIds["review"].Length,
            states.Count(x => x.Id <= run.LastPaymentId && x.State == "pending"),
            paymentIds["verified"].Length, paymentIds, states.Where(x => x.ReopenedExact).Select(x => x.Id).Order().ToArray(),
            run.ConfirmRequestedById is not null);
    }

    private static string Group(string state) => state switch
        {
            "verified" => "verified",
            "proposed" => "ready",
            "pending" or "missingReceipt" or "waitingAlert" or "waitingForSync" => "pending",
            _ => "review"
        };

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
            await Receipts.Where(x => ids.Contains(x.BankPaymentId) && x.MessageId != null && !x.AutoBlocked && x.AlertId == null &&
                (x.ReadingJson != null || x.ReadingAttempts < 4) && x.NextCheckAt > clock.UtcNow)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextCheckAt, clock.UtcNow), ct);
        }
        if (ids.Length < limit || run.AfterPaymentId == run.LastPaymentId) run.ScannedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }
}

using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.BankPayments;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Shared.Models;

namespace SenorArroz.Infrastructure.Integrations;

public sealed record BankReconciliationRunStatus(int BankId, DateOnly Date, bool Scanned,
    int Ready, int Pending, int Review, int Reading, int Verified, IReadOnlyDictionary<string, int[]> PaymentIds,
    int[] ReopenedExactIds, bool Confirming, DateTime? RequestedAt, int CompletedStages, bool WaitingForOutlook);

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
        bool confirmMatches = false, bool confirmAmountGroups = false)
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
        if (isNew || (run.ConfirmRequestedById is null && (confirmMatches || run.ScannedAt is not null)))
        {
            run.AfterPaymentId = 0;
            run.LastPaymentId = await RunPayments(run).Where(p => !p.IsVerified).MaxAsync(p => (int?)p.Id, ct) ?? 0;
            run.ReviewPaymentIds = [];
            run.CompletedStages = 0;
            run.RequestedAt = clock.UtcNow;
            run.ScannedAt = run.LastPaymentId == 0 ? clock.UtcNow : null;
        }
        if (confirmMatches && run.ConfirmRequestedById is null)
        {
            run.ConfirmRequestedById = user.Id;
            run.ReprocessExact = Roles.IsAdminOrSuperadmin(user.Role);
            run.ConfirmAmountGroups = confirmAmountGroups;
            run.CompletedStages = 0;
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
            if (status.Reading == 0)
            {
                await AdvanceRunAsync(run, 3, ct);
                if (run.ConfirmAmountGroups && !await OutlookCaughtUpAsync(ct)) continue;
                await RestoreReopenedAssignmentsAsync(run, confirmedBy, changes, ct);
            }
            await ConfirmRunPaymentsAsync(run, status.PaymentIds["ready"], confirmedBy, false, changes, ct, ensureAccess: false);
            if (run.ReprocessExact)
                await ConfirmRunPaymentsAsync(run, status.ReopenedExactIds, confirmedBy, true, changes, ct, ensureAccess: false);
            if (status.Reading > 0) continue;

            await AdvanceRunAsync(run, 4, ct);
            var amounts = run.ConfirmAmountGroups ? await FindAssignmentAmountsAsync(run, ct) : [];
            await AdvanceRunAsync(run, 5, ct);
            await FinishRunAsync(run, confirmedBy, amounts, changes, ct);
        }
    }

    private async Task RestoreReopenedAssignmentsAsync(BankReconciliationRun run, int confirmedBy,
        HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        var audit = db.Set<BankReconciliationAudit>().AsNoTracking();
        var pending = from payment in RunPayments(run)
            join receipt in Receipts.AsNoTracking() on payment.Id equals receipt.BankPaymentId
            where !payment.IsVerified && payment.Id <= run.LastPaymentId && receipt.RequiresManualConfirmation &&
                !receipt.AutoBlocked && receipt.AlertId == null
            select payment.Id;

        foreach (var paymentId in await pending.OrderBy(id => id).ToArrayAsync(ct))
        {
            await using var transaction = await LockAsync(ct);
            if (!await ActiveRun(run).AnyAsync(ct)) break;
            await LockPaymentAsync(paymentId, ct);
            if (!await pending.ContainsAsync(paymentId, ct)) continue;

            var reopened = await audit.Where(x => x.BankPaymentId == paymentId &&
                    ((x.Action == "paymentReopened" && x.AlertId != null) ||
                        x.Action == "paymentChanged" || x.Action == "paymentDeleted" || x.Action == "receiptLinked"))
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            if (reopened is not { Action: "paymentReopened", AlertId: int alertId }) continue;
            if (await audit.AnyAsync(x => x.AlertId == alertId && x.Id > reopened.Id &&
                (x.Action == "paymentReopened" || x.Action == "paymentChanged" || x.Action == "paymentDeleted"), ct)) continue;

            var payment = await PaymentAsync(paymentId, ct);
            var receipt = await Receipts.SingleAsync(x => x.BankPaymentId == paymentId, ct);
            if (payment is null || !Eligible(payment) || Account(payment) is not { } account ||
                receipt.MessageId != reopened.MessageId ||
                (receipt.MessageId != null && (!await WhatsAppEvidenceStillVisibleAsync(receipt.MessageId, ct) ||
                    !await ReceiptStillAppliesAsync(payment, receipt, ct))))
            {
                db.ChangeTracker.Clear();
                continue;
            }

            var previous = await audit.Where(x => x.BankPaymentId == paymentId && x.Id < reopened.Id &&
                    (x.Action == "manual" || x.Action == "manualAmountGroup" || x.Action == "reopenedPriorAssignment" ||
                        x.Action == "paymentReopened" || x.Action == "paymentChanged" || x.Action == "paymentDeleted" ||
                        x.Action == "batchConfirmed" || x.Action == "reopenedExactReprocessed" ||
                        x.Action == "amountMinute" || x.Action == "reference" || x.Action == "amountOneMinute"))
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            var reading = Reading(receipt);
            if (previous?.AlertId == alertId && previous.Action is "manual" or "manualAmountGroup" or "reopenedPriorAssignment")
            {
                if (await ManualCandidates(payment, reading, account).AnyAsync(x => x.Id == alertId, ct))
                    VerifyManually(payment, receipt, alertId, confirmedBy, "reopenedPriorAssignment");
            }
            else if (receipt is { Status: "proposed", Rule: "amountMinute" } && reading is { Status: "completed" })
            {
                await EvaluateAsync(payment, receipt, reading, account, ct, confirmedBy, exactReprocess: true,
                    requiredAlertId: alertId);
            }

            if (payment.IsVerified)
            {
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                changes.Add(Change(payment));
            }
            db.ChangeTracker.Clear();
        }
    }

    private IQueryable<BankReconciliationRun> ActiveRun(BankReconciliationRun run) =>
        Runs.Where(x => x.Id == run.Id && x.RequestedAt == run.RequestedAt && x.ConfirmRequestedById == run.ConfirmRequestedById);

    private Task<int> AdvanceRunAsync(BankReconciliationRun run, short completedStages, CancellationToken ct) =>
        ActiveRun(run).Where(x => x.CompletedStages < completedStages)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.CompletedStages, completedStages), ct);

    private Task<bool> OutlookCaughtUpAsync(CancellationToken ct) =>
        db.Set<BankReconciliationMailbox>().AnyAsync(x => x.IsCaughtUp, ct);

    private async Task FinishRunAsync(BankReconciliationRun run, int confirmedBy, decimal[] amounts,
        HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        await using var transaction = await LockAsync(ct);
        var current = await ActiveRun(run).SingleOrDefaultAsync(ct);
        if (current is null) return;
        if (current.ConfirmAmountGroups)
        {
            if (!await OutlookCaughtUpAsync(ct))
            {
                db.ChangeTracker.Clear();
                return;
            }
            if (amounts.Length > 0) await AssignAmountGroupsAsync(current, confirmedBy, amounts, changes, ct);
        }
        current.CompletedStages = 6;
        current.ConfirmRequestedById = null;
        current.ConfirmAmountGroups = false;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private async Task<decimal[]> FindAssignmentAmountsAsync(BankReconciliationRun run, CancellationToken ct)
    {
        if (!Settings!.Banks.TryGetValue(run.BankId, out var account) ||
            Settings.Banks.Any(x => x.Key != run.BankId && x.Value.LastFour == account.LastFour)) return [];

        var availableAmounts = UnassignedAlerts().Where(a => a.Account == account.LastFour &&
            a.OperationDate == run.PaymentDate).Select(a => a.Amount);
        return await RunPayments(run).Where(p => !p.IsVerified && p.Id <= run.LastPaymentId &&
            availableAmounts.Contains(p.Amount)).Select(p => p.Amount).Distinct().ToArrayAsync(ct);
    }

    private async Task AssignAmountGroupsAsync(BankReconciliationRun run, int confirmedBy, decimal[] amounts,
        HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        var account = Settings!.Banks[run.BankId];
        var assignable = AssignableAlerts();
        var alerts = await UnassignedAlerts().Where(a => a.Account == account.LastFour && a.OperationDate == run.PaymentDate &&
                amounts.Contains(a.Amount))
            .OrderBy(a => a.Minute).ThenBy(a => a.Id)
            .Select(a => new { Alert = a, Assignable = assignable.Any(candidate => candidate.Id == a.Id) }).ToListAsync(ct);
        if (alerts.Count == 0) return;

        var dayPayments = ScopedBankPayments(run).Where(p => amounts.Contains(p.Amount));
        var ids = await dayPayments.Select(p => p.Id).OrderBy(id => id).ToArrayAsync(ct);
        foreach (var id in ids) await LockPaymentAsync(id, ct);

        var payments = await (from payment in dayPayments.Include(x => x.Bank).Include(x => x.Order).Include(x => x.SourceReservationDeposit)
            join receipt in Receipts on payment.Id equals receipt.BankPaymentId into receipts
            from receipt in receipts.DefaultIfEmpty()
            where !payment.IsVerified || receipt == null || receipt.AlertId == null
            orderby payment.Id
            select new
            {
                Payment = payment,
                Receipt = receipt,
                FullOrder = payment.Amount == payment.Order.Total && !payment.Order.PaidInStoreCash &&
                    !payment.Order.BankPayments.Any(p => p.Id != payment.Id) &&
                    !payment.Order.AppPayments.Any(p => !p.IsReversed) && !payment.Order.Deposits.Any()
            }).AsTracking().ToListAsync(ct);

        var bankGroups = alerts.ToLookup(x => x.Alert.Amount);
        foreach (var paymentGroup in payments.GroupBy(x => x.Payment.Amount))
        {
            var bankGroup = bankGroups[paymentGroup.Key].ToArray();
            if (bankGroup.Length == 0 ||
                bankGroup.Where(x => x.Alert.Reference != null).GroupBy(x => x.Alert.Reference).Any(x => x.Count() > 1))
                continue;

            var assigned = new HashSet<int>();
            if (paymentGroup.Any(x => x.Receipt?.Status == "unreadable"))
            {
                var candidates = (from entry in paymentGroup
                    let reading = Reading(entry.Receipt)
                    where entry.Receipt?.MessageId != null && reading != null
                    from deposit in bankGroup
                    where MatchesAmountGroupEvidence(reading!, entry.Payment.Amount, deposit.Alert, account)
                    select new { Entry = entry, Deposit = deposit, Reading = reading! }).ToArray();
                var byPayment = candidates.ToLookup(x => x.Entry.Payment.Id);
                var byAlert = candidates.ToLookup(x => x.Deposit.Alert.Id);
                var hasUnknownCompetitor = byPayment.Count < paymentGroup.Count();
                foreach (var candidate in candidates)
                {
                    var (payment, receipt) = (candidate.Entry.Payment, candidate.Entry.Receipt);
                    var alert = candidate.Deposit.Alert;
                    if (receipt is not { Status: "unreadable", AutoBlocked: false, RequiresManualConfirmation: false, AlertId: null } ||
                        candidate.Reading.Status != "unreadable" ||
                        payment.IsVerified || payment.Id > run.LastPaymentId || !Eligible(payment) ||
                        !candidate.Deposit.Assignable || !EnabledAutomaticFormat(account, alert) ||
                        byPayment[payment.Id].Count() != 1 || byAlert[alert.Id].Count() != 1 ||
                        (hasUnknownCompetitor && candidate.Reading.Minute != alert.Minute) ||
                        !await WhatsAppEvidenceStillVisibleAsync(receipt.MessageId, ct) ||
                        !await ReceiptStillAppliesAsync(payment, receipt, ct) ||
                        await HasConflictingReferenceAsync(payment, candidate.Reading, account, ct))
                        continue;

                    VerifyManually(payment, receipt, alert.Id, confirmedBy, "manualAmountGroup");
                    assigned.Add(alert.Id);
                    changes.Add(Change(payment));
                }
            }

            var remaining = paymentGroup.Where(x => x.Receipt?.AlertId is not int id || !assigned.Contains(id)).ToArray();
            var available = bankGroup.Where(x => !assigned.Contains(x.Alert.Id)).ToArray();
            var deposits = available.Select(x => x.Alert).ToArray();
            if (remaining.Any(x => ChangedPayment(x.Receipt)))
            {
                if (remaining is not [var edited] || deposits.Length != 1 ||
                    await HasCurrentAssignmentAsync(edited.Payment, edited.Receipt, account, ct)) continue;
            }
            var acceptsPartialPayment = remaining is [var single] && deposits.Length == 1 &&
                !run.ReviewPaymentIds.Contains(single.Payment.Id) &&
                single.Receipt is null or { MessageId: null, ReadingJson: null, RequiresManualConfirmation: false };
            var includesReservation = remaining.Any(x => x.Payment.Order.Type == OrderType.Reservation ||
                x.Payment.Order.ReservedFor != null || x.Payment.SourceReservationDepositId != null);
            if (remaining.Length != deposits.Length || (includesReservation && remaining.Length != 1) ||
                available.Any(x => !x.Assignable) ||
                remaining.Any(x => (!x.FullOrder && !acceptsPartialPayment) || x.Payment.IsVerified ||
                    x.Payment.Id > run.LastPaymentId ||
                    !Eligible(x.Payment) || !SupportsAmountGroup(x.Receipt, deposits, account, run.PaymentDate, run.ReprocessExact)))
                continue;

            var evidenceStillApplies = true;
            foreach (var entry in remaining.Where(x => x.Receipt?.MessageId != null))
            {
                if (await WhatsAppEvidenceStillVisibleAsync(entry.Receipt!.MessageId, ct) &&
                    await ReceiptStillAppliesAsync(entry.Payment, entry.Receipt, ct)) continue;
                evidenceStillApplies = false;
                break;
            }
            if (!evidenceStillApplies) continue;

            foreach (var (entry, deposit) in remaining.Zip(deposits))
            {
                VerifyManually(entry.Payment, entry.Receipt, deposit.Id, confirmedBy, "manualAmountGroup");
                changes.Add(Change(entry.Payment));
            }
        }
    }

    private static bool MatchesAmountGroupEvidence(ReceiptReading reading, decimal amount, BankTransferAlert alert,
        ReconciliationAccount account)
    {
        var stage = BankReconciliationRules.Stage(reading, amount, account.LastFour, AsReading(alert),
            account.DestinationKey, account.QrMerchantCode, allowUnreadableDirect: true);
        if (stage is null || (reading.SourceAccountHash != null && alert.SourceAccountHash != null &&
            reading.SourceAccountHash != alert.SourceAccountHash)) return false;
        return reading.Status == "completed" ||
            (reading.Minute is short minute && (minute == alert.Minute || (Math.Abs(minute - alert.Minute) == 1 &&
                account.StagedMatchingEnabled && account.MaxAutomaticStage >= TransferMatchStage.OneMinute)));
    }

    private static bool SupportsAmountGroup(BankPaymentReceipt? receipt, BankTransferAlert[] alerts,
        ReconciliationAccount account, DateOnly date, bool canReconfirm)
    {
        if (receipt is null) return true;
        var changed = ChangedPayment(receipt);
        if (!changed && (receipt.AutoBlocked || (receipt.RequiresManualConfirmation && !canReconfirm) || receipt.AlertId != null))
            return false;
        if (receipt.MessageId is null) return true;
        if ((!changed && receipt.Status is not ("proposed" or "review" or "waitingAlert")) ||
            Reading(receipt) is not { Status: "completed" } reading ||
            reading.OperationDate != date || reading.Amount != alerts[0].Amount) return false;

        var reference = BankReconciliationRules.NormalizeReference(reading.Reference);
        return alerts.All(alert =>
            BankReconciliationRules.DestinationMatches(reading, account.LastFour, AsReading(alert),
                account.DestinationKey, account.QrMerchantCode) &&
            (BankReconciliationRules.NormalizeReference(alert.Reference) is not { } bankReference || bankReference == reference) &&
            (reading.SourceAccountHash is null || alert.SourceAccountHash is null || reading.SourceAccountHash == alert.SourceAccountHash));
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

    private IQueryable<BankPayment> ScopedBankPayments(BankReconciliationRun run)
    {
        var from = ColombiaTimeHelper.ConvertColombiaToUtc(run.PaymentDate.ToDateTime(TimeOnly.MinValue));
        var until = ColombiaTimeHelper.ConvertColombiaToUtc(run.PaymentDate.AddDays(1).ToDateTime(TimeOnly.MinValue)).AddTicks(-1);
        return db.BankPayments.AsNoTracking().Where(p => p.BankId == run.BankId &&
            p.Bank.BranchId == run.BranchId && p.Bank.Active && p.Bank.Type == BankType.Normal &&
            p.Order.BranchId == run.BranchId).WithTransferRegistrationDate(from, until);
    }

    private IQueryable<BankPayment> RunPayments(BankReconciliationRun run) => ScopedBankPayments(run)
        .Where(EligiblePayment);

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
        var confirming = run.ConfirmRequestedById is not null;
        var completedStages = run.ScannedAt is null ? 1 : confirming ? Math.Max(2, (int)run.CompletedStages) : 6;
        var waitingForOutlook = confirming && run.ConfirmAmountGroups && completedStages >= 3 && !await OutlookCaughtUpAsync(ct);
        return new(run.BankId, run.PaymentDate, run.ScannedAt is not null, paymentIds["ready"].Length,
            paymentIds["pending"].Length, paymentIds["review"].Length,
            states.Count(x => x.Id <= run.LastPaymentId && x.State == "pending"),
            paymentIds["verified"].Length, paymentIds, states.Where(x => x.ReopenedExact).Select(x => x.Id).Order().ToArray(),
            confirming, run.Id == 0 ? null : run.RequestedAt, completedStages, waitingForOutlook);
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

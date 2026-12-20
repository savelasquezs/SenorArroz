using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.BankPayments;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.Infrastructure.Integrations;

public sealed class BankReconciliationOptions
{
    public string Model { get; init; } = "";
    public string PublicBaseUrl { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
    public DateTimeOffset? ClientSecretExpiresAtUtc { get; init; }
    public Dictionary<int, BankReconciliationTenantOptions> Tenants { get; init; } = [];
}

public sealed class BankReconciliationTenantOptions
{
    public bool Enabled { get; init; }
    public bool? OutlookSyncEnabled { get; init; }
    public bool CanSyncOutlook => OutlookSyncEnabled ?? Enabled;
    public string FolderId { get; init; } = "";
    public string ClientState { get; init; } = "";
    public string MailboxAddress { get; init; } = "";
    public DateTime? SyncFromUtc { get; init; }
    public int? CourierLineId { get; init; }
    public Dictionary<int, ReconciliationAccount> Banks { get; init; } = [];
}

public sealed class ReconciliationAccount
{
    public string LastFour { get; init; } = "";
    public string? DestinationKey { get; init; }
    public string? QrMerchantCode { get; init; }
    public string[] AutomaticFormats { get; init; } = [];
    public bool StagedMatchingEnabled { get; init; }
    public TransferMatchStage MaxAutomaticStage { get; init; } = TransferMatchStage.ExactMinute;
}

public sealed record ReconciliationCandidate(int Id, decimal Amount, string Date, string Time,
    string? Reference, bool ExactMinute, bool ExactReference, bool NameMatch, bool Available, string? Payer);

public sealed record BankReconciliationDetail(bool Enabled, string Status, string? Rule,
    int? ConversationId, int? MessageId, bool IsVerified, DateTime? VerifiedAt,
    ReceiptReading? Receipt, IReadOnlyList<ReconciliationCandidate> Candidates,
    int? CourierConversationId = null, string? ReceiptSource = null, bool RequiresManualConfirmation = false);

public sealed record BankReconciliationChange(int TenantId, int BranchId, int OrderId);

public sealed partial class BankReconciliationService(ApplicationDbContext db, ICurrentTenant tenant, ICurrentUser user,
    IBranchContext branch, IOptions<BankReconciliationOptions> options, IOptions<FirebaseStorageOptions> firebaseOptions,
    IFirebaseGcsStorage storage, OpenAiProvider openAi, IAiApiKeyProvider aiKeys, IClock clock)
{
    private DbSet<BankPaymentReceipt> Receipts => db.Set<BankPaymentReceipt>();
    private DbSet<BankTransferAlert> Alerts => db.Set<BankTransferAlert>();
    private IQueryable<BankTransferAlert> UnassignedAlerts() => Alerts.AsNoTracking()
        .Where(alert => !Receipts.Any(receipt => receipt.AlertId == alert.Id));
    private BankReconciliationTenantOptions? Settings => options.Value.Tenants.GetValueOrDefault(tenant.TenantId);
    private bool Enabled => Settings?.Enabled == true;

    public async Task<int[]> AvailableBanksAsync(CancellationToken ct)
    {
        if (!Enabled) return [];
        var ids = Settings!.Banks.Where(x => x.Value.LastFour is { Length: 4 } digits && digits.All(char.IsAsciiDigit))
            .Select(x => x.Key).ToArray();
        return await db.Banks.AsNoTracking().Where(x => x.BranchId == branch.EffectiveBranchId && x.Active &&
                x.Type == BankType.Normal && ids.Contains(x.Id))
            .Select(x => x.Id).ToArrayAsync(ct);
    }

    public async Task<BankReconciliationDetail?> DetailAsync(int paymentId, CancellationToken ct)
    {
        var payment = await PaymentAsync(paymentId, ct, track: false);
        if (payment is null) return null;
        EnsureAccess(payment);
        var account = Account(payment);
        if (account is null)
            return new(false, "unavailable", null, null, null, payment.IsVerified, payment.VerifiedAt, null, []);

        var receipt = await Receipts.AsNoTracking().SingleOrDefaultAsync(x => x.BankPaymentId == paymentId, ct);
        var reading = Reading(receipt);
        var canFindReceipt = receipt?.MessageId is null && receipt?.AutoBlocked != true;
        var courier = !payment.IsVerified && Eligible(payment)
            ? await FindCourierEvidenceAsync(payment, ct, searchWithoutCaption: canFindReceipt) : null;
        var status = !payment.IsVerified && canFindReceipt ? "missingReceipt" : receipt?.Status ?? "manual";
        if (!payment.IsVerified && receipt?.AutoBlocked != true && reading?.Amount is decimal amount &&
            amount != payment.Amount)
            status = "amountMismatch";
        if (canFindReceipt && courier?.NeedsReview == true) status = "courierReview";
        if (canFindReceipt && courier?.Message is { } photo)
        {
            var hash = NormalizeHash(photo.MediaSha256);
            var customer = await SingleImageAsync(payment, ct);
            if (await Receipts.AnyAsync(x => x.MessageId == photo.Id || hash != null && x.ImageHash == hash, ct))
                status = "duplicateReceipt";
            else if (customer is not null && (hash is null || hash != NormalizeHash(customer.MediaSha256)))
                status = "courierReview";
        }
        var candidates = payment.IsVerified || !Eligible(payment) || await HasCurrentAssignmentAsync(payment, receipt, account, ct)
            ? [] : await CandidatesAsync(payment, receipt?.AutoBlocked == true ? null : reading, account, ct);
        return new(true, status, receipt?.Rule,
            receipt?.ConversationId ?? payment.Order.WhatsAppConversationId, receipt?.MessageId,
            payment.IsVerified, payment.VerifiedAt, reading is null ? null : reading with { SourceAccountHash = null }, candidates,
            receipt?.ReceiptDeliverymanId is not null ? receipt.ConversationId : courier?.ConversationId,
            receipt?.MessageId is null ? null : receipt.ReceiptDeliverymanId is null ? "customer" : "courier",
            !payment.IsVerified && receipt?.RequiresManualConfirmation == true);
    }

    public async Task<BankReconciliationChange?> LinkAsync(int paymentId, int messageId, CancellationToken ct)
    {
        await using var transaction = await LockAsync(ct);
        await LockPaymentAsync(paymentId, ct);
        var payment = await PaymentAsync(paymentId, ct);
        if (payment is null) return null;
        EnsureAccess(payment);
        if (Account(payment) is null || !Eligible(payment) || payment.IsVerified)
            throw new BusinessException("Este pago no admite un comprobante nuevo.");

        var message = await db.WhatsAppMessages.AsNoTracking().Include(x => x.Conversation)
            .SingleOrDefaultAsync(x => x.Id == messageId && x.Type == WhatsAppMessageType.Image &&
                x.Direction == WhatsAppMessageDirection.Inbound && x.HiddenAt == null && x.MediaUrl != null, ct);
        if (message is null)
            throw new BusinessException("El comprobante debe pertenecer a una conversación relacionada y accesible.");
        var courierChats = await CourierChatsAsync(payment.Order, ct);
        var asCourier = await courierChats.AnyAsync(c => c.Id == message.ConversationId, ct);
        if (!asCourier && !CanLink(payment.Order, message.Conversation))
            throw new BusinessException("El comprobante debe pertenecer a una conversación relacionada y accesible.");
        if (asCourier && (!await IsCourierAsync(payment.Order, message, ct) ||
            CourierOrderNumber(message.TextBody) is { } token && !MatchesOrderNumber(payment.Order.Id, token)))
            throw new BusinessException("El comprobante del domiciliario no pertenece a este pedido o turno.");

        var receipt = await Receipts.SingleOrDefaultAsync(x => x.BankPaymentId == paymentId, ct);
        if (receipt?.MessageId == messageId && !receipt.IsInferred &&
            (receipt.ReadingJson is not null || receipt.ReadingAttempts < 4))
            return Change(payment);
        if (receipt?.AlertId != null || receipt?.AutoBlocked == true)
            throw new BusinessException("Este pago tiene una decisión previa que requiere revisión administrativa.");

        var hash = NormalizeHash(message.MediaSha256);
        if (await Receipts.AnyAsync(x => x.BankPaymentId != paymentId &&
                (x.MessageId == messageId || (hash != null && x.ImageHash == hash)), ct))
            throw new BusinessException("La imagen ya está asociada a otro pago.");

        if (receipt is null)
        {
            receipt = new BankPaymentReceipt { BankPaymentId = paymentId, TenantId = tenant.TenantId };
            Receipts.Add(receipt);
        }
        else if (receipt.MessageId is not null)
        {
            Audit(receipt, "receiptReplaced", user.Id);
        }

        var sameMessage = receipt.MessageId == messageId;
        receipt.MessageId = messageId;
        receipt.ConversationId = message.ConversationId;
        receipt.IsInferred = false;
        receipt.ReceiptDeliverymanId = asCourier ? payment.Order.DeliveryManId : null;
        receipt.ImageHash = sameMessage ? hash ?? receipt.ImageHash : hash;
        if (!sameMessage) receipt.ReadingJson = null;
        receipt.ReadingAttempts = 0;
        receipt.Status = "pending";
        receipt.Rule = null;
        receipt.NextCheckAt = clock.UtcNow;
        Audit(receipt, "receiptLinked", user.Id);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Change(payment);
    }

    public async Task<BankReconciliationChange?> ConfirmAsync(int paymentId, int alertId, CancellationToken ct)
    {
        await using var transaction = await LockAsync(ct);
        await LockPaymentAsync(paymentId, ct);
        var payment = await PaymentAsync(paymentId, ct);
        if (payment is null) return null;
        EnsureAccess(payment);
        var account = Account(payment);
        var receipt = await Receipts.SingleOrDefaultAsync(x => x.BankPaymentId == paymentId, ct);
        if (account is null || !Eligible(payment))
            throw new BusinessException("El pago no tiene evidencia bancaria lista para confirmar.");
        if (payment.IsVerified && receipt?.AlertId == alertId) return Change(payment);
        if (payment.IsVerified || await HasCurrentAssignmentAsync(payment, receipt, account, ct))
            throw new BusinessException("Este pago ya tiene una decisión registrada.");
        if (receipt?.ReceiptDeliverymanId is not null && !await ReceiptStillAppliesAsync(payment, receipt, ct))
            throw new BusinessException("Vuelve a revisar el vínculo con el comprobante del domiciliario.");
        // A changed payment must use its current data, not the invalidated receipt's date.
        var reading = receipt?.AutoBlocked == true ? null : Reading(receipt);
        if (!await ManualCandidates(payment, reading, account).AnyAsync(x => x.Id == alertId, ct))
            throw new BusinessException("El abono ya no está disponible para este pago.");

        VerifyManually(payment, receipt, alertId, user.Id);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Change(payment);
    }

    public async Task<IReadOnlyList<BankReconciliationChange>> ProcessAsync(CancellationToken ct,
        int afterPaymentId = 0, Action<int>? updateScanCursor = null)
    {
        if (!Enabled) return [];
        var changes = new HashSet<BankReconciliationChange>();
        await ScanPendingRunAsync(changes, ct);
        var next = await DiscoverAsync(afterPaymentId, changes, ct);
        updateScanCursor?.Invoke(next);
        var due = await Receipts.AsNoTracking().Where(x => x.MessageId != null && x.NextCheckAt <= clock.UtcNow)
            .OrderBy(x => x.NextCheckAt).ThenBy(x => x.Id).Select(x => x.Id).Take(12).ToListAsync(ct);
        foreach (var id in due)
        {
            var change = await ProcessOneAsync(id, ct);
            if (change is not null) changes.Add(change);
            db.ChangeTracker.Clear();
        }
        await ConfirmPendingRunAsync(changes, ct);
        return changes.ToArray();
    }

    private async Task<int> DiscoverAsync(int afterPaymentId, HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        const int limit = 32;
        var courierEnabled = Settings!.CourierLineId is not null;
        var customerSince = ColombiaTimeHelper.ConvertColombiaToUtc(
            ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(clock.UtcNow).AddDays(-1));
        var courierSince = clock.UtcNow.AddHours(-48);
        var mentioned = await RecentlyMentionedOrdersAsync(courierSince, ct);
        var configuredBanks = Settings!.Banks.Keys.ToArray();
        var proposals = await db.BankPayments.AsNoTracking().Where(payment => payment.Id > afterPaymentId &&
                configuredBanks.Contains(payment.BankId) && !payment.IsVerified && !payment.IsAppSettlement &&
                payment.SourceReservationDepositId == null && payment.Order.Status != OrderStatus.Cancelled &&
                payment.Order.Type != OrderType.Reservation &&
                ((payment.Order.WhatsAppConversationId != null &&
                    (payment.Order.CreatedAt >= customerSince || payment.CreatedAt >= customerSince)) ||
                    (courierEnabled && payment.Order.DeliveryManId != null &&
                        payment.Order.Type == OrderType.Delivery && payment.Order.Status == OrderStatus.Delivered &&
                        (payment.CreatedAt >= courierSince || mentioned.Contains(payment.OrderId)))) &&
                !Receipts.Any(receipt => receipt.BankPaymentId == payment.Id &&
                    (receipt.MessageId != null || receipt.AlertId != null || receipt.AutoBlocked)))
            .OrderBy(x => x.Id).Select(x => x.Id).Take(limit).ToListAsync(ct);
        if (proposals.Count == 0) return 0;

        await using var transaction = await LockAsync(ct);
        foreach (var id in proposals)
            await DiscoverPaymentAsync(id, changes, ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return proposals.Count == limit ? proposals[^1] : 0;
    }

    private async Task<bool> DiscoverPaymentAsync(int id, HashSet<BankReconciliationChange> changes, CancellationToken ct)
    {
        await LockPaymentAsync(id, ct);
        var payment = await PaymentAsync(id, ct);
        if (payment is null || payment.IsVerified || !Eligible(payment) || Account(payment) is null ||
            payment.Order.Type == OrderType.Reservation || payment.SourceReservationDepositId != null) return false;
        var receipt = await Receipts.SingleOrDefaultAsync(x => x.BankPaymentId == id, ct);
        if (receipt is { MessageId: not null } or { AlertId: not null } or { AutoBlocked: true }) return false;

        var (message, courier, review) = await DiscoverEvidenceAsync(payment, ct);
        if (message is null) return review;
        var hash = NormalizeHash(message.MediaSha256);
        if (await Receipts.AnyAsync(x => x.MessageId == message.Id || hash != null && x.ImageHash == hash, ct))
            return true;

        if (receipt is null)
        {
            receipt = new BankPaymentReceipt { BankPaymentId = id, TenantId = tenant.TenantId };
            Receipts.Add(receipt);
        }
        receipt.MessageId = message.Id;
        receipt.ConversationId = message.ConversationId;
        receipt.ImageHash = hash;
        receipt.IsInferred = true;
        receipt.ReceiptDeliverymanId = courier ? payment.Order.DeliveryManId : null;
        receipt.Status = "pending";
        receipt.NextCheckAt = clock.UtcNow;
        Audit(receipt, "receiptDiscovered");
        await db.SaveChangesAsync(ct);
        changes.Add(Change(payment));
        return false;
    }

    private async Task<(WhatsAppMessage? Message, bool Courier, bool Review)> DiscoverEvidenceAsync(BankPayment payment, CancellationToken ct)
    {
        var customer = await SingleImageAsync(payment, ct);
        var courier = await FindCourierEvidenceAsync(payment, ct, searchWithoutCaption: customer is null);
        if (courier.NeedsReview) return (null, false, true);
        if (customer is null) return (courier.Message, courier.Message is not null, false);
        if (courier.Message is null) return (customer, false, false);
        var hash = NormalizeHash(customer.MediaSha256);
        return hash is not null && hash == NormalizeHash(courier.Message.MediaSha256)
            ? (customer, false, false) : (null, false, true);
    }

    private async Task<WhatsAppMessage?> SingleImageAsync(BankPayment payment, CancellationToken ct)
    {
        if (payment.Order.WhatsAppConversationId is not int conversationId) return null;
        if (await db.BankPayments.AnyAsync(other => other.Id != payment.Id && other.OrderId == payment.OrderId &&
            !other.IsAppSettlement, ct))
            return null;
        var day = ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(payment.Order.CreatedAt);
        var start = ColombiaTimeHelper.ConvertColombiaToUtc(day);
        var nextDay = ColombiaTimeHelper.ConvertColombiaToUtc(day.AddDays(1));
        var followingDay = ColombiaTimeHelper.ConvertColombiaToUtc(day.AddDays(2));
        var competingOrders = db.Orders.AsNoTracking().Where(o => o.Id != payment.OrderId &&
            o.WhatsAppConversationId == conversationId && o.Status != OrderStatus.Cancelled &&
            o.Type != OrderType.Reservation && o.CreatedAt >= start);
        var competingReservationPayments = db.BankPayments.AsNoTracking().Where(p => p.OrderId != payment.OrderId &&
            p.Order.WhatsAppConversationId == conversationId && p.Order.Status != OrderStatus.Cancelled &&
            !p.IsAppSettlement && (p.Order.Type == OrderType.Reservation || p.SourceReservationDepositId != null));
        Task<bool> HasCompetitorAsync(DateTime before) => competingOrders.Where(o => o.CreatedAt < before)
            .Select(o => o.Id)
            .Union(competingReservationPayments.WithTransferRegistrationDate(start, before.AddTicks(-1)).Select(p => p.OrderId))
            .AnyAsync(ct);
        if (await HasCompetitorAsync(nextDay)) return null;

        var images = db.WhatsAppMessages.AsNoTracking().Where(x => x.ConversationId == conversationId &&
            x.HiddenAt == null &&
            x.Direction == WhatsAppMessageDirection.Inbound && x.Type == WhatsAppMessageType.Image && x.MediaUrl != null &&
            !x.Conversation.IsSupplier && (x.Conversation.OperationalBranchId ?? x.Conversation.BranchId) == payment.Order.BranchId);
        var candidates = await images.Where(x => x.Timestamp >= start && x.Timestamp < nextDay)
            .OrderBy(x => x.Id).Take(2).ToListAsync(ct);
        if (candidates.Count == 0 && !await HasCompetitorAsync(followingDay))
        {
            candidates = await images.Where(x => x.Timestamp >= nextDay && x.Timestamp < followingDay)
                .OrderBy(x => x.Id).Take(2).ToListAsync(ct);
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private async Task<BankReconciliationChange?> ProcessOneAsync(int id, CancellationToken ct)
    {
        var snapshot = await Receipts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (snapshot is not { MessageId: not null } || snapshot.Status == "paymentDeleted") return null;
        var reading = Reading(snapshot);
        string? computedHash = null;
        var keyReadFailed = false;
        if (snapshot.ReadingAttempts < 4 && !snapshot.AutoBlocked &&
            (reading is null || await NeedsKeyReadingAsync(snapshot.BankPaymentId, reading, ct)))
        {
            var message = await db.WhatsAppMessages.AsNoTracking().SingleOrDefaultAsync(x => x.Id == snapshot.MessageId, ct);
            if (message is not null && message.HiddenAt is null && message.MediaUrl is not null)
            {
                try
                {
                    var (extracted, hash) = await ReadAsync(message, snapshot, ct);
                    computedHash = hash;
                    if (reading is null)
                        reading = extracted;
                    else if (extracted is { DestinationKeyReadVersion: >= OpenAiProvider.ReceiptKeyReadingVersion })
                    {
                        var sameOperation = extracted.Status == "completed" && extracted.Amount == reading.Amount &&
                            extracted.OperationDate == reading.OperationDate && extracted.Minute == reading.Minute &&
                            (extracted.DestinationLastFour is null || reading.DestinationLastFour is null ||
                                extracted.DestinationLastFour == reading.DestinationLastFour);
                        reading = reading with
                        {
                            DestinationKeyReadVersion = extracted.DestinationKeyReadVersion,
                            DestinationLastFour = reading.DestinationLastFour ?? (sameOperation ? extracted.DestinationLastFour : null),
                            DestinationKey = sameOperation ? extracted.DestinationKey : null,
                            SourceAccountHash = reading.SourceAccountHash ?? (sameOperation ? extracted.SourceAccountHash : null)
                        };
                    }
                    else
                        keyReadFailed = true;
                }
                catch (Exception exception) when (!ct.IsCancellationRequested &&
                    exception is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException or Google.GoogleApiException)
                {
                    keyReadFailed = reading is not null;
                }
            }
        }

        await using var transaction = await LockAsync(ct);
        await LockPaymentAsync(snapshot.BankPaymentId, ct);
        var receipt = await Receipts.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (receipt is null || receipt.MessageId != snapshot.MessageId || receipt.NextCheckAt > clock.UtcNow) return null;
        var payment = await PaymentAsync(receipt.BankPaymentId, ct);
        if (payment is null) return null;
        var oldStatus = receipt.Status;
        var oldRule = receipt.Rule;
        var account = Account(payment);
        var visible = await WhatsAppEvidenceStillVisibleAsync(receipt.MessageId, ct);
        receipt.NextCheckAt = clock.UtcNow.AddMinutes(15);

        if (receipt.AutoBlocked || !Eligible(payment) || !visible || account is null)
        {
            receipt.Status = receipt.AutoBlocked ? "paymentChanged" : "ineligible";
        }
        else if (!payment.IsVerified && !await ReceiptStillAppliesAsync(payment, receipt, ct))
        {
            receipt.Status = receipt.ReceiptDeliverymanId is null ? "receiptReview" : "courierReview";
        }
        else if (computedHash is not null && await Receipts.AnyAsync(x => x.Id != id && x.ImageHash == computedHash, ct))
        {
            receipt.Status = "duplicateReceipt";
        }
        else if (reading is null)
        {
            if (receipt.ReadingAttempts < 4) receipt.ReadingAttempts++;
            receipt.Status = receipt.ReadingAttempts < 4 ? "pending" : "unreadable";
            receipt.NextCheckAt = clock.UtcNow.AddMinutes(receipt.ReadingAttempts < 4 ? 2 : 60);
        }
        else
        {
            if (keyReadFailed) receipt.ReadingAttempts++;
            receipt.ImageHash = computedHash ?? receipt.ImageHash;
            receipt.ReadingJson = JsonSerializer.Serialize(reading);
            await EvaluateAsync(payment, receipt, reading, account, ct);
        }

        if (receipt.Status == "verified" || receipt.AutoBlocked)
            receipt.NextCheckAt = clock.UtcNow.AddDays(1);
        if (receipt.Status != "proposed" && receipt.AlertId is null) receipt.Rule = null;
        if (oldStatus != receipt.Status && receipt.Status is "conflict" or "duplicateReceipt" or "ineligible")
            Audit(receipt, receipt.Status);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return oldStatus != receipt.Status || oldRule != receipt.Rule ? Change(payment) : null;
    }

    private async Task<bool> NeedsKeyReadingAsync(int paymentId, ReceiptReading reading, CancellationToken ct)
    {
        if (reading.DestinationKeyReadVersion >= OpenAiProvider.ReceiptKeyReadingVersion || reading.DestinationKey is not null ||
            reading.Status != "completed" ||
            reading.Amount is not decimal amount || reading.OperationDate is not DateOnly date || reading.Minute is not short minute)
            return false;
        var payment = await PaymentAsync(paymentId, ct, track: false);
        if (payment is not { IsVerified: false } || !Eligible(payment) || payment.Amount != amount ||
            Account(payment) is not { } account ||
            (reading.DestinationLastFour is { } digits && digits != account.LastFour)) return false;
        var qrCode = BankReconciliationRules.NormalizeMerchantCode(account.QrMerchantCode);
        if (qrCode is null && string.IsNullOrWhiteSpace(account.DestinationKey)) return false;
        return await Alerts.AnyAsync(alert => alert.Account == account.LastFour && alert.Amount == amount &&
            alert.OperationDate == date &&
            (alert.Format == "key" && account.DestinationKey != null && alert.Minute == minute ||
                qrCode != null && alert.Format == "qr" && alert.DestinationCode == qrCode &&
                alert.Minute >= minute - 1 && alert.Minute <= minute + 1), ct);
    }

    private async Task EvaluateAsync(BankPayment payment, BankPaymentReceipt receipt, ReceiptReading reading,
        ReconciliationAccount account, CancellationToken ct, int? batchConfirmedBy = null, bool exactReprocess = false,
        int? requiredAlertId = null)
    {
        if (payment.IsVerified && receipt.AlertId is not null && receipt.Rule == "manual")
        {
            receipt.Status = "verified";
            return;
        }
        if (!payment.IsVerified && reading.Amount is decimal amount && amount != payment.Amount)
        {
            receipt.Status = "amountMismatch";
            return;
        }
        if (reading.Status != "completed")
        {
            receipt.Status = reading.Status == "unreadable" ? "unreadable" : "receiptReview";
            return;
        }

        var alerts = await MatchingAmountAsync(payment, reading, account, ct);
        if (await HasConflictingReferenceAsync(payment, reading, account, ct))
        {
            receipt.Status = "conflict";
            return;
        }
        if (account.StagedMatchingEnabled && reading.OperationDate is DateOnly operationDay)
        {
            await EvaluateStagedAsync(payment, receipt, reading, account, operationDay, alerts, ct, batchConfirmedBy, exactReprocess, requiredAlertId);
            return;
        }
        var exact = alerts.Select(alert => (Alert: alert, Rule: BankReconciliationRules.Match(reading, payment.Amount,
                account.LastFour, AsReading(alert), account.DestinationKey, account.QrMerchantCode)))
            .Where(x => x.Rule is not null).ToArray();
        var referenceMatches = exact.Where(x => x.Rule == "reference").ToArray();
        if (referenceMatches.Length > 0) exact = referenceMatches;
        var ambiguousMinute = referenceMatches.Length == 0 && exact.Length > 0 &&
            alerts.Count(x => x.Minute == reading.Minute) > 1;
        if (payment.IsVerified)
        {
            receipt.Status = receipt.AlertId is null ? "manual" :
                !ambiguousMinute && exact.Length == 1 && exact[0].Alert.Id == receipt.AlertId ? "verified" : "conflict";
            return;
        }

        if (exact.Length > 1 || ambiguousMinute)
        {
            receipt.Status = "conflict";
            return;
        }
        if (exact.Length == 0)
        {
            receipt.Status = alerts.Count == 0 ? "waitingAlert" : "review";
            return;
        }
        var match = exact[0];
        var otherReceipts = await (from other in Receipts.AsNoTracking()
            join otherPayment in db.BankPayments.AsNoTracking() on other.BankPaymentId equals otherPayment.Id
            where other.Id != receipt.Id && otherPayment.Amount == payment.Amount &&
                  (other.AlertId == match.Alert.Id || (!otherPayment.IsVerified && !other.AutoBlocked && other.ReadingJson != null))
            select new { other.AlertId, other.ReadingJson, otherPayment.BankId }).ToListAsync(ct);
        if (otherReceipts.Any(other => other.AlertId == match.Alert.Id ||
                Settings!.Banks.GetValueOrDefault(other.BankId) is { } otherAccount &&
                otherAccount.LastFour == account.LastFour &&
                other.ReadingJson is not null &&
                BankReconciliationRules.Match(JsonSerializer.Deserialize<ReceiptReading>(other.ReadingJson)!,
                    payment.Amount, account.LastFour, AsReading(match.Alert), otherAccount.DestinationKey, otherAccount.QrMerchantCode) is not null))
        {
            receipt.Status = "conflict";
            return;
        }

        var exactEligible = EligibleExactMatch(reading, receipt, account, match.Alert, alerts);
        await ApplyMatchAsync(payment, receipt, match.Alert.Id, match.Rule!, !receipt.RequiresManualConfirmation && exactEligible,
            ct, batchConfirmedBy, exactReprocess, exactEligible, requiredAlertId);
    }

    private Task<bool> HasConflictingReferenceAsync(BankPayment payment, ReceiptReading reading,
        ReconciliationAccount account, CancellationToken ct) =>
        reading.Reference is not null && reading.OperationDate is DateOnly date
            ? Alerts.AnyAsync(alert => alert.Account == account.LastFour && alert.OperationDate == date &&
                alert.Reference == reading.Reference && alert.Amount != payment.Amount, ct)
            : Task.FromResult(false);

    private async Task EvaluateStagedAsync(BankPayment payment, BankPaymentReceipt receipt, ReceiptReading reading,
        ReconciliationAccount account, DateOnly day, List<BankTransferAlert> alerts, CancellationToken ct,
        int? batchConfirmedBy, bool exactReprocess, int? requiredAlertId)
    {
        if (payment.IsVerified && receipt.AlertId is null)
        {
            receipt.Status = "manual";
            return;
        }
        if (alerts.Count == 0)
        {
            receipt.Status = payment.IsVerified ? "conflict" : "waitingAlert";
            return;
        }

        var accountBankIds = Settings!.Banks.Where(x => x.Value.LastFour == account.LastFour).Select(x => x.Key).ToArray();
        var start = ColombiaTimeHelper.ConvertColombiaToUtc(day.ToDateTime(TimeOnly.MinValue));
        var end = start.AddDays(1);
        var dayText = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var dayPaymentIds = db.BankPayments.AsNoTracking().WithTransferRegistrationDate(start, end.AddTicks(-1))
            .Select(p => p.Id);
        var possible = await (from other in db.BankPayments.AsNoTracking().Where(EligiblePayment)
            join otherReceipt in Receipts.AsNoTracking() on other.Id equals otherReceipt.BankPaymentId into evidence
            from otherReceipt in evidence.DefaultIfEmpty()
            where other.Id != payment.Id && !other.IsVerified && other.Amount == payment.Amount &&
                accountBankIds.Contains(other.BankId) &&
                ((otherReceipt != null && otherReceipt.ReadingJson != null && otherReceipt.ReadingJson.Contains(dayText)) ||
                    dayPaymentIds.Contains(other.Id) ||
                    (other.Order.CreatedAt >= start && other.Order.CreatedAt < end))
            select new
            {
                other.Id, other.BankId, otherReceipt.ReadingJson,
                AutoBlocked = otherReceipt != null && otherReceipt.AutoBlocked,
                Visible = otherReceipt != null && db.WhatsAppMessages.Any(message =>
                    message.Id == otherReceipt.MessageId && message.HiddenAt == null)
            }).ToListAsync(ct);
        var contenders = new List<TransferMatchReceipt> { new(payment.Id, payment.Amount, reading, account.DestinationKey, account.QrMerchantCode) };
        var hasUnknownCompetitor = false;
        foreach (var other in possible)
        {
            var otherReading = other.ReadingJson is { } json ? JsonSerializer.Deserialize<ReceiptReading>(json) : null;
            if (otherReading?.OperationDate is DateOnly otherDay && otherDay != day) continue;
            if (other.AutoBlocked || otherReading is null || otherReading.OperationDate is null || otherReading.Status != "completed" ||
                otherReading.Amount != payment.Amount || (otherReading.Minute is null && otherReading.Reference is null) || !other.Visible)
            {
                hasUnknownCompetitor = true;
                continue;
            }
            var otherAccount = Settings.Banks[other.BankId];
            contenders.Add(new(other.Id, payment.Amount, otherReading, otherAccount.DestinationKey, otherAccount.QrMerchantCode));
        }

        var ids = alerts.Select(x => x.Id).ToArray();
        var claimed = await Receipts.AsNoTracking().Where(x => x.Id != receipt.Id && x.AlertId != null && ids.Contains(x.AlertId.Value))
            .Select(x => x.AlertId!.Value).ToListAsync(ct);
        var candidateAlerts = alerts.Where(x => !claimed.Contains(x.Id)).Select(x => new TransferMatchAlert(x.Id, AsReading(x)));
        var lastStage = hasUnknownCompetitor ? TransferMatchStage.ExactMinute : TransferMatchStage.SourceAccount;
        var match = BankReconciliationRules.MatchInStages(account.LastFour, contenders, candidateAlerts, lastStage)
            .SingleOrDefault(x => x.PaymentId == payment.Id);
        if (payment.IsVerified)
        {
            receipt.Status = match?.AlertId == receipt.AlertId ? "verified" : "conflict";
            return;
        }
        if (match is null)
        {
            receipt.Status = alerts.Any(alert => BankReconciliationRules.Stage(reading, payment.Amount,
                account.LastFour, AsReading(alert), account.DestinationKey, account.QrMerchantCode) is not null) ? "conflict" : "review";
            return;
        }

        var matchedAlert = alerts.Single(x => x.Id == match.AlertId);
        var mayAutoConfirm = !receipt.RequiresManualConfirmation &&
            (receipt.ReceiptDeliverymanId is null || receipt.IsInferred) && match.Stage <= account.MaxAutomaticStage &&
            EnabledAutomaticFormat(account, matchedAlert);
        await ApplyMatchAsync(payment, receipt, match.AlertId, match.Rule, mayAutoConfirm, ct, batchConfirmedBy,
            exactReprocess, EligibleExactMatch(reading, receipt, account, matchedAlert, alerts), requiredAlertId);
    }

    private static bool EnabledAutomaticFormat(ReconciliationAccount account, BankTransferAlert alert) =>
        account.AutomaticFormats.Contains(alert.Format, StringComparer.Ordinal) &&
        (alert.Format != "qr" || BankReconciliationRules.NormalizeMerchantCode(account.QrMerchantCode) is { } code && code == alert.DestinationCode);

    private static bool EligibleExactMatch(ReceiptReading reading, BankPaymentReceipt receipt, ReconciliationAccount account,
        BankTransferAlert alert, List<BankTransferAlert> alerts) =>
        (receipt.ReceiptDeliverymanId is null || receipt.IsInferred) && EnabledAutomaticFormat(account, alert) &&
        BankReconciliationRules.DestinationMatches(reading, account.LastFour, AsReading(alert), account.DestinationKey, account.QrMerchantCode) &&
        reading.Minute == alert.Minute && alerts.Count(candidate => candidate.Minute == alert.Minute) == 1;

    private async Task ApplyMatchAsync(BankPayment payment, BankPaymentReceipt receipt, int alertId, string rule,
        bool mayAutoConfirm, CancellationToken ct, int? batchConfirmedBy, bool exactReprocess, bool exactEligible, int? requiredAlertId)
    {
        if (requiredAlertId is int previousAlertId && alertId != previousAlertId) return;
        if ((exactReprocess ? !exactEligible || !receipt.RequiresManualConfirmation : batchConfirmedBy is null && !mayAutoConfirm) ||
            !await db.Set<BankReconciliationMailbox>().AnyAsync(x => x.IsCaughtUp, ct))
        {
            if (receipt.Status != "proposed" || receipt.Rule != rule)
                Audit(receipt, $"proposed:{rule}", alertId: alertId);
            receipt.Status = "proposed";
            receipt.Rule = rule;
            return;
        }
        Verify(payment, receipt, alertId, rule, batchConfirmedBy,
            exactReprocess ? "reopenedExactReprocessed" : batchConfirmedBy is null ? null : "batchConfirmed");
    }

    private async Task<(ReceiptReading? Reading, string? Hash)> ReadAsync(WhatsAppMessage message,
        BankPaymentReceipt receipt, CancellationToken ct)
    {
        var mime = message.MediaMimeType?.ToLowerInvariant();
        var key = aiKeys.GetApiKey("openai");
        if (string.IsNullOrWhiteSpace(options.Value.Model) || key is null) return (null, null);
        if (mime is not ("image/jpeg" or "image/png" or "image/webp") || !OwnMedia(message))
            return (new(null, null, null, null, null, null, "unreadable",
                DestinationKeyReadVersion: OpenAiProvider.ReceiptKeyReadingVersion), null);
        var bytes = await storage.DownloadObjectFromUrlAsync(message.MediaUrl!, 8_000_000, ct);
        if (bytes is not { Length: > 0 }) return (null, null);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var cached = await Receipts.AsNoTracking().Where(x => x.Id != receipt.Id && x.ImageHash == hash &&
            x.ReadingJson != null).Select(x => x.ReadingJson).FirstOrDefaultAsync(ct);
        return (cached is null ? await openAi.ReadReceiptAsync(bytes, mime, key, options.Value.Model, ct)
            : JsonSerializer.Deserialize<ReceiptReading>(cached), hash);
    }

    private bool OwnMedia(WhatsAppMessage message)
    {
        if (!Uri.TryCreate(message.MediaUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            return false;
        var prefix = string.IsNullOrWhiteSpace(firebaseOptions.Value.WhatsAppMediaPrefix)
            ? "whatsapp-media" : firebaseOptions.Value.WhatsAppMediaPrefix.Trim().Trim('/');
        var path = Uri.UnescapeDataString(url.AbsolutePath);
        return path.Contains($"/tenants/{tenant.TenantId}/{prefix}/", StringComparison.Ordinal) &&
            path.Contains($"/{message.ConversationId}/", StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<ReconciliationCandidate>> CandidatesAsync(BankPayment payment,
        ReceiptReading? reading, ReconciliationAccount account, CancellationToken ct)
    {
        var alerts = await ManualCandidates(payment, reading, account).ToListAsync(ct);
        return alerts.Select(alert => new ReconciliationCandidate(alert.Id, alert.Amount,
                alert.OperationDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                $"{alert.Minute / 60:00}:{alert.Minute % 60:00}", alert.Reference,
                reading?.OperationDate == alert.OperationDate && reading?.Minute == alert.Minute,
                alert.Reference is not null && reading?.Reference == alert.Reference,
                BankReconciliationRules.NameMatches(reading?.Payer, alert.Payer), true, alert.Payer))
            .OrderByDescending(x => x.ExactReference).ThenByDescending(x => x.ExactMinute)
            .ThenByDescending(x => x.NameMatch).ThenBy(x => x.Date).ThenBy(x => x.Time).Take(30).ToArray();
    }

    private IQueryable<BankTransferAlert> AssignableAlerts() => UnassignedAlerts().Where(alert =>
        alert.Reference != null || !Alerts.Any(other => other.Id != alert.Id && other.Reference == null &&
            other.Account == alert.Account && other.Amount == alert.Amount && other.OperationDate == alert.OperationDate &&
            other.Minute == alert.Minute && other.Payer.ToUpper() == alert.Payer.ToUpper()));

    private static bool ChangedPayment(BankPaymentReceipt? receipt) =>
        receipt is { Status: "paymentChanged", AutoBlocked: true, RequiresManualConfirmation: false };

    private async Task<bool> HasCurrentAssignmentAsync(BankPayment payment, BankPaymentReceipt? receipt,
        ReconciliationAccount account, CancellationToken ct)
    {
        if (receipt?.AlertId is not int id) return false;
        if (!ChangedPayment(receipt)) return true;
        var date = DateOnly.FromDateTime(ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(ReservationReceiptHelper.TransferRegistrationDate(payment)));
        return await Alerts.AnyAsync(a => a.Id == id && a.Account == account.LastFour &&
            a.OperationDate == date && a.Amount == payment.Amount, ct);
    }

    private IQueryable<BankTransferAlert> ManualCandidates(BankPayment payment, ReceiptReading? reading, ReconciliationAccount account)
    {
        var paymentDate = DateOnly.FromDateTime(ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(ReservationReceiptHelper.TransferRegistrationDate(payment)));
        var receiptDate = reading?.Amount == payment.Amount ? reading.OperationDate : null;
        return AssignableAlerts().Where(alert => alert.Account == account.LastFour && alert.Amount == payment.Amount &&
            (alert.OperationDate == paymentDate || alert.OperationDate == receiptDate));
    }

    private Task<List<BankTransferAlert>> MatchingAmountAsync(BankPayment payment, ReceiptReading reading,
        ReconciliationAccount account, CancellationToken ct)
    {
        if (reading.OperationDate is not DateOnly date) return Task.FromResult(new List<BankTransferAlert>());
        return Alerts.AsNoTracking().Where(x => x.Account == account.LastFour && x.Amount == payment.Amount &&
            x.OperationDate == date).ToListAsync(ct);
    }

    private bool CanLink(Order order, WhatsAppConversation conversation)
    {
        if (conversation.TenantId != order.TenantId || conversation.IsSupplier ||
            (conversation.OperationalBranchId ?? conversation.BranchId) != branch.EffectiveBranchId)
            return false;
        return order.WhatsAppConversationId == conversation.Id || (order.WhatsAppConversationId is null &&
            order.CustomerId is not null && order.CustomerId == conversation.CustomerId);
    }

    private Task<BankPayment?> PaymentAsync(int id, CancellationToken ct, bool track = true) =>
        (track ? db.BankPayments.AsTracking() : db.BankPayments.AsNoTracking())
            .Include(x => x.Bank).Include(x => x.Order).Include(x => x.SourceReservationDeposit)
            .SingleOrDefaultAsync(x => x.Id == id, ct);

    private void EnsureAccess(BankPayment payment)
    {
        OrderAccessRules.EnsureAccess(payment.Order, user, branch);
        OrderAccessRules.EnsureExistingBankPaymentBranch(payment.Order, payment.Bank.BranchId, payment.Bank.TenantId, user);
        branch.EnsureAccess(payment.Bank.BranchId);
    }

    private ReconciliationAccount? Account(BankPayment payment)
    {
        var account = Enabled ? Settings!.Banks.GetValueOrDefault(payment.BankId) : null;
        return account?.LastFour is { Length: 4 } lastFour && lastFour.All(char.IsAsciiDigit) ? account : null;
    }

    private static readonly Expression<Func<BankPayment, bool>> EligiblePayment = payment =>
        !payment.IsAppSettlement && payment.Order.Status != OrderStatus.Cancelled && payment.Bank.Active &&
        payment.Bank.Type == BankType.Normal && payment.Bank.BranchId == payment.Order.BranchId &&
        (payment.SourceReservationDepositId == null ||
            (payment.SourceReservationDeposit != null &&
                payment.SourceReservationDeposit.TenantId == payment.TenantId &&
                payment.SourceReservationDeposit.OrderId == payment.OrderId &&
                payment.SourceReservationDeposit.BranchId == payment.Bank.BranchId &&
                payment.SourceReservationDeposit.BankId == payment.BankId &&
                payment.SourceReservationDeposit.Amount == payment.Amount &&
                !payment.SourceReservationDeposit.IsEffective && payment.SourceReservationDeposit.AppId == null));

    private static readonly Func<BankPayment, bool> Eligible = EligiblePayment.Compile();

    private static ReceiptReading? Reading(BankPaymentReceipt? receipt) => receipt?.ReadingJson is string json
        ? JsonSerializer.Deserialize<ReceiptReading>(json) : null;

    private static TransferAlertReading AsReading(BankTransferAlert alert) =>
        new(alert.Format, alert.Amount, alert.OperationDate, alert.Minute, alert.Account, alert.Payer, alert.Reference, alert.SourceAccountHash,
            alert.DestinationCode);

    private Task<bool> WhatsAppEvidenceStillVisibleAsync(int? messageId, CancellationToken ct) => messageId is int id
        ? db.WhatsAppMessages.AnyAsync(x => x.Id == id && x.HiddenAt == null, ct) : Task.FromResult(false);

    private void VerifyManually(BankPayment payment, BankPaymentReceipt? receipt, int alertId, int confirmedBy,
        string? action = null)
    {
        if (receipt is null)
        {
            receipt = new BankPaymentReceipt { BankPaymentId = payment.Id, TenantId = tenant.TenantId };
            Receipts.Add(receipt);
        }
        Verify(payment, receipt, alertId, "manual", confirmedBy, action);
    }

    private void Verify(BankPayment payment, BankPaymentReceipt receipt, int alertId, string rule, int? userId,
        string? action = null)
    {
        payment.IsVerified = true;
        payment.VerifiedAt = clock.UtcNow;
        receipt.AlertId = alertId;
        receipt.Status = "verified";
        receipt.Rule = rule;
        receipt.AutoBlocked = false;
        receipt.RequiresManualConfirmation = false;
        Audit(receipt, action ?? rule, userId);
    }

    private void Audit(BankPaymentReceipt receipt, string action, int? userId = null, int? alertId = null) =>
        db.Set<BankReconciliationAudit>().Add(new BankReconciliationAudit
        {
            TenantId = tenant.TenantId, BankPaymentId = receipt.BankPaymentId, MessageId = receipt.MessageId,
            AlertId = alertId ?? receipt.AlertId, Action = action, UserId = userId
        });

    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> LockAsync(CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({tenant.TenantId}, -34921)", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private Task<int> LockPaymentAsync(int paymentId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM bank_payment WHERE tenant_id = {tenant.TenantId} AND id = {paymentId} FOR UPDATE", ct);

    private static BankReconciliationChange Change(BankPayment payment) =>
        new(payment.TenantId, payment.Bank.BranchId, payment.OrderId);

    private static string? NormalizeHash(string? value)
    {
        if (value is { Length: 64 } && value.All(Uri.IsHexDigit)) return value.ToUpperInvariant();
        if (value is null) return null;
        Span<byte> bytes = stackalloc byte[32];
        return Convert.TryFromBase64String(value, bytes, out var length) && length == bytes.Length
            ? Convert.ToHexString(bytes) : null;
    }
}

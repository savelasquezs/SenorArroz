using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Infrastructure.Integrations;

public sealed partial class BankReconciliationService
{
    private sealed record CourierEvidence(int? ConversationId, WhatsAppMessage? Message, bool NeedsReview);

    [GeneratedRegex(@"^\s*pedido\s*#?\s*([0-9]{2,10})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CourierCaption();

    internal static string? CourierOrderNumber(string caption) =>
        CourierCaption().Match(caption) is { Success: true } match ? match.Groups[1].Value : null;

    private static bool MatchesOrderNumber(int orderId, string token) =>
        int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
        (token.Length > 3 ? orderId == number : orderId % (token.Length == 2 ? 100 : 1000) == number);

    private async Task<IQueryable<WhatsAppConversation>> CourierChatsAsync(Order order, CancellationToken ct)
    {
        var chats = db.WhatsAppConversations.AsNoTracking();
        if (Settings?.CourierLineId is not int lineId || order.DeliveryManId is not int driverId)
            return chats.Where(_ => false);

        var phones = await db.Set<DeliveryWorkPhone>().AsNoTracking().Where(x => x.BranchId == order.BranchId)
            .Select(x => x.Phone).ToListAsync(ct);
        var personalPhone = await db.Users.AsNoTracking().Where(x => x.Id == driverId && x.Active)
            .Select(x => x.Phone).SingleOrDefaultAsync(ct);
        if (personalPhone is not null) phones.Add(personalPhone);
        var normalized = phones.Select(WhatsAppOperationalContacts.Normalize).OfType<string>().Distinct().ToArray();
        return WhatsAppOperationalContacts.WithPhones(chats.Where(c => c.BranchLineId == lineId &&
            !c.IsSupplier && (c.OperationalBranchId ?? c.BranchId) == order.BranchId &&
            c.BranchLine != null && c.BranchLine.IsActive && c.BranchLine.CoexistenceEnabled &&
            c.BranchLine.BranchId == order.BranchId), normalized);
    }

    private async Task<bool> IsCourierAsync(Order order, WhatsAppMessage message, CancellationToken ct)
    {
        var conversation = message.Conversation;
        if (order.Status != OrderStatus.Delivered || order.Type != OrderType.Delivery ||
            order.DeliveryManId is not int driverId || order.TenantId != conversation.TenantId ||
            message.Timestamp < order.CreatedAt || Settings?.CourierLineId is not int lineId ||
            conversation.BranchLineId != lineId || conversation.IsSupplier ||
            (conversation.OperationalBranchId ?? conversation.BranchId) != order.BranchId)
            return false;

        var times = order.GetStatusTimes();
        if (times.TryGetValue(Order.DeliveryManAssignedStatusTimeKey, out var assigned) &&
            (assigned > message.Timestamp || times.TryGetValue("delivered", out var delivered) && assigned > delivered))
            return false;

        if (!await db.WhatsAppBranchSettings.AnyAsync(x => x.Id == lineId && x.IsActive &&
            x.CoexistenceEnabled && x.BranchId == order.BranchId, ct))
            return false;

        var contact = await WhatsAppOperationalContacts.FindAsync(db, conversation, ct);
        if (contact?.Kind != WhatsAppOperationalContacts.Deliveryman) return false;
        if (contact.DeviceInstallationId is not string device) return contact.Id == driverId;
        if (contact.BranchId != order.BranchId) return false;

        var drivers = await db.DeliveryWorkSessions.AsNoTracking().Where(s => s.BranchId == order.BranchId &&
            s.DeviceInstallationId == device && s.StartedAt <= message.Timestamp &&
            (s.EndedAt ?? s.AutoCloseAt) > message.Timestamp && s.Deliveryman.Active)
            .Select(s => s.DeliverymanId).Distinct().Take(2).ToArrayAsync(ct);
        return drivers is [var onDuty] && onDuty == driverId;
    }

    private async Task<bool> IdentifiesCourierOrderAsync(Order order, WhatsAppMessage message, CancellationToken ct)
    {
        var token = CourierOrderNumber(message.TextBody);
        if (token is null || !MatchesOrderNumber(order.Id, token)) return false;
        if (token.Length > 3) return true;

        var localDate = ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(message.Timestamp);
        var from = ColombiaTimeHelper.ConvertColombiaToUtc(localDate.AddDays(-1));
        var until = ColombiaTimeHelper.ConvertColombiaToUtc(localDate.AddDays(1));
        if (order.CreatedAt < from || order.CreatedAt >= until) return false;

        var modulus = token.Length == 2 ? 100 : 1000;
        var number = order.Id % modulus;
        // Include delivered orders with verified payments and orders still assigned to the courier.
        var orderIds = await db.Orders.AsNoTracking().Where(o => o.BranchId == order.BranchId &&
            o.DeliveryManId == order.DeliveryManId && o.CreatedAt >= from && o.CreatedAt < until &&
            o.Type == OrderType.Delivery && o.Status != OrderStatus.Cancelled && o.Id % modulus == number)
            .Select(o => o.Id).Take(2).ToArrayAsync(ct);
        return orderIds is [var onlyOrder] && onlyOrder == order.Id;
    }

    private async Task<bool> CourierHasSinglePaymentAsync(BankPayment payment, CancellationToken ct) =>
        !await db.BankPayments.AnyAsync(p => p.OrderId == payment.OrderId && p.Id != payment.Id &&
            !p.IsAppSettlement && p.SourceReservationDepositId == null, ct);

    private async Task<CourierEvidence> FindCourierEvidenceAsync(BankPayment payment, CancellationToken ct)
    {
        var order = payment.Order;
        if (Settings?.CourierLineId is null || order.DeliveryManId is null || order.Type != OrderType.Delivery)
            return new(null, null, false);

        var chats = await CourierChatsAsync(order, ct);
        var suffix = (order.Id % 100).ToString("D2", CultureInfo.InvariantCulture);
        var images = db.WhatsAppMessages.AsNoTracking().Where(m => m.Timestamp >= order.CreatedAt &&
            m.HiddenAt == null && m.Type == WhatsAppMessageType.Image &&
            m.Direction == WhatsAppMessageDirection.Inbound && m.MediaUrl != null &&
            chats.Any(c => c.Id == m.ConversationId));
        var captions = await images.Where(m => m.TextBody.Trim().EndsWith(suffix) &&
            m.TextBody.ToLower().Contains("pedido")).Include(m => m.Conversation)
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).ToListAsync(ct);

        WhatsAppMessage? chosen = null;
        var needsReview = false;
        int? chatId = null;
        foreach (var candidate in captions)
        {
            var token = CourierOrderNumber(candidate.TextBody);
            if (token is null)
            {
                chatId ??= candidate.ConversationId;
                needsReview = true;
                continue;
            }
            if (!MatchesOrderNumber(order.Id, token)) continue;
            chatId ??= candidate.ConversationId;
            if (!await IsCourierAsync(order, candidate, ct) || !await IdentifiesCourierOrderAsync(order, candidate, ct))
            {
                needsReview = true;
                continue;
            }
            if (chosen is null) chosen = candidate;
            else
            {
                var hash = NormalizeHash(chosen.MediaSha256);
                if (hash is null || hash != NormalizeHash(candidate.MediaSha256)) needsReview = true;
            }
        }

        chatId ??= await chats.OrderByDescending(c => c.LastMessageAt).Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
        if (chosen is not null && !await CourierHasSinglePaymentAsync(payment, ct)) needsReview = true;
        return new(chatId, needsReview ? null : chosen, needsReview);
    }

    private async Task<int[]> RecentlyMentionedOrdersAsync(DateTime since, CancellationToken ct)
    {
        if (Settings?.CourierLineId is not int lineId) return [];
        var captions = await db.WhatsAppMessages.AsNoTracking().Where(m => m.Timestamp >= since &&
            m.Conversation.BranchLineId == lineId && m.Direction == WhatsAppMessageDirection.Inbound &&
            m.Type == WhatsAppMessageType.Image && m.HiddenAt == null && m.MediaUrl != null &&
            m.TextBody.Trim().ToLower().StartsWith("pedido")).Select(m => m.TextBody).Distinct().ToListAsync(ct);
        return captions.Select(CourierOrderNumber).Where(x => x is { Length: > 3 })
            .Select(x => int.TryParse(x, out var id) ? id : 0).Where(x => x > 0).Distinct().ToArray();
    }

    private async Task<bool> ReceiptStillAppliesAsync(BankPayment payment, BankPaymentReceipt receipt, CancellationToken ct)
    {
        if (receipt.IsInferred)
        {
            var (message, courier, _) = await DiscoverEvidenceAsync(payment, ct);
            return message?.Id == receipt.MessageId && courier == (receipt.ReceiptDeliverymanId is not null) &&
                (receipt.ReceiptDeliverymanId is null || receipt.ReceiptDeliverymanId == payment.Order.DeliveryManId);
        }
        if (receipt.ReceiptDeliverymanId is not int driverId) return true;
        if (payment.Order.DeliveryManId != driverId) return false;
        var chats = await CourierChatsAsync(payment.Order, ct);
        return await db.WhatsAppMessages.AnyAsync(m => m.Id == receipt.MessageId && m.HiddenAt == null &&
            m.Direction == WhatsAppMessageDirection.Inbound && m.Type == WhatsAppMessageType.Image &&
            m.MediaUrl != null && chats.Any(c => c.Id == m.ConversationId), ct);
    }
}

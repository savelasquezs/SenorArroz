using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Services;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Services;

internal sealed record ReservationPrompt(int OrderId, long Revision, string Line, string Recipient, string? Phone, string? UserId);

internal sealed record ReservationReply(Guid Attempt, bool Approved, string ContextId)
{
    public const string YesLabel = "Sí, está bien";
    public const string NoLabel = "No, quiero modificar";
    public const string Handled = "reservation_quick_reply";
    public const string DispatchPrefix = "reservation-confirmation-v2:";

    public static string DispatchKey(Guid attempt) => $"{DispatchPrefix}{attempt:N}";

    public static string[] Payloads(Guid attempt) => [$"rv2:{attempt:N}:yes", $"rv2:{attempt:N}:no"];

    public static ReservationReply? Read(JsonElement message, string? type)
    {
        if (type != "button" || !message.TryGetProperty("button", out var button) || button.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("context", out var context) || context.ValueKind != JsonValueKind.Object)
            return null;
        var payload = WhatsAppWebhookProcessor.TryGetString(button, "payload");
        var contextId = WhatsAppWebhookProcessor.TryGetString(context, "id");
        if (string.IsNullOrWhiteSpace(contextId) || payload is null || !payload.StartsWith("rv2:", StringComparison.Ordinal)
            || payload.Length < 39 || payload[36] != ':' || !Guid.TryParseExact(payload.AsSpan(4, 32), "N", out var attempt))
            return null;
        return payload[37..] switch
        {
            "yes" => new(attempt, true, contextId),
            "no" => new(attempt, false, contextId),
            _ => null
        };
    }
}

public partial class WhatsAppWebhookProcessor
{
    private sealed record PendingReservationReply(
        WhatsAppMessage Message, ReservationReply Reply, WhatsAppInboundIdentity Identity, string Line);
    private sealed record MatchedReservationReply(PendingReservationReply Inbound, int OutboundId, ReservationPrompt Prompt);

    private async Task<List<MatchedReservationReply>> MatchReservationRepliesAsync(
        List<PendingReservationReply> replies, CancellationToken ct)
    {
        if (replies.Count == 0) return [];
        var keys = replies.Select(x => ReservationReply.DispatchKey(x.Reply.Attempt)).Distinct().ToArray();
        var messages = await _db.WhatsAppMessages.AsNoTracking().Where(x => x.TenantId == TenantId
            && x.Direction == WhatsAppMessageDirection.Outbound && x.AgentDispatchKey != null && keys.Contains(x.AgentDispatchKey))
            .ToDictionaryAsync(x => x.AgentDispatchKey!, ct);
        var matches = new List<MatchedReservationReply>();
        foreach (var inbound in replies)
        {
            if (!messages.TryGetValue(ReservationReply.DispatchKey(inbound.Reply.Attempt), out var outbound)
                || outbound.ConversationId != inbound.Message.Conversation.Id || outbound.RawPayload is null)
                continue;
            var prompt = JsonSerializer.Deserialize<ReservationPrompt>(outbound.RawPayload);
            if (prompt is null || inbound.Line != prompt.Line
                || !(prompt.Phone is not null && prompt.Phone == inbound.Identity.PhoneNumber
                    || prompt.UserId is not null && prompt.UserId == inbound.Identity.UserId)
                || inbound.Message.Timestamp.AddSeconds(1) < outbound.Timestamp)
                continue;
            matches.Add(new(inbound, outbound.Id, prompt));
        }
        return matches;
    }

    private async Task<List<Order>> ApplyReservationRepliesAsync(List<MatchedReservationReply> matches, CancellationToken ct)
    {
        var changed = new List<Order>();
        foreach (var group in matches.GroupBy(x => x.Prompt.OrderId).OrderBy(x => x.Key))
        {
            await WhatsAppManualOperations.LockReservationAsync(_db, TenantId, group.Key, ct);
            var order = await _db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.TenantId == TenantId && o.Id == group.Key, ct);
            if (order is null || !WhatsAppManualOperations.CanVerifyReservation(order)
                || ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(order.ReservedFor!.Value)
                    != ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow))
                continue;

            var verification = await _db.ReservationVerifications.Include(v => v.OutboundMessage)
                .SingleOrDefaultAsync(v => v.TenantId == TenantId && v.OrderId == group.Key, ct);
            if (verification?.OutboundMessage is not { } outbound) continue;

            var applied = false;
            foreach (var match in group.OrderBy(x => x.Inbound.Message.Timestamp))
            {
                var (message, reply, _, _) = match.Inbound;
                if (verification.Revision != match.Prompt.Revision || outbound.Id != match.OutboundId
                    || outbound.WhatsAppMessageId is not null && outbound.WhatsAppMessageId != reply.ContextId
                    || verification.RespondedAt is { } decided && (decided > message.Timestamp
                        || decided == message.Timestamp && (reply.Approved || verification.Status == ReservationVerification.VerifiedPhone)))
                    continue;

                if (outbound.WhatsAppMessageId is null)
                {
                    outbound.WhatsAppMessageId = reply.ContextId;
                    outbound.Status = WhatsAppMessageStatus.Read;
                }
                verification.Status = reply.Approved
                    ? ReservationVerification.VerifiedWhatsApp : ReservationVerification.ChangesRequested;
                verification.RespondedAt = message.Timestamp;
                verification.VerifiedByUserId = null;
                applied = true;
            }
            if (applied) changed.Add(order);
        }
        return changed;
    }

    internal async Task NotifyReservationVerificationAsync(Order order, CancellationToken ct)
    {
        if (_orderNotifications is null) return;
        try { await _orderNotifications.NotifyOrderManagementChanged(order.Id, order.BranchId, order.OriginBranchId, order.ManagementVersion); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo actualizar el estado de verificación en el POS. OrderId={OrderId}", order.Id);
        }
    }
}

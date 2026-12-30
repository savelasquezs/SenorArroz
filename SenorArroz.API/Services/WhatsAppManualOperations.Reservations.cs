using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Helpers;
using SenorArroz.Domain.Services;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Services;

public sealed partial class WhatsAppManualOperations
{
    internal const string ReservationConfirmationOperation = "confirm-reservation";
    private const string ReservationTemplateName = "confirmacion_reserva_del_dia";
    private const string ReservationButtonTemplateName = "confirmacion_reserva_del_dia_v2";

    public sealed record ReservationConfirmationBatch(DateOnly Date, int[] OrderIds);
    public sealed record ReservationConfirmationRequest(DateOnly Date);
    public sealed record ReservationConfirmationResult(string Status, string? Reason = null);

    public async Task<ActionResult<ApiResponse<ReservationConfirmationBatch>>> GetReservationConfirmationsAsync(CancellationToken ct)
    {
        var date = ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow);
        var ids = await ReservationsForConfirmation(date).OrderBy(x => x.ReservedFor).ThenBy(x => x.Id)
            .Select(x => x.Id).ToArrayAsync(ct);
        return Ok(ApiResponse<ReservationConfirmationBatch>.SuccessResponse(new(date, ids)));
    }

    internal async Task<int[]> GetAutomaticReservationIdsAsync(DateOnly date, int branchId, CancellationToken ct)
    {
        if (date != ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow)
            || !_whatsAppOptions.ReservationConfirmationButtonsEnabled || branchId != _currentUser.BranchId)
            return [];
        var ids = await ReservationsForConfirmation(date, branchId)
            .OrderBy(x => x.ReservedFor).ThenBy(x => x.Id).Select(x => x.Id).ToArrayAsync(ct);
        var eligible = ids.Where(ReservationButtonsEnabled).ToArray();
        if (eligible.Length == 0) return [];
        var sender = await ResolveConversationStarterAsync(branchId, ct);
        if (sender is not { ChannelId: null } || (await GetReservationTemplateAsync(sender, true, ct))?.Name != ReservationButtonTemplateName)
        {
            _logger.LogWarning("Reservas sin enviar. Revisar línea y plantilla de botones. Tenant={Tenant} Branch={Branch} Date={Date}",
                TenantId, branchId, date);
            return [];
        }
        return eligible;
    }

    public async Task<ActionResult<ApiResponse<ReservationConfirmationResult>>> SendReservationConfirmationAsync(
        int orderId, ReservationConfirmationRequest request, CancellationToken ct, int? automaticBranchId = null)
    {
        ActionResult<ApiResponse<ReservationConfirmationResult>> Result(string status, string? reason = null) =>
            Ok(ApiResponse<ReservationConfirmationResult>.SuccessResponse(new(status, reason)));
        ActionResult<ApiResponse<ReservationConfirmationResult>> PreviousResult(WhatsAppMessage previous) =>
            string.IsNullOrEmpty(previous.WhatsAppMessageId) || previous.Status == WhatsAppMessageStatus.Failed
                ? Result("review", "Hay un envío por verificar en el historial de WhatsApp.")
                : Result("alreadySent");

        if (request.Date != ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow))
            return Result("skipped", "La reserva ya no es para hoy.");
        var eligible = ReservationsForConfirmation(request.Date, automaticBranchId);
        var order = await eligible.Include(x => x.Branch).Include(x => x.Customer).Include(x => x.OrderDetails).ThenInclude(x => x.Product)
            .AsSplitQuery().SingleOrDefaultAsync(x => x.Id == orderId, ct);
        if (order is null) return Result("skipped", "La reserva ya no está disponible para confirmar.");
        var dispatchKey = $"reservation-confirmation:{request.Date:yyyy-MM-dd}:{orderId}";
        var prior = await _db.WhatsAppMessages.AsNoTracking().SingleOrDefaultAsync(x => x.AgentDispatchKey == dispatchKey, ct);
        if (prior is not null) return PreviousResult(prior);

        var senderBranch = automaticBranchId ?? await ReservationSenderBranchAsync(order.BranchId, ct);
        if (!Roles.IsSuperadmin(_currentUser.Role) && senderBranch != _currentUser.BranchId)
            return Result("skipped", "La confirmación corresponde a la sede que presta el apoyo.");
        var sender = await ResolveConversationStarterAsync(senderBranch, ct);
        if (sender is not { ChannelId: null })
            return Result("failed", "La sede que atiende la reserva no tiene una línea de WhatsApp disponible.");
        if (order.OrderDetails.Count == 0) return Result("failed", "La reserva no tiene productos.");
        var template = await GetReservationTemplateAsync(sender, ReservationButtonsEnabled(orderId), ct);
        if (template is null)
            return Result("failed", "La plantilla de confirmación no está aprobada en Meta.");
        var withButtons = template.Name == ReservationButtonTemplateName;
        if (!withButtons && (automaticBranchId.HasValue || !order.AddressId.HasValue))
            return Result("skipped", "Esta reserva requiere la plantilla de confirmación con botones aprobada en Meta.");
        var attempt = Guid.NewGuid();
        var parameters = ReservationConfirmationParameters(order, withButtons);
        var text = BuildTemplateMessagePreview(new WhatsAppTemplate { Name = template.Name, Components = template.ComponentsJson }, parameters);
        if (text.Length > 1024)
            return Result("failed", "El detalle de productos supera el límite de la plantilla.");

        var linked = order.WhatsAppConversationId is int linkedId
            ? await _db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == TenantId && x.Id == linkedId, ct)
            : null;
        if (linked is not null && (linked.IsSupplier
            || linked.CustomerId.HasValue && order.CustomerId.HasValue && linked.CustomerId != order.CustomerId
            || !await CanAccessReservationConversationAsync(linked, ct)))
            linked = null;
        var phone = NormalizeStarterPhone(linked?.PhoneNumber);
        if (phone is null && order.CustomerId is int customerId)
        {
            var primary = await _db.CustomerPhones.AsNoTracking()
                .Where(x => x.CustomerId == customerId && x.Active && x.IsPrimary)
                .Select(x => x.PhoneNormalized).FirstOrDefaultAsync(ct);
            phone = NormalizeStarterPhone(primary) ?? NormalizeStarterPhone(order.Customer?.Phone1)
                ?? NormalizeStarterPhone(order.Customer?.Phone2);
        }
        var sameLine = linked is not null && linked.ChannelSettingId == null
            && linked.BranchLineId == sender.BranchLineId && linked.BranchId == senderBranch;
        var userId = sameLine && !string.IsNullOrWhiteSpace(linked!.WhatsAppUserId) ? linked.WhatsAppUserId : null;
        var recipient = phone ?? userId;
        if (string.IsNullOrWhiteSpace(recipient) || recipient == NormalizeStarterPhone(sender.DisplayPhoneNumber))
            return Result("failed", "La reserva no tiene un destinatario válido para esta línea.");

        WhatsAppMessage message;
        await using (var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null)
        {
            await WhatsAppAssistance.LockAsync(_db, TenantId, ct);
            if (await ReservationSenderBranchAsync(order.BranchId, ct) != senderBranch)
                return Result("skipped", "Cambió la sede que atiende esta reserva.");
            await LockReservationAsync(_db, TenantId, orderId, ct);
            await LockTemplateRecipientAsync(sender.PhoneNumberId, dispatchKey, ct);
            var previous = await _db.WhatsAppMessages.AsNoTracking().SingleOrDefaultAsync(x => x.AgentDispatchKey == dispatchKey, ct);
            if (previous is not null) return PreviousResult(previous);

            var verification = await _db.ReservationVerifications
                .Include(v => v.OutboundMessage)
                .SingleOrDefaultAsync(v => v.OrderId == orderId && v.TenantId == TenantId, ct);
            if (verification?.Status is ReservationVerification.VerifiedWhatsApp or ReservationVerification.VerifiedPhone)
                return Result("alreadySent");
            if (verification?.OutboundMessage is { } existing)
                return PreviousResult(existing);

            await LockTemplateRecipientAsync(sender.PhoneNumberId, recipient, ct);
            var chats = _db.WhatsAppConversations.Where(x => x.TenantId == TenantId && x.ChannelSettingId == null
                && x.BranchLineId == sender.BranchLineId && x.BranchId == senderBranch);
            var phoneMatchIds = WhatsAppOperationalContacts.WithPhones(chats, phone is null ? [] : [phone]).Select(x => x.Id);
            var matches = await chats.Where(x => (userId != null && x.WhatsAppUserId == userId) || phoneMatchIds.Contains(x.Id))
                .Take(2).ToListAsync(ct);
            if (matches.Count > 1)
                return Result("failed", "Hay varias conversaciones para el destinatario en la línea de confirmaciones.");
            var conversation = matches.SingleOrDefault();
            if (conversation is not null && (!await CanAccessReservationConversationAsync(conversation, ct)
                || conversation.IsSupplier || conversation.Status == WhatsAppConversationStatus.Archived
                || conversation.CustomerId.HasValue && order.CustomerId.HasValue && conversation.CustomerId != order.CustomerId))
                return Result("failed", "La conversación del destinatario no está disponible desde esta sucursal.");

            if (request.Date != ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow)
                || !await eligible.AnyAsync(x => x.Id == orderId && x.ManagementVersion == order.ManagementVersion, ct))
                return Result("skipped", "La reserva cambió antes del envío.");

            conversation ??= new WhatsAppConversation
            {
                TenantId = TenantId, BranchId = senderBranch, BranchLineId = sender.BranchLineId,
                PhoneNumber = phone, WhatsAppUserId = userId, CustomerId = order.CustomerId,
                ContactName = order.Customer?.Name, Status = WhatsAppConversationStatus.Open,
                AttentionMode = WhatsAppAttentionMode.WaitingForHuman,
                AttentionRevision = 1, AttentionModeUpdatedAt = _clock.UtcNow,
                AttentionModeUpdatedByUserId = _currentUser.Id
            };
            message = new WhatsAppMessage
            {
                TenantId = TenantId, Conversation = conversation, Direction = WhatsAppMessageDirection.Outbound,
                Type = WhatsAppMessageType.Text, TextBody = text, Timestamp = _clock.UtcNow,
                SentByUserId = _currentUser.Id, Status = WhatsAppMessageStatus.Failed,
                AgentDispatchKey = withButtons ? ReservationReply.DispatchKey(attempt) : dispatchKey
            };
            if (withButtons)
            {
                if (verification is null)
                {
                    verification = new ReservationVerification { TenantId = TenantId, OrderId = orderId };
                    _db.ReservationVerifications.Add(verification);
                }
                message.RawPayload = JsonSerializer.Serialize(new ReservationPrompt(
                    orderId, verification.Revision, sender.PhoneNumberId, recipient, phone, userId));
                verification.Status = ReservationVerification.AwaitingReply;
                verification.OutboundMessage = message;
            }
            _db.WhatsAppMessages.Add(message);
            await _db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }

        var sent = withButtons
            ? await _whatsAppCloudClient.SendReplyTemplateMessageAsync(sender.PhoneNumberId, sender.AccessToken, recipient,
                template.Name, template.Language, parameters, ReservationReply.Payloads(attempt), ct)
            : await _whatsAppCloudClient.SendTemplateMessageAsync(sender.PhoneNumberId, sender.AccessToken, recipient,
                template.Name, template.Language, parameters, ct);
        if (sent.OutcomeUncertain)
        {
            if (withButtons) await _webhookProcessor.NotifyReservationVerificationAsync(order, ct);
            return Result("review", "Meta no confirmó el envío. Revisa el historial de WhatsApp.");
        }
        if (!sent.Success)
        {
            if (withButtons)
            {
                var activeClaim = _db.ReservationVerifications.Where(v => v.OrderId == orderId && v.TenantId == TenantId
                    && v.OutboundMessageId == message.Id && v.Status == ReservationVerification.AwaitingReply);
                if (_db.Database.IsRelational())
                    await activeClaim.ExecuteUpdateAsync(u => u.SetProperty(v => v.OutboundMessageId, (int?)null)
                        .SetProperty(v => v.Status, ReservationVerification.ReviewSend), ct);
                else if (await activeClaim.SingleOrDefaultAsync(ct) is { } verification)
                {
                    verification.OutboundMessage = null;
                    verification.OutboundMessageId = null;
                    verification.Status = ReservationVerification.ReviewSend;
                    await _db.SaveChangesAsync(ct);
                }
                await _webhookProcessor.NotifyReservationVerificationAsync(order, ct);
            }
            else
            {
                _db.WhatsAppMessages.Remove(message);
                await _db.SaveChangesAsync(ct);
            }
            return Result("failed", "Meta rechazó la confirmación de esta reserva.");
        }

        if (withButtons && _db.Database.IsRelational())
        {
            await _db.WhatsAppMessages.Where(m => m.Id == message.Id && m.TenantId == TenantId && m.WhatsAppMessageId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.WhatsAppMessageId, sent.WhatsAppMessageId)
                    .SetProperty(m => m.Status, WhatsAppMessageStatus.Sent), ct);
            await _webhookProcessor.NotifyReservationVerificationAsync(order, ct);
        }
        else
        {
            message.WhatsAppMessageId = sent.WhatsAppMessageId;
            message.Status = WhatsAppMessageStatus.Sent;
            await _db.SaveChangesAsync(ct);
        }
        var latest = _db.WhatsAppConversations.Where(x => x.Id == message.ConversationId
            && (x.LastMessageAt == null || x.LastMessageAt <= message.Timestamp));
        var preview = WhatsAppMessagePreview.Limit(text);
        if (_db.Database.IsRelational())
            await latest.ExecuteUpdateAsync(update => update.SetProperty(x => x.LastMessageAt, message.Timestamp)
                .SetProperty(x => x.LastMessagePreview, preview), ct);
        else
        {
            message.Conversation.LastMessageAt = message.Timestamp;
            message.Conversation.LastMessagePreview = preview;
            await _db.SaveChangesAsync(ct);
        }
        try { await NotifyWhatsAppMessageCreatedAsync(message.Id, ct, clearPendingResponse: false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No se pudo notificar la confirmación de reserva. MessageId={MessageId}", message.Id);
        }
        return Result("sent");
    }

    private IQueryable<Order> ReservationsForConfirmation(DateOnly date, int? automaticBranchId = null)
    {
        var start = ColombiaTimeHelper.ConvertColombiaToUtc(date.ToDateTime(TimeOnly.MinValue));
        var end = start.AddDays(1);
        var orders = _db.Orders.AsNoTracking().Where(x => x.TenantId == TenantId && x.Type == OrderType.Reservation
            && x.ReservedFor >= start && x.ReservedFor < end
            && x.Status != OrderStatus.Delivered && x.Status != OrderStatus.Cancelled);
        if (automaticBranchId is int branchId)
        {
            var now = _clock.UtcNow;
            var active = WhatsAppAssistance.Active(_db, TenantId);
            var incoming = WhatsAppAssistance.IncomingLines(_db, TenantId, branchId).Select(x => x.BranchId);
            return orders.Where(x => (x.BranchId == branchId && !active.Any(a => a.SourceBranchId == x.BranchId)
                    || incoming.Contains(x.BranchId)) && x.Branch.IsActive && x.ReservedFor > now
                && (x.ReservationVerification == null || x.ReservationVerification.Status == ReservationVerification.Reconfirm));
        }
        if (!Roles.IsSuperadmin(_currentUser.Role))
        {
            var assisted = WhatsAppAssistance.AccessibleOrders(_db, TenantId, _currentUser.BranchId).Select(x => x.Id);
            orders = orders.Where(x => x.BranchId == _currentUser.BranchId || assisted.Contains(x.Id));
        }
        return orders;
    }

    private static string[] ReservationConfirmationParameters(Order order, bool withButtons)
    {
        var products = order.OrderDetails.OrderBy(x => x.Id).Select(x =>
            $"{x.Quantity} × {Regex.Replace(x.Product.Name, @"\s+", " ").Trim()}").ToArray();
        var remainingProducts = products.Length > 2 ? string.Join(" · ", products.Skip(2)) : "—";
        var time = ColombiaTimeHelper.GetNowInColombiaFromUtc(order.ReservedFor!.Value).ToString("h:mm tt", Colombia);
        var total = "$" + order.Total.ToString("N0", Colombia);
        var second = products.ElementAtOrDefault(1) ?? "—";
        if (!withButtons) return [products[0], second, remainingProducts, total, time];
        var pickup = !order.AddressId.HasValue;
        var modality = pickup ? $"recoger en la sede {Regex.Replace(order.Branch.Name, @"\s+", " ").Trim()}" : "entregar";
        return [products[0], second, remainingProducts, pickup ? total : $"{total} con el domicilio incluido", modality, time];
    }

    private async Task<int> ReservationSenderBranchAsync(int branchId, CancellationToken ct) =>
        await WhatsAppAssistance.Active(_db, TenantId).Where(x => x.SourceBranchId == branchId)
            .Select(x => (int?)x.ReceivingBranchId).SingleOrDefaultAsync(ct) ?? branchId;

    private bool ReservationButtonsEnabled(int orderId) => _whatsAppOptions.ReservationConfirmationButtonsEnabled
        && (_whatsAppOptions.ReservationConfirmationButtonPilotOrderIds.Length == 0
            || _whatsAppOptions.ReservationConfirmationButtonPilotOrderIds.Contains(orderId));

    private async Task<WhatsAppCloudTemplate?> GetReservationTemplateAsync(
        ConversationStarter sender, bool preferButtons, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sender.BusinessAccountId) || string.IsNullOrWhiteSpace(sender.AccessToken)) return null;
        var preferred = preferButtons
            ? ReservationButtonTemplateName : ReservationTemplateName;
        var cacheKey = (TenantId, sender.BusinessAccountId, preferred);
        if (_cache?.TryGetValue(cacheKey, out WhatsAppCloudTemplate? cached) == true) return cached;
        var templates = await _whatsAppCloudClient.GetMessageTemplatesAsync(sender.BusinessAccountId, sender.AccessToken, ct);
        if (!templates.Success) return null;
        var available = templates.Templates.Where(x => x.Language == StarterLanguage
            && x.Category == "UTILITY" && x.Status == "APPROVED"
            && CountBodyTemplateParameters(x.ComponentsJson) == (x.Name == ReservationButtonTemplateName ? 6 : 5));
        var approved = available.FirstOrDefault(x => x.Name == preferred
            && (preferred == ReservationTemplateName || HasReservationButtons(x.ComponentsJson)))
            ?? available.FirstOrDefault(x => x.Name == ReservationTemplateName);
        if (approved is not null) _cache?.Set(cacheKey, approved, TimeSpan.FromMinutes(1));
        return approved;
    }

    private static bool HasReservationButtons(string? json)
    {
        if (json is null) return false;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.EnumerateArray()
            .Any(component => TryGetString(component, "type") == "BUTTONS"
                && component.TryGetProperty("buttons", out var buttons) && buttons.ValueKind == JsonValueKind.Array
                && buttons.GetArrayLength() == 2
                && buttons.EnumerateArray().All(button => TryGetString(button, "type") == "QUICK_REPLY")
                && TryGetString(buttons[0], "text") == ReservationReply.YesLabel
                && TryGetString(buttons[1], "text") == ReservationReply.NoLabel);
    }

    public async Task<IActionResult> VerifyReservationByPhoneAsync(int orderId, long version, long revision, CancellationToken ct)
    {
        await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        await LockReservationAsync(_db, TenantId, orderId, ct);
        var order = await _db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.TenantId == TenantId && o.Id == orderId
            && (Roles.IsSuperadmin(_currentUser.Role) || o.BranchId == _currentUser.BranchId), ct);
        if (order is null) return NotFound();
        if (!CanVerifyReservation(order) || order.ManagementVersion != version)
            return Conflict(ApiResponse<object>.ErrorResponse("La reserva cambió. Recarga y verifica los datos."));
        var verification = await _db.ReservationVerifications
            .SingleOrDefaultAsync(v => v.TenantId == TenantId && v.OrderId == orderId, ct);
        if ((verification?.Revision ?? 0) != revision)
            return Conflict(ApiResponse<object>.ErrorResponse("La reserva cambió. Recarga y verifica los datos."));
        if (verification?.Status is ReservationVerification.VerifiedPhone or ReservationVerification.VerifiedWhatsApp)
            return NoContent();
        if (verification is null)
        {
            verification = new ReservationVerification { TenantId = TenantId, OrderId = orderId };
            _db.ReservationVerifications.Add(verification);
        }
        var now = _clock.UtcNow;
        verification.Status = ReservationVerification.VerifiedPhone;
        verification.RespondedAt = now;
        verification.VerifiedByUserId = _currentUser.Id;
        _db.EntityAuditLogs.Add(new EntityAuditLog
        {
            TenantId = TenantId, BranchId = order.BranchId, EntityType = "reservation_verification", EntityId = orderId,
            OperationType = "updated", ChangedAt = now, ChangedByUserId = _currentUser.Id,
            BusinessDate = ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(now).ToDateTime(TimeOnly.MinValue),
            SummaryText = $"Reserva #{orderId}: verificada por llamada",
            MetadataJson = JsonSerializer.Serialize(new { verification.Revision })
        });
        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        await _webhookProcessor.NotifyReservationVerificationAsync(order, ct);
        return NoContent();
    }

    internal static bool CanVerifyReservation(Order order) => order.Type == OrderType.Reservation
        && order.ReservedFor.HasValue
        && order.Status is not (OrderStatus.Delivered or OrderStatus.Cancelled);

    internal static async Task LockReservationAsync(IApplicationDbContext db, int tenantId, int orderId, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM \"order\" WHERE id = {orderId} AND tenant_id = {tenantId} FOR UPDATE", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT order_id FROM reservation_verification WHERE order_id = {orderId} AND tenant_id = {tenantId} FOR UPDATE", ct);
    }

    private async Task<bool> CanAccessReservationConversationAsync(WhatsAppConversation conversation, CancellationToken ct)
    {
        if (Roles.IsSuperadmin(_currentUser.Role)) return conversation.TenantId == TenantId;
        try { return await CanAccessConversationAsync(conversation, ct); }
        catch (Exception ex) when (ex is BranchAccessDeniedException or BranchScopeMismatchException) { return false; }
    }
}

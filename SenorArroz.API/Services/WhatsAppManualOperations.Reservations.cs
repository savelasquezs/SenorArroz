using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Services;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Services;

public sealed partial class WhatsAppManualOperations
{
    internal const string ReservationConfirmationOperation = "confirm-reservation";
    private const string ReservationPhoneNumberId = "4008724282488249";
    private const string ReservationTemplateName = "confirmacion_reserva_del_dia";

    public sealed record ReservationConfirmationBatch(DateOnly Date, int[] OrderIds);
    public sealed record ReservationConfirmationRequest(DateOnly Date);
    public sealed record ReservationConfirmationResult(string Status, string? Reason = null);

    public async Task<ActionResult<ApiResponse<ReservationConfirmationBatch>>> GetReservationConfirmationsAsync(CancellationToken ct)
    {
        var date = ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow);
        var ids = await ReservationsForConfirmation(date).OrderBy(x => x.ReservedFor).ThenBy(x => x.Id)
            .Select(x => x.Id).ToArrayAsync(ct);
        if (ids.Length > 0)
        {
            var sender = await ResolveReservationSenderAsync(ct);
            if (sender is null)
                return BadRequest(ApiResponse<ReservationConfirmationBatch>.ErrorResponse("La línea 301 227 4655 no está disponible desde esta sucursal."));
            if (await GetReservationTemplateAsync(sender, ct) is null)
                return BadRequest(ApiResponse<ReservationConfirmationBatch>.ErrorResponse("La plantilla de confirmación debe estar aprobada en Meta para la línea 301 227 4655."));
        }
        return Ok(ApiResponse<ReservationConfirmationBatch>.SuccessResponse(new(date, ids)));
    }

    public async Task<ActionResult<ApiResponse<ReservationConfirmationResult>>> SendReservationConfirmationAsync(
        int orderId, ReservationConfirmationRequest request, CancellationToken ct)
    {
        ActionResult<ApiResponse<ReservationConfirmationResult>> Result(string status, string? reason = null) =>
            Ok(ApiResponse<ReservationConfirmationResult>.SuccessResponse(new(status, reason)));
        ActionResult<ApiResponse<ReservationConfirmationResult>> PreviousResult(WhatsAppMessage previous) =>
            string.IsNullOrEmpty(previous.WhatsAppMessageId) || previous.Status == WhatsAppMessageStatus.Failed
                ? Result("review", "Hay un envío por verificar en el historial de WhatsApp.")
                : Result("alreadySent");

        if (request.Date != ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow))
            return Result("skipped", "La fecha de entrega ya no es hoy.");
        var eligible = ReservationsForConfirmation(request.Date);
        var order = await eligible.Include(x => x.Customer).Include(x => x.OrderDetails).ThenInclude(x => x.Product)
            .AsSplitQuery().SingleOrDefaultAsync(x => x.Id == orderId, ct);
        if (order is null) return Result("skipped", "La reserva ya no está disponible para confirmar.");
        var dispatchKey = $"reservation-confirmation:{request.Date:yyyy-MM-dd}:{orderId}";
        var prior = await _db.WhatsAppMessages.AsNoTracking().SingleOrDefaultAsync(x => x.AgentDispatchKey == dispatchKey, ct);
        if (prior is not null) return PreviousResult(prior);

        var sender = await ResolveReservationSenderAsync(ct);
        if (sender is null) return Result("failed", "La línea 301 227 4655 no está disponible desde esta sucursal.");
        if (order.OrderDetails.Count == 0) return Result("failed", "La reserva no tiene productos.");
        var template = await GetReservationTemplateAsync(sender, ct);
        if (template is null)
            return Result("failed", "La plantilla de confirmación no está aprobada en Meta.");
        var parameters = ReservationConfirmationParameters(order);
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
        var sameLine = linked is not null && linked.ChannelSettingId == sender.ChannelId
            && linked.BranchLineId == sender.BranchLineId && (sender.ChannelId.HasValue || linked.BranchId == sender.BranchId);
        var userId = sameLine && !string.IsNullOrWhiteSpace(linked!.WhatsAppUserId) ? linked.WhatsAppUserId : null;
        var recipient = phone ?? userId;
        if (string.IsNullOrWhiteSpace(recipient) || recipient == "573012274655")
            return Result("failed", "La reserva no tiene un destinatario válido para esta línea.");

        WhatsAppMessage message;
        await using (var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null)
        {
            await LockTemplateRecipientAsync(sender.PhoneNumberId, dispatchKey, ct);
            var previous = await _db.WhatsAppMessages.AsNoTracking().SingleOrDefaultAsync(x => x.AgentDispatchKey == dispatchKey, ct);
            if (previous is not null) return PreviousResult(previous);

            await LockTemplateRecipientAsync(sender.PhoneNumberId, recipient, ct);
            var chats = _db.WhatsAppConversations.Where(x => x.TenantId == TenantId && x.ChannelSettingId == sender.ChannelId
                && x.BranchLineId == sender.BranchLineId && (sender.ChannelId != null || x.BranchId == sender.BranchId));
            var phoneMatchIds = WhatsAppOperationalContacts.WithPhones(chats, phone is null ? [] : [phone]).Select(x => x.Id);
            var matches = await chats.Where(x => (userId != null && x.WhatsAppUserId == userId) || phoneMatchIds.Contains(x.Id))
                .Take(2).ToListAsync(ct);
            if (matches.Count > 1)
                return Result("failed", "Hay varias conversaciones para el destinatario en la línea de confirmaciones.");
            var conversation = matches.SingleOrDefault();
            if (conversation is not null && (sender.ChannelId.HasValue && !await CanAccessReservationConversationAsync(conversation, ct)
                || conversation.IsSupplier || conversation.Status == WhatsAppConversationStatus.Archived
                || conversation.CustomerId.HasValue && order.CustomerId.HasValue && conversation.CustomerId != order.CustomerId))
                return Result("failed", "La conversación del destinatario no está disponible desde esta sucursal.");

            if (request.Date != ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(_clock.UtcNow)
                || !await eligible.AnyAsync(x => x.Id == orderId && x.ManagementVersion == order.ManagementVersion, ct))
                return Result("skipped", "La reserva cambió antes del envío.");

            conversation ??= new WhatsAppConversation
            {
                TenantId = TenantId, BranchId = sender.BranchId ?? order.BranchId, ChannelSettingId = sender.ChannelId,
                OperationalBranchId = sender.ChannelId.HasValue ? order.BranchId : null, BranchLineId = sender.BranchLineId,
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
                SentByUserId = _currentUser.Id, Status = WhatsAppMessageStatus.Failed, AgentDispatchKey = dispatchKey
            };
            _db.WhatsAppMessages.Add(message);
            await _db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }

        var sent = await _whatsAppCloudClient.SendTemplateMessageAsync(sender.PhoneNumberId, sender.AccessToken, recipient,
            template.Name, template.Language, parameters, ct);
        if (sent.OutcomeUncertain)
            return Result("review", "Meta no confirmó el envío. Revisa el historial de WhatsApp.");
        if (!sent.Success)
        {
            _db.WhatsAppMessages.Remove(message);
            await _db.SaveChangesAsync(ct);
            return Result("failed", "Meta rechazó la confirmación de esta reserva.");
        }

        message.WhatsAppMessageId = sent.WhatsAppMessageId;
        message.Status = WhatsAppMessageStatus.Sent;
        await _db.SaveChangesAsync(ct);
        var latest = _db.WhatsAppConversations.Where(x => x.Id == message.ConversationId
            && (x.LastMessageAt == null || x.LastMessageAt <= message.Timestamp));
        var preview = text[..Math.Min(500, text.Length)];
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

    private IQueryable<Order> ReservationsForConfirmation(DateOnly date)
    {
        var start = ColombiaTimeHelper.ConvertColombiaToUtc(date.ToDateTime(TimeOnly.MinValue));
        var end = start.AddDays(1);
        var orders = _db.Orders.AsNoTracking().Where(x => x.TenantId == TenantId && x.Type == OrderType.Reservation
            && x.AddressId.HasValue && x.ReservedFor >= start && x.ReservedFor < end
            && x.Status != OrderStatus.Delivered && x.Status != OrderStatus.Cancelled);
        if (!Roles.IsSuperadmin(_currentUser.Role))
            orders = orders.Where(x => x.BranchId == _currentUser.BranchId);
        return orders;
    }

    private static string[] ReservationConfirmationParameters(Order order)
    {
        var products = order.OrderDetails.OrderBy(x => x.Id).Select(x =>
            $"{x.Quantity} × {Regex.Replace(x.Product.Name, @"\s+", " ").Trim()}").ToArray();
        var remainingProducts = products.Length > 2 ? string.Join(" · ", products.Skip(2)) : "—";
        var time = ColombiaTimeHelper.GetNowInColombiaFromUtc(order.ReservedFor!.Value);
        return [products[0], products.ElementAtOrDefault(1) ?? "—", remainingProducts,
            $"$${order.Total.ToString("N0", Colombia)}", time.ToString("h:mm tt", Colombia)];
    }

    private async Task<ReservationSender?> ResolveReservationSenderAsync(CancellationToken ct)
    {
        var central = await _db.WhatsAppChannelSettings.AsNoTracking()
            .Where(x => x.TenantId == TenantId && x.PhoneNumberId == ReservationPhoneNumberId && x.IsActive && x.IsVerified)
            .Select(x => new ReservationSender(x.Id, null, null, x.PhoneNumberId, x.BusinessAccountId, x.AccessToken))
            .SingleOrDefaultAsync(ct);
        if (central is not null) return central;
        var line = await _db.WhatsAppBranchSettings.AsNoTracking()
            .Where(x => x.TenantId == TenantId && x.PhoneNumberId == ReservationPhoneNumberId && x.IsActive && x.IsVerified && x.Branch.IsActive)
            .Select(x => new ReservationSender(null, x.BranchId, x.CoexistenceEnabled ? x.Id : null,
                x.PhoneNumberId, x.BusinessAccountId, x.AccessToken))
            .SingleOrDefaultAsync(ct);
        return line?.BranchId is int branchId && (Roles.IsSuperadmin(_currentUser.Role) || branchId == _currentUser.BranchId)
            ? line : null;
    }

    private async Task<WhatsAppCloudTemplate?> GetReservationTemplateAsync(ReservationSender sender, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sender.BusinessAccountId) || string.IsNullOrWhiteSpace(sender.AccessToken)) return null;
        var cacheKey = (TenantId, sender.BusinessAccountId, ReservationTemplateName);
        if (_cache?.TryGetValue(cacheKey, out WhatsAppCloudTemplate? cached) == true) return cached;
        var templates = await _whatsAppCloudClient.GetMessageTemplatesAsync(sender.BusinessAccountId, sender.AccessToken, ct);
        var approved = templates.Success ? templates.Templates.FirstOrDefault(x => x.Name == ReservationTemplateName
            && x.Language == StarterLanguage && x.Category == "UTILITY" && x.Status == "APPROVED"
            && CountBodyTemplateParameters(x.ComponentsJson) == 5) : null;
        if (approved is not null) _cache?.Set(cacheKey, approved, TimeSpan.FromMinutes(1));
        return approved;
    }

    private async Task<bool> CanAccessReservationConversationAsync(WhatsAppConversation conversation, CancellationToken ct)
    {
        if (Roles.IsSuperadmin(_currentUser.Role)) return conversation.TenantId == TenantId;
        try { return await CanAccessConversationAsync(conversation, ct); }
        catch (Exception ex) when (ex is BranchAccessDeniedException or BranchScopeMismatchException) { return false; }
    }

    private sealed record ReservationSender(int? ChannelId, int? BranchId, int? BranchLineId, string PhoneNumberId,
        string BusinessAccountId, string AccessToken);
}

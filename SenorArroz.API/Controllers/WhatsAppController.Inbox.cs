using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    private sealed record InboxCursor(string Scope, bool IsPinned, DateTime Activity, int Id);

    [HttpPut("conversations/{conversationId:int}/pin")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<ActionResult<ApiResponse<WhatsAppConversationPinDto>>> SetConversationPin(
        int conversationId, [FromBody] WhatsAppConversationPinDto request, CancellationToken ct)
    {
        await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        await WhatsAppAssistance.LockAsync(_db, TenantId, ct);
        await WhatsAppCommercialDraft.LockAsync(_db, TenantId, conversationId, ct);

        var chat = await _db.WhatsAppConversations.SingleOrDefaultAsync(x => x.Id == conversationId, ct);
        if (chat is null || !await CanAccessConversationAsync(chat, ct)) return NotFound();
        if (Roles.IsCashier(_currentUser.Role) && chat.AssignedUserId is int advisorId && advisorId != _currentUser.Id)
            return Forbid();
        if (chat.Status is WhatsAppConversationStatus.Archived or WhatsAppConversationStatus.Closed
            || chat.AttentionMode == WhatsAppAttentionMode.Closed)
            return Conflict(ApiResponse<WhatsAppConversationPinDto>.ErrorResponse("Reabre la conversación antes de fijarla."));

        var changed = chat.IsPinned != request.IsPinned;
        if (changed)
        {
            chat.IsPinned = request.IsPinned;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict(ApiResponse<WhatsAppConversationPinDto>.ErrorResponse("La conversación cambió. Actualiza la bandeja y vuelve a intentarlo."));
            }
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
            await transaction.DisposeAsync();
        }
        if (changed)
            await PublishInboxChangeAsync(() => _whatsAppNotificationService.NotifyInboxConversationChangedAsync(chat.Id, ct));
        return Ok(ApiResponse<WhatsAppConversationPinDto>.SuccessResponse(request));
    }

    [HttpGet("conversations/page")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<ActionResult<ApiResponse<WhatsAppConversationPageDto>>> GetConversationPage(
        [FromQuery] WhatsAppConversationSearchDto request, CancellationToken cancellationToken)
    {
        var accessibleConversations = GetAccessibleConversationsQuery();
        var isSuperadmin = Roles.IsSuperadmin(_currentUser.Role);
        var adminBranchId = _currentUser.BranchId;
        if (request.BranchId.HasValue && !isSuperadmin && request.BranchId != adminBranchId)
            return Forbid();

        IQueryable<WhatsAppConversation> query = accessibleConversations;
        if (request.Status != "archived") query = query.Where(x => x.Status != WhatsAppConversationStatus.Archived);

        var now = _clock.UtcNow;
        var day = ColombiaTimeHelper.GetTodayStartInUtcFromUtc(now);
        query = ScopedInbox(query, request.BranchId, request.UnroutedOnly == true);

        if (request.DeliverymenAssignedToday && request.SuppliersOnly)
            return BadRequest(ApiResponse<WhatsAppConversationPageDto>.ErrorResponse("Selecciona un filtro rápido a la vez."));

        var term = request.Search?.Trim().ToLowerInvariant();
        var quickContactFilter = request.DeliverymenAssignedToday || request.SuppliersOnly;
        string[] contactNameIds = [];
        if (quickContactFilter)
        {
            var contacts = await InboxQuickContactsAsync(request.SuppliersOnly, now, day, cancellationToken);
            query = WhatsAppOperationalContacts.WithPhones(query, contacts.Keys.ToArray());
            if (!string.IsNullOrWhiteSpace(term))
                contactNameIds = contacts.Where(pair => pair.Value.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Key).ToArray();
        }
        if (!string.IsNullOrWhiteSpace(term))
        {
            var usernameTerm = term.TrimStart('@');
            var phoneTerm = term.All(c => char.IsAsciiDigit(c) || char.IsWhiteSpace(c) || c is '+' or '-' or '(' or ')' or '.')
                ? WhatsAppWebhookIdentityReader.NormalizePhone(term) : null;
            if (ColombianPhoneNormalizer.TryNormalize(phoneTerm, out var mobile)) phoneTerm = mobile;
            var nameMatches = WhatsAppOperationalContacts.WithPhones(query, contactNameIds).Select(c => c.Id);
            query = query.Where(x =>
                (contactNameIds.Length > 0 && nameMatches.Contains(x.Id))
                ||
                (phoneTerm != null && x.PhoneNumber != null && x.PhoneNumber.Contains(phoneTerm))
                || (usernameTerm != "" && x.WhatsAppUsername != null && x.WhatsAppUsername.ToLower().Contains(usernameTerm))
                || (x.ContactName != null && x.ContactName.ToLower().Contains(term))
                || (x.Customer != null && (x.Customer.Name.ToLower().Contains(term)
                    || (phoneTerm != null && (x.Customer.Phones.Any(p => p.Active && p.PhoneNormalized.Contains(phoneTerm))
                        || (x.Customer.Phone1 != null && x.Customer.Phone1.Contains(phoneTerm))
                        || (x.Customer.Phone2 != null && x.Customer.Phone2.Contains(phoneTerm))))
                    || (usernameTerm != "" && x.Customer.WhatsAppUsername != null && x.Customer.WhatsAppUsername.ToLower().Contains(usernameTerm)))));
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && TryParseConversationStatus(request.Status, out var status))
            query = query.Where(x => x.Status == status);

        if (request.UnreadOnly == true)
            query = query.Where(x => x.UnreadCount > 0);
        IQueryable<Order>? commercialOrders = null;
        if (!string.IsNullOrEmpty(request.Label))
        {
            commercialOrders = await GetInboxCommercialOrdersAsync(day, cancellationToken);
            var state = InboxLabelStates(query, commercialOrders, day);
            switch (request.Label)
            {
                case SupplierLabel: query = query.Where(x => x.IsSupplier); break;
                case PaymentLabel: query = query.Where(x => x.IsPaymentPending); break;
                case PendingLabel: query = state.Where(x => x.Pending).Select(x => x.Conversation); break;
                case TakenLabel: query = state.Where(x => x.Taken).Select(x => x.Conversation); break;
                case ReservationLabel: break;
                default:
                    if (TryGetCustomLabelId(request.Label, out var labelId))
                    {
                        query = query.Where(x => _db.WhatsAppConversationLabels.Any(y => y.ConversationId == x.Id && y.LabelId == labelId));
                        break;
                    }
                    if (!request.Label.StartsWith(BranchLabelPrefix, StringComparison.Ordinal)
                        || !int.TryParse(request.Label.AsSpan(BranchLabelPrefix.Length), out var target) || target <= 0)
                        return BadRequest(ApiResponse<WhatsAppConversationPageDto>.ErrorResponse("Etiqueta no válida."));
                    query = state.Where(x => x.RemoteBranchId == target).Select(x => x.Conversation);
                    break;
            }
        }
        if (!string.IsNullOrWhiteSpace(request.Inbox))
        {
            if (request.Inbox is not ("free" or "mine" or "team" or "closed"))
                return BadRequest(ApiResponse<WhatsAppConversationPageDto>.ErrorResponse("Bandeja no válida."));
            query = request.Inbox switch
            {
                "closed" => query.Where(x => x.AttentionMode == WhatsAppAttentionMode.Closed),
                "mine" => query.Where(x => x.AttentionMode != WhatsAppAttentionMode.Closed && x.AssignedUserId == _currentUser.Id),
                "team" => query.Where(x => x.AttentionMode != WhatsAppAttentionMode.Closed && x.AssignedUserId != null && x.AssignedUserId != _currentUser.Id),
                _ => query.Where(x => x.AttentionMode != WhatsAppAttentionMode.Closed && x.AssignedUserId == null)
            };
        }

        if (request.Limit is < 1 or > 100)
            return BadRequest(ApiResponse<WhatsAppConversationPageDto>.ErrorResponse("Consulta entre 1 y 100 conversaciones por página."));
        var scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            TenantId, Actor = _currentUser.Id, WorkContext = _branchContext.EffectiveBranchId, _currentUser.Role, WorkBranchId = _currentUser.BranchId,
            Sort = "pinned-activity-v3", request.Inbox, request.UnroutedOnly, request.BranchId, Search = term, request.Status, request.UnreadOnly, request.Label, request.Limit,
            request.DeliverymenAssignedToday, request.SuppliersOnly, AssignmentDay = request.DeliverymenAssignedToday ? day : (DateTime?)null
        })));
        InboxCursor? cursor = null;
        if (request.Cursor is not null)
        {
            try
            {
                if (request.Cursor.Length > 512) throw new FormatException();
                cursor = JsonSerializer.Deserialize<InboxCursor>(Convert.FromBase64String(request.Cursor));
                if (cursor is null || cursor.Scope != scope || cursor.Id <= 0
                    || cursor.Activity.Kind != DateTimeKind.Utc) throw new FormatException();
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            { return BadRequest(ApiResponse<WhatsAppConversationPageDto>.ErrorResponse("El cursor no corresponde a esta bandeja o usuario. Actualiza la lista.")); }
        }
        HashSet<int>? reservedChatIds = null;
        if (request.Label == ReservationLabel)
        {
            reservedChatIds = await PendingReservationChatIdsAsync(query, commercialOrders!, cancellationToken);
            var matchingReservationIds = reservedChatIds.ToArray();
            query = query.Where(x => matchingReservationIds.Contains(x.Id));
        }

        if (cursor is not null)
            query = query.Where(x => (!x.IsPinned && cursor.IsPinned) || (x.IsPinned == cursor.IsPinned
                && ((x.LastMessageAt ?? x.CreatedAt) < cursor.Activity
                    || (x.LastMessageAt ?? x.CreatedAt) == cursor.Activity && x.Id < cursor.Id)));

        var rows = await query.OrderByDescending(x => x.IsPinned).ThenByDescending(x => x.LastMessageAt ?? x.CreatedAt)
            .ThenByDescending(x => x.Id).Take(request.Limit + 1)
            .Select(WhatsAppConversationMapper.Projection)
            .Select(chat => new
            {
                Chat = chat,
                Commerce = _db.WhatsAppCommerceSessions.Where(s => s.ConversationId == chat.Id).OrderByDescending(s => s.Id)
                    .Select(s => new
                    {
                        s.CommercialStatus, s.OrderId,
                        OrderDate = _db.Orders.Where(o => o.Id == s.OrderId).Select(o => o.PrepareAt ?? (DateTime?)o.CreatedAt).FirstOrDefault()
                    }).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        var more = rows.Count > request.Limit;
        var items = rows.Take(request.Limit).Select(row =>
        {
            var dto = row.Chat;
            dto.CommercialStatus = row.Commerce?.CommercialStatus ?? "not_started";
            dto.CommercialOrderId = row.Commerce?.OrderId;
            dto.CommercialOrderDate = row.Commerce?.OrderDate;
            if (quickContactFilter) dto.MatchesContactQuickFilter = true;
            dto.AttentionReason = WhatsAppAiDiagnosticsMapper.SanitizeTechnicalDetail(dto.AttentionReason);
            return dto;
        }).ToArray();
        if (items.Length > 0)
        {
            commercialOrders ??= await GetInboxCommercialOrdersAsync(day, cancellationToken);
            await EnrichInboxLabelsAsync(items, commercialOrders, day, cancellationToken, reservedChatIds);
        }
        var last = items.LastOrDefault();
        var next = more && last is not null ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new InboxCursor(scope, last.IsPinned == true, last.LastMessageAt ?? last.CreatedAt, last.Id))) : null;
        return Ok(ApiResponse<WhatsAppConversationPageDto>.SuccessResponse(new(items, next, more)));
    }
}

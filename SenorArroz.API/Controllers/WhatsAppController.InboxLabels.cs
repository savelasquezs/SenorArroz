using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    private const string SupplierLabel = "supplier";
    private const string PendingLabel = "pending";
    private const string TakenLabel = "taken";
    private const string PaymentLabel = "payment_pending";
    private const string ReservationLabel = "reservation";
    private const string BranchLabelPrefix = "branch:";
    private const string CustomLabelPrefix = "custom:";
    private static readonly HashSet<string> InboxLabelColors =
        ["violet", "amber", "orange", "emerald", "blue", "teal", "rose", "slate"];
    private static readonly WhatsAppInboxLabelDto[] FixedLabels =
    [
        new(SupplierLabel, "Proveedor", true),
        new(PendingLabel, "Pendiente", true),
        new(TakenLabel, "Tomado", false),
        new(PaymentLabel, "Pendiente de pago", true),
        new(ReservationLabel, "Reserva", false),
    ];

    private sealed class InboxLabelState
    {
        public required WhatsAppConversation Conversation { get; init; }
        public bool Pending { get; init; }
        public bool Taken { get; init; }
        public int? RemoteBranchId { get; init; }
        public bool WithoutOrder { get; init; }
    }

    private DateTime InboxDayStart() => ColombiaTimeHelper.GetTodayStartInUtcFromUtc(_clock.UtcNow);

    private Task<IQueryable<Order>> GetInboxCommercialOrdersAsync(DateTime day, CancellationToken ct, bool includeReservations = true)
    {
        var end = day.AddDays(1);
        return GetAccessibleCommercialOrdersAsync(x =>
            (x.Order.PrepareAt ?? x.Order.CreatedAt) >= day && (x.Order.PrepareAt ?? x.Order.CreatedAt) < end
                && x.Order.Status != OrderStatus.Cancelled && x.Order.Status != OrderStatus.AwaitingPayment
            || includeReservations && x.IsPendingReservation, ct);
    }

    private IQueryable<WhatsAppConversation> ScopedInbox(IQueryable<WhatsAppConversation> query, int? branchId, bool unroutedOnly)
    {
        if (branchId.HasValue) query = query.Where(x => x.ChannelSettingId == null
            ? x.BranchId == branchId : x.OperationalBranchId == branchId);
        return unroutedOnly ? query.Where(x => x.ChannelSettingId != null && x.OperationalBranchId == null) : query;
    }

    private sealed record ReservationIdentity(
        int Id, bool Active, string? UserId, string? Username, string? Phone1, string? Phone2, List<string> Phones);

    private static IQueryable<ReservationIdentity> ReservationIdentities(IQueryable<Customer> customers) =>
        customers.Select(c => new ReservationIdentity(c.Id, c.Active, c.WhatsAppUserId, c.WhatsAppUsername, c.Phone1, c.Phone2,
            c.Phones.Where(p => p.Active).Select(p => p.PhoneNormalized).ToList()));

    private static string[] ReservationIdentityKeys(IEnumerable<string?> keys) =>
        keys.OfType<string>().Distinct().ToArray();

    private static ReservationIdentity? UniqueReservationIdentity(IEnumerable<ReservationIdentity> matches)
    {
        var distinct = matches.DistinctBy(c => c.Id).Take(2).ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    private async Task<HashSet<int>> PendingReservationChatIdsAsync(
        IQueryable<WhatsAppConversation> chats, IQueryable<Order> commercialOrders, CancellationToken ct,
        IReadOnlyList<WhatsAppConversationDto>? page = null)
    {
        var reservations = await CommercialOrderReservationStates(commercialOrders).Where(x => x.IsPendingReservation)
            .Select(x => new { x.Order.Id, x.Order.WhatsAppConversationId, x.Order.CustomerId }).ToListAsync(ct);
        if (reservations.Count == 0) return [];

        var orderIds = reservations.Select(o => o.Id).ToArray();
        var result = reservations.Where(o => o.WhatsAppConversationId.HasValue)
            .Select(o => o.WhatsAppConversationId!.Value).ToHashSet();
        var sessionChats = await _db.WhatsAppCommerceSessions.AsNoTracking()
            .Where(s => s.OrderId.HasValue && orderIds.Contains(s.OrderId.Value))
            .Select(s => s.ConversationId).Distinct().ToListAsync(ct);
        result.UnionWith(sessionChats);

        var reservedCustomerIds = reservations.Where(o => o.CustomerId.HasValue).Select(o => o.CustomerId!.Value).Distinct().ToArray();
        if (reservedCustomerIds.Length == 0) return result;

        if (page is not null && page.All(chat => chat.CustomerId.HasValue || result.Contains(chat.Id)))
        {
            result.UnionWith(page.Where(chat => chat.CustomerId.HasValue && reservedCustomerIds.Contains(chat.CustomerId.Value))
                .Select(chat => chat.Id));
            return result;
        }
        var customers = _db.Customers.AsNoTracking().Where(c => c.TenantId == TenantId);
        var reserved = await ReservationIdentities(customers.Where(c => c.Active && reservedCustomerIds.Contains(c.Id))).ToListAsync(ct);
        var reservedUsers = ReservationIdentityKeys(reserved.Select(c => c.UserId));
        var reservedNames = ReservationIdentityKeys(reserved.Select(c => c.Username));
        var reservedPhones = ReservationIdentityKeys(reserved.SelectMany(c => c.Phones.Cast<string?>().Append(c.Phone1).Append(c.Phone2)));

        var matchingChats = await (from chat in chats
            let phone = chat.PhoneNumber != null && chat.PhoneNumber.StartsWith("+") ? chat.PhoneNumber.Substring(1) : chat.PhoneNumber
            let mobile = phone != null && phone.Length == 12 && phone.StartsWith("57") ? phone.Substring(2) : phone
            let mobileEligible = chat.WhatsAppUserId == null && mobile != null && mobile.Length == 10 && mobile.StartsWith("3")
            where (chat.CustomerId.HasValue && reservedCustomerIds.Contains(chat.CustomerId.Value))
                || (!chat.CustomerId.HasValue &&
                    ((chat.WhatsAppUserId != null && reservedUsers.Contains(chat.WhatsAppUserId))
                    || (mobileEligible && (reservedPhones.Contains(mobile!) || reservedPhones.Contains(phone!)))
                    || (phone == null && chat.WhatsAppUsername != null && reservedNames.Contains(chat.WhatsAppUsername))))
            select new { chat.Id, chat.CustomerId, chat.WhatsAppUserId, chat.WhatsAppUsername, Phone = phone, Mobile = mobile, MobileEligible = mobileEligible })
            .ToListAsync(ct);
        result.UnionWith(matchingChats.Where(chat => chat.CustomerId.HasValue).Select(chat => chat.Id));
        var unresolved = matchingChats.Where(chat => !result.Contains(chat.Id)).ToArray();
        if (unresolved.Length == 0) return result;

        var userKeys = ReservationIdentityKeys(unresolved.Select(chat => chat.WhatsAppUserId));
        var usernameKeys = ReservationIdentityKeys(unresolved.Where(chat => chat.Phone == null).Select(chat => chat.WhatsAppUsername));
        var mobileChats = unresolved.Where(chat => chat.MobileEligible).ToArray();
        var mobiles = ReservationIdentityKeys(mobileChats.Select(chat => chat.Mobile));
        var phoneKeys = ReservationIdentityKeys(mobileChats.SelectMany(chat => new[] { chat.Phone, chat.Mobile }));
        var candidates = await ReservationIdentities(customers.Where(c =>
            (c.WhatsAppUserId != null && userKeys.Contains(c.WhatsAppUserId)) || (c.Active &&
                ((c.WhatsAppUsername != null && usernameKeys.Contains(c.WhatsAppUsername))
                || (c.Phone1 != null && phoneKeys.Contains(c.Phone1))
                || (c.Phone2 != null && phoneKeys.Contains(c.Phone2))
                || c.Phones.Any(p => p.Active && mobiles.Contains(p.PhoneNormalized)))))).ToListAsync(ct);
        var users = candidates.ToLookup(c => c.UserId);
        var active = candidates.Where(c => c.Active).ToArray();
        var usernames = active.ToLookup(c => c.Username);
        var normalizedPhones = active.SelectMany(c => c.Phones.Select(phone => (phone, c))).ToLookup(pair => pair.phone, pair => pair.c);
        var legacyPhones = active.SelectMany(c => new[] { (c.Phone1, c), (c.Phone2, c) }).ToLookup(pair => pair.Item1, pair => pair.c);
        var reservedIds = reservedCustomerIds.ToHashSet();

        foreach (var chat in unresolved)
        {
            var customer = chat.WhatsAppUserId == null ? null : UniqueReservationIdentity(users[chat.WhatsAppUserId].Where(c => c.Active));
            if (customer is null && chat.MobileEligible)
                customer = UniqueReservationIdentity(normalizedPhones[chat.Mobile!]
                    .Concat(legacyPhones[chat.Mobile]).Concat(legacyPhones[chat.Phone]));
            if (customer is null && chat.Phone == null && chat.WhatsAppUsername != null)
            {
                var byUsername = UniqueReservationIdentity(usernames[chat.WhatsAppUsername]);
                if (byUsername is not null
                    && (byUsername.UserId?.Trim(' ') is null or "" || byUsername.UserId == chat.WhatsAppUserId)
                    && (chat.WhatsAppUserId == null || users[chat.WhatsAppUserId].All(c => c.Id == byUsername.Id)))
                    customer = byUsername;
            }
            if (customer is not null && reservedIds.Contains(customer.Id)) result.Add(chat.Id);
        }
        return result;
    }

    private IQueryable<InboxLabelState> InboxLabelStates(IQueryable<WhatsAppConversation> query,
        IQueryable<Order> commercialOrders, DateTime start)
    {
        var end = start.AddDays(1);
        var orders = _db.Orders.AsNoTracking().Where(x => x.WhatsAppConversationId != null
            && x.Status != OrderStatus.Cancelled && x.Status != OrderStatus.AwaitingPayment);
        var todayOrders = commercialOrders.Where(x => x.Status != OrderStatus.Cancelled && x.Status != OrderStatus.AwaitingPayment
            && (x.PrepareAt ?? x.CreatedAt) >= start && (x.PrepareAt ?? x.CreatedAt) < end);
        var lastOrderByChat = todayOrders.Where(x => x.WhatsAppConversationId.HasValue)
            .GroupBy(x => x.WhatsAppConversationId)
            .Select(group => new { Id = group.Key, Date = group.Max(x => x.PrepareAt ?? (DateTime?)x.CreatedAt) });
        var lastOrderByCustomer = todayOrders.Where(x => x.CustomerId.HasValue)
            .GroupBy(x => x.CustomerId)
            .Select(group => new { Id = group.Key, Date = group.Max(x => x.PrepareAt ?? (DateTime?)x.CreatedAt) });
        return from chat in query
               join chatOrder in lastOrderByChat on (int?)chat.Id equals chatOrder.Id into chatOrders
               from chatOrder in chatOrders.DefaultIfEmpty()
               join customerOrder in lastOrderByCustomer on chat.CustomerId equals customerOrder.Id into customerOrders
               from customerOrder in customerOrders.DefaultIfEmpty()
               let branch = chat.ChannelSettingId == null ? chat.BranchId : chat.OperationalBranchId ?? 0
               let cutoff = _db.WhatsAppInboxTakenResets.Where(x => x.ScopeBranchId == branch)
                   .Select(x => (DateTime?)x.ClearedBefore).FirstOrDefault() ?? DateTime.UnixEpoch
               from latest in _db.WhatsAppCommerceSessions.Where(x => x.ConversationId == chat.Id)
                   .OrderByDescending(x => x.Id).Take(1).Select(x => new
                   {
                       Id = (int?)x.Id, x.Status, x.CommercialStatus, x.CompletedAt, x.CreatedAt, x.UpdatedAt, x.BranchId
                   }).DefaultIfEmpty()
               let inbound = chat.LastCustomerMessageAt ?? _db.WhatsAppMessages.Where(x =>
                   x.ConversationId == chat.Id && x.Direction == WhatsAppMessageDirection.Inbound && !x.IsHistorical)
                   .Max(x => (DateTime?)x.Timestamp)
               let pending = chat.PendingOrderMarkedAt != null && !orders.Any(x =>
                   x.WhatsAppConversationId == chat.Id && x.CreatedAt >= chat.PendingOrderMarkedAt)
               let hasOrderToday = chatOrder.Date.HasValue && chatOrder.Date >= cutoff
                   || customerOrder.Date.HasValue && customerOrder.Date >= cutoff
               let destination = latest.Id.HasValue && latest.Status == "active" && latest.BranchId > 0
                   ? latest.BranchId
                   : orders.Where(x => x.WhatsAppConversationId == chat.Id).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                       .Select(x => (int?)x.BranchId).FirstOrDefault()
               let unresolvedMark = pending && (!latest.Id.HasValue || latest.CommercialStatus != "no_sale" || chat.PendingOrderMarkedAt > latest.CompletedAt)
               select new InboxLabelState
               {
                   Conversation = chat,
                   Pending = unresolvedMark,
                   Taken = hasOrderToday,
                   RemoteBranchId = branch > 0 && destination != branch ? destination : null,
                   WithoutOrder = (chat.Status == WhatsAppConversationStatus.Open || chat.Status == WhatsAppConversationStatus.Pending)
                   && chat.AttentionMode != WhatsAppAttentionMode.Closed && !chat.IsSupplier
                   && !hasOrderToday
                   && ((inbound >= start && inbound < end && (!latest.Id.HasValue || latest.CommercialStatus != "no_sale" || inbound > latest.CompletedAt))
                       || (latest.Id.HasValue && latest.Status == "active" && (latest.CreatedAt >= start || latest.UpdatedAt >= start))
                       || unresolvedMark)
               };
    }

    private async Task EnrichInboxLabelsAsync(IReadOnlyList<WhatsAppConversationDto> conversations, IQueryable<Order> commercialOrders,
        DateTime day, CancellationToken ct, HashSet<int>? reservedChatIds = null)
    {
        if (conversations.Count == 0) return;
        await WhatsAppOperationalContacts.EnrichAsync(_db, TenantId, conversations, ct, _clock.UtcNow);
        var ids = conversations.Select(x => x.Id).ToArray();
        var chats = _db.WhatsAppConversations.AsNoTracking().Where(x => ids.Contains(x.Id));
        reservedChatIds ??= await PendingReservationChatIdsAsync(chats, commercialOrders, ct, conversations);
        var labels = await InboxLabelStates(chats, commercialOrders, day)
            .Select(x => new
            {
                x.Conversation.Id, x.Conversation.IsSupplier, x.Pending, x.Taken, x.Conversation.IsPaymentPending, x.RemoteBranchId,
                CustomLabelIds = _db.WhatsAppConversationLabels.Where(y => y.ConversationId == x.Conversation.Id)
                    .OrderBy(y => y.LabelId).Select(y => y.LabelId).ToList()
            })
            .ToDictionaryAsync(x => x.Id, ct);
        foreach (var conversation in conversations)
        {
            if (!labels.TryGetValue(conversation.Id, out var entry)) continue;
            var values = new List<string>(6);
            if (reservedChatIds.Contains(conversation.Id)) values.Add(ReservationLabel);
            if (entry.IsSupplier) values.Add(SupplierLabel);
            if (entry.Pending) values.Add(PendingLabel);
            if (entry.Taken) values.Add(TakenLabel);
            if (entry.IsPaymentPending) values.Add(PaymentLabel);
            if (entry.RemoteBranchId is int branchId) values.Add($"{BranchLabelPrefix}{branchId}");
            values.AddRange(entry.CustomLabelIds.Select(id => $"{CustomLabelPrefix}{id}"));
            conversation.Labels = values;
        }
    }

    [HttpGet("labels")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> GetInboxLabels(CancellationToken ct)
    {
        var branches = await _db.Branches.AsNoTracking().OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        var custom = await _db.WhatsAppInboxLabels.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct);
        return Ok(ApiResponse<IReadOnlyList<WhatsAppInboxLabelDto>>.SuccessResponse(
            FixedLabels.Concat(branches.Select(x => new WhatsAppInboxLabelDto($"{BranchLabelPrefix}{x.Id}", x.Name, false)))
                .Concat(custom.Select(ToInboxLabelDto)).ToArray()));
    }

    [HttpPost("labels")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public Task<IActionResult> CreateInboxLabel([FromBody] WhatsAppInboxLabelDefinitionDto request, CancellationToken ct) =>
        SaveInboxLabelAsync(null, request, ct);

    [HttpPut("labels/{key}")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> UpdateInboxLabel(string key, [FromBody] WhatsAppInboxLabelDefinitionDto request, CancellationToken ct)
    {
        if (!TryGetCustomLabelId(key, out var id)) return NotFound();
        var label = await _db.WhatsAppInboxLabels.SingleOrDefaultAsync(x => x.Id == id, ct);
        return label is null ? NotFound() : await SaveInboxLabelAsync(label, request, ct);
    }

    [HttpDelete("labels/{key}")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> DeleteInboxLabel(string key, CancellationToken ct)
    {
        if (!TryGetCustomLabelId(key, out var id)) return NotFound();
        var label = await _db.WhatsAppInboxLabels.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (label is null) return NotFound();
        _db.WhatsAppInboxLabels.Remove(label);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return NotFound(); }
        await PublishInboxChangeAsync(() => _whatsAppNotificationService.NotifyInboxLabelCatalogChangedAsync(ct));
        return NoContent();
    }

    private async Task<IActionResult> SaveInboxLabelAsync(WhatsAppInboxLabel? existing, WhatsAppInboxLabelDefinitionDto request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (name is null || name.Length is < 1 or > 40 || name.Any(char.IsControl))
            return BadRequest(ApiResponse<object>.ErrorResponse("Escribe un nombre de entre 1 y 40 caracteres."));
        name = name.Normalize();
        var normalized = name.ToUpperInvariant();
        if (name.Length > 40 || normalized.Length > 40)
            return BadRequest(ApiResponse<object>.ErrorResponse("Escribe un nombre de entre 1 y 40 caracteres."));
        if (request.Color is not { } color || !InboxLabelColors.Contains(color))
            return BadRequest(ApiResponse<object>.ErrorResponse("Elige un color de la paleta."));
        var id = existing?.Id ?? 0;
        if (FixedLabels.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            || await _db.WhatsAppInboxLabels.AnyAsync(x => x.NormalizedName == normalized && x.Id != id, ct))
            return DuplicateInboxLabelName();

        var label = existing ?? new WhatsAppInboxLabel { TenantId = TenantId };
        label.Name = name;
        label.NormalizedName = normalized;
        label.Color = color;
        if (existing is null) _db.WhatsAppInboxLabels.Add(label);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return NotFound(); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_whatsapp_inbox_label_name" })
        {
            return DuplicateInboxLabelName();
        }

        await PublishInboxChangeAsync(() => _whatsAppNotificationService.NotifyInboxLabelCatalogChangedAsync(ct));
        return Ok(ApiResponse<WhatsAppInboxLabelDto>.SuccessResponse(ToInboxLabelDto(label)));
    }

    private IActionResult DuplicateInboxLabelName() =>
        Conflict(ApiResponse<object>.ErrorResponse("Ya existe una etiqueta con ese nombre."));

    private static WhatsAppInboxLabelDto ToInboxLabelDto(WhatsAppInboxLabel label) =>
        new($"{CustomLabelPrefix}{label.Id}", label.Name, true, label.Color, true);

    private static bool TryGetCustomLabelId(string key, out int id)
    {
        id = 0;
        return key.StartsWith(CustomLabelPrefix, StringComparison.Ordinal)
            && int.TryParse(key.AsSpan(CustomLabelPrefix.Length), out id) && id > 0;
    }

    [HttpGet("inbox-summary")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> GetInboxSummary([FromQuery] int? branchId, [FromQuery] bool unroutedOnly, CancellationToken ct)
    {
        if (branchId.HasValue && !Roles.IsSuperadmin(_currentUser.Role) && branchId != _currentUser.BranchId) return Forbid();
        var scoped = ScopedInbox(GetAccessibleConversationsQuery(), branchId, unroutedOnly)
            .Where(x => x.Status != WhatsAppConversationStatus.Archived
                && (x.UnreadCount > 0 || x.AttentionMode != WhatsAppAttentionMode.Closed));
        var actorId = _currentUser.Id;
        var day = InboxDayStart();
        var commercialOrders = await GetInboxCommercialOrdersAsync(day, ct, includeReservations: false);
        var counts = await InboxLabelStates(scoped, commercialOrders, day)
            .GroupBy(x => x.Conversation.AttentionMode == WhatsAppAttentionMode.Closed ? "closed"
                : x.Conversation.AssignedUserId == null ? "free"
                : x.Conversation.AssignedUserId == actorId ? "mine" : "team")
            .Select(x => new { x.Key, Pending = x.Count(y => y.WithoutOrder), Unread = x.Count(y => y.Conversation.UnreadCount > 0) })
            .ToDictionaryAsync(x => x.Key, x => new WhatsAppInboxTabCountsDto(x.Pending, x.Unread), ct);
        foreach (var key in new[] { "free", "mine", "team", "closed" }) counts.TryAdd(key, new(0, 0));
        return Ok(ApiResponse<Dictionary<string, WhatsAppInboxTabCountsDto>>.SuccessResponse(counts));
    }

    [HttpPut("conversations/{conversationId:int}/labels/{key}")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> SetInboxLabel(int conversationId, string key, [FromBody] WhatsAppInboxLabelWriteDto request, CancellationToken ct)
    {
        var custom = TryGetCustomLabelId(key, out var labelId);
        if (!custom && key is not (SupplierLabel or PendingLabel or PaymentLabel))
            return BadRequest(ApiResponse<object>.ErrorResponse("La etiqueta es automática o no existe."));
        await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        await WhatsAppCommercialDraft.LockAsync(_db, TenantId, conversationId, ct);
        if (!await GetAccessibleConversationsQuery().AnyAsync(x => x.Id == conversationId, ct)) return NotFound();
        var chat = await _db.WhatsAppConversations.SingleAsync(x => x.Id == conversationId, ct);
        if (Roles.IsCashier(_currentUser.Role) && (chat.AttentionMode == WhatsAppAttentionMode.Closed
            || chat.AssignedUserId is int assigned && assigned != _currentUser.Id)) return Forbid();
        var day = InboxDayStart();
        var commercialOrders = await GetInboxCommercialOrdersAsync(day, ct);
        if (custom)
        {
            if (!await _db.WhatsAppInboxLabels.AnyAsync(x => x.Id == labelId, ct)) return NotFound();
            var assignment = await _db.WhatsAppConversationLabels.SingleOrDefaultAsync(x =>
                x.ConversationId == conversationId && x.LabelId == labelId, ct);
            if (request.Applied && assignment is null)
                _db.WhatsAppConversationLabels.Add(new() { TenantId = TenantId, ConversationId = conversationId, LabelId = labelId });
            if (!request.Applied && assignment is not null) _db.WhatsAppConversationLabels.Remove(assignment);
        }
        if (key == SupplierLabel) chat.IsSupplier = request.Applied;
        if (key == PaymentLabel) chat.IsPaymentPending = request.Applied;
        if (key == PendingLabel)
        {
            if (!request.Applied) chat.PendingOrderMarkedAt = null;
            else if (!await InboxLabelStates(_db.WhatsAppConversations.Where(x => x.Id == conversationId), commercialOrders, day)
                .Select(x => x.Pending).SingleAsync(ct))
                chat.PendingOrderMarkedAt = _clock.UtcNow;
        }
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) when (custom) { return NotFound(); }
        catch (DbUpdateException error) when (custom && error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.ForeignKeyViolation, ConstraintName: "fk_whatsapp_conversation_label_definition" })
        {
            return NotFound();
        }
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
            await transaction.DisposeAsync();
        }
        var dto = ToConversationDto(chat);
        await EnrichInboxLabelsAsync([dto], commercialOrders, day, ct);
        await PublishInboxChangeAsync(() => _whatsAppNotificationService.NotifyInboxConversationChangedAsync(chat.Id, ct));
        return Ok(ApiResponse<IReadOnlyList<string>>.SuccessResponse(dto.Labels ?? []));
    }

    [HttpPost("labels/taken/reset")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> ResetInboxTaken([FromBody] WhatsAppInboxTakenResetDto request, CancellationToken ct)
    {
        var superadmin = Roles.IsSuperadmin(_currentUser.Role);
        if (request.UnroutedOnly && (!superadmin || request.BranchId.HasValue)) return Forbid();
        var branchId = request.BranchId ?? (superadmin ? null : _currentUser.BranchId);
        if (!request.UnroutedOnly && (!branchId.HasValue || branchId <= 0))
            return BadRequest(ApiResponse<object>.ErrorResponse("Selecciona una sucursal para limpiar «Tomado»."));
        if (branchId.HasValue && !superadmin && branchId != _currentUser.BranchId) return Forbid();
        if (branchId.HasValue && !await _db.Branches.AnyAsync(x => x.Id == branchId && x.IsActive, ct)) return NotFound();
        var scopeBranch = branchId.GetValueOrDefault();
        var cutoff = InboxDayStart();
        if (_db.Database.IsRelational())
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO whatsapp_inbox_taken_reset (tenant_id, scope_branch_id, cleared_before)
                VALUES ({TenantId}, {scopeBranch}, {cutoff})
                ON CONFLICT (tenant_id, scope_branch_id) DO UPDATE SET cleared_before = EXCLUDED.cleared_before, updated_at = now()
                WHERE whatsapp_inbox_taken_reset.cleared_before < EXCLUDED.cleared_before
                """, ct);
        else
        {
            var reset = await _db.WhatsAppInboxTakenResets.SingleOrDefaultAsync(x => x.ScopeBranchId == scopeBranch, ct);
            if (reset is null) _db.WhatsAppInboxTakenResets.Add(new() { ScopeBranchId = scopeBranch, ClearedBefore = cutoff });
            else if (reset.ClearedBefore < cutoff) reset.ClearedBefore = cutoff;
            await _db.SaveChangesAsync(ct);
        }
        await PublishInboxChangeAsync(() => _whatsAppNotificationService.NotifyInboxScopeChangedAsync(scopeBranch, ct));
        return Ok(ApiResponse<object>.SuccessResponse(new { clearedBefore = cutoff }));
    }

    private async Task PublishInboxChangeAsync(Func<Task> publish)
    {
        try { await publish(); }
        catch (Exception error) { _logger.LogWarning(error, "WhatsApp inbox update could not be published."); }
    }
}

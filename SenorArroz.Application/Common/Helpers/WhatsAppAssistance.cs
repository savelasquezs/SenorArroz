using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Common.Helpers;

public static class WhatsAppAssistance
{
    public const int DefaultSurcharge = 4000;

    public static async Task LockAsync(IApplicationDbContext db, int tenantId, CancellationToken ct, bool exclusive = false)
    {
        if (db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return;
        if (exclusive) await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({tenantId}, {-1})", ct);
        else await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock_shared({tenantId}, {-1})", ct);
    }

    public static IQueryable<WhatsAppBranchAssistance> Active(IApplicationDbContext db, int tenantId) =>
        db.WhatsAppBranchAssistances.AsNoTracking().Where(x => x.TenantId == tenantId && x.Status == "active");

    public static IQueryable<WhatsAppConversation> BranchInbox(IApplicationDbContext db, int tenantId, int branchId)
    {
        var lines = db.WhatsAppBranchSettings.AsNoTracking().Where(x => x.TenantId == tenantId && x.IsActive && x.IsVerified);
        var active = Active(db, tenantId);
        return db.WhatsAppConversations.AsNoTracking().Where(c => c.TenantId == tenantId && c.ChannelSettingId == null
            && lines.Any(l => l.BranchId == c.BranchId && (c.BranchLineId == null ? !l.CoexistenceEnabled : l.Id == c.BranchLineId)
                && (l.BranchId == branchId && !active.Any(a => a.BranchLineId == l.Id && a.ReceiverDispatches)
                    || active.Any(a => a.BranchLineId == l.Id && a.ReceivingBranchId == branchId))));
    }

    public sealed class IncomingLine
    {
        public int AgreementId { get; init; }
        public int LineId { get; init; }
        public int BranchId { get; init; }
        public bool CoexistenceEnabled { get; init; }
    }

    public static IQueryable<IncomingLine> IncomingLines(IApplicationDbContext db, int tenantId, int receivingBranchId) =>
        from agreement in Active(db, tenantId)
        where agreement.ReceivingBranchId == receivingBranchId
        join line in db.WhatsAppBranchSettings on agreement.BranchLineId equals line.Id
        where line.TenantId == tenantId && line.BranchId == agreement.SourceBranchId && line.IsActive && line.IsVerified
        select new IncomingLine
        {
            AgreementId = agreement.Id,
            LineId = line.Id,
            BranchId = line.BranchId,
            CoexistenceEnabled = line.CoexistenceEnabled
        };

    private static IQueryable<WhatsAppConversation> AssistedChats(IApplicationDbContext db, int tenantId, int receivingBranchId,
        int[]? agreementIds)
    {
        var lines = IncomingLines(db, tenantId, receivingBranchId);
        if (agreementIds is not null)
            lines = lines.Where(line => agreementIds.Contains(line.AgreementId));

        return from line in lines
               join chat in db.WhatsAppConversations on line.BranchId equals chat.BranchId
               where chat.TenantId == tenantId && chat.ChannelSettingId == null
                   && (chat.BranchLineId == line.LineId || chat.BranchLineId == null && !line.CoexistenceEnabled)
               select chat;
    }

    public static IQueryable<Order> AccessibleOrders(IApplicationDbContext db, int tenantId, int receivingBranchId)
    {
        var sharedChats = AssistedChats(db, tenantId, receivingBranchId, null);
        var sharedSessions = from chat in sharedChats
                             join session in db.WhatsAppCommerceSessions on chat.Id equals session.ConversationId
                             where session.TenantId == tenantId
                             select new { session.OrderId, chat.BranchId };

        return db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.BranchId != receivingBranchId
            && (order.WhatsAppConversationId != null
                && sharedChats.Any(chat => chat.BranchId == order.BranchId && chat.Id == order.WhatsAppConversationId)
                || order.WhatsAppConversationId == null
                && sharedSessions.Any(session => session.BranchId == order.BranchId && session.OrderId == order.Id)));
    }

    public static async Task<IQueryable<int>> CustomerHistoryOrderIdsAsync(IApplicationDbContext db, int tenantId,
        int workspace, int userId, int customerId, CancellationToken ct)
    {
        var chats = await BranchInbox(db, tenantId, workspace)
            .Where(chat => chat.CustomerId == customerId && chat.AssignedUserId == userId
                && chat.AttentionMode == WhatsAppAttentionMode.Human)
            .ToListAsync(ct);
        var agreements = new HashSet<int>();
        foreach (var chat in chats)
        {
            int? markedSource = null;
            if (chat.BranchId == workspace)
            {
                var session = await db.WhatsAppCommerceSessions.AsNoTracking().Where(s => s.ConversationId == chat.Id)
                    .OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
                if (session is not { Status: "active" }) continue;
                var draft = WhatsAppCommercialDraft.Read(session);
                if (draft.CustomerId != customerId || draft.WhatsAppAssistanceSourceBranchId is null) continue;
                markedSource = draft.WhatsAppAssistanceSourceBranchId;
            }

            try
            {
                var route = await ResolveAsync(db, chat, workspace, markedSource, ct);
                if (route is not null) agreements.Add(route.AgreementId);
            }
            catch (BusinessException)
            {
                continue;
            }
        }

        var orders = db.Orders.AsNoTracking();
        if (agreements.Count == 0) return orders.Where(_ => false).Select(order => order.Id);
        var agreementIds = agreements.ToArray();
        var sourceBranches = IncomingLines(db, tenantId, workspace)
            .Where(line => agreementIds.Contains(line.AgreementId)).Select(line => line.BranchId);
        return orders.Where(order => order.TenantId == tenantId && order.CustomerId == customerId
            && sourceBranches.Contains(order.BranchId)).Select(order => order.Id);
    }

    public static IQueryable<int> AccessibleOrderIds(IApplicationDbContext db, IQueryable<Order> candidates,
        int tenantId, int receivingBranchId, int[] agreementIds)
    {
        var chats = AssistedChats(db, tenantId, receivingBranchId, agreementIds);
        var orders = candidates.Where(o => o.TenantId == tenantId && o.BranchId != receivingBranchId);
        var direct = from order in orders
                     join chat in chats on new { Id = order.WhatsAppConversationId, order.BranchId }
                         equals new { Id = (int?)chat.Id, chat.BranchId }
                     select order.Id;
        var legacy = from order in orders.Where(o => o.WhatsAppConversationId == null)
                     join session in db.WhatsAppCommerceSessions.Where(s => s.TenantId == tenantId)
                         on (int?)order.Id equals session.OrderId
                     join chat in chats on new { Id = session.ConversationId, order.BranchId }
                         equals new { chat.Id, chat.BranchId }
                     select order.Id;
        return direct.Union(legacy);
    }

    public static async Task<int[]> BranchesForChatAsync(IApplicationDbContext db, WhatsAppConversation conversation, CancellationToken ct)
    {
        var lines = db.WhatsAppBranchSettings.AsNoTracking().ForConversation(conversation)
            .Where(x => x.TenantId == conversation.TenantId && x.IsActive && x.IsVerified);
        if (!await lines.AnyAsync(ct)) return [];
        var agreement = await Active(db, conversation.TenantId)
            .Where(x => x.SourceBranchId == conversation.BranchId && lines.Select(l => l.Id).Contains(x.BranchLineId))
            .Select(x => new { x.ReceivingBranchId, x.ReceiverDispatches }).SingleOrDefaultAsync(ct);
        return agreement switch
        {
            null => [conversation.BranchId],
            { ReceiverDispatches: true } => [agreement.ReceivingBranchId],
            _ => [conversation.BranchId, agreement.ReceivingBranchId]
        };
    }

    public static IQueryable<WhatsAppConversation> ForLine(IApplicationDbContext db, WhatsAppBranchSetting line) =>
        db.WhatsAppConversations.Where(c => c.TenantId == line.TenantId && c.BranchId == line.BranchId && c.ChannelSettingId == null
            && (c.BranchLineId == line.Id || c.BranchLineId == null && !line.CoexistenceEnabled));

    public sealed record Route(int AgreementId, int SourceBranchId, int DispatchBranchId, int Surcharge);

    public static async Task<Route?> ResolveAsync(IApplicationDbContext db, WhatsAppConversation conversation,
        int actorBranchId, int? markedSourceId, CancellationToken ct)
    {
        var active = Active(db, conversation.TenantId);
        WhatsAppBranchAssistance? agreement = null;
        if (conversation.ChannelSettingId is null)
        {
            var lineIds = db.WhatsAppBranchSettings.AsNoTracking().ForConversation(conversation)
                .Where(x => x.IsActive && x.IsVerified).Select(x => x.Id);
            agreement = await active.SingleOrDefaultAsync(x => x.SourceBranchId == conversation.BranchId && lineIds.Contains(x.BranchLineId), ct);
        }
        if (agreement is not null)
        {
            if (markedSourceId.HasValue || actorBranchId != agreement.ReceivingBranchId
                && (actorBranchId != agreement.SourceBranchId || agreement.ReceiverDispatches))
                throw new BusinessException("El acuerdo de atención cambió. Abre de nuevo la conversación y revisa el pedido.");
        }
        else if (markedSourceId is int sourceId)
        {
            if (conversation.ChannelSettingId is not null || actorBranchId != conversation.BranchId)
                throw new BusinessException("Selecciona el origen desde un chat de tu sucursal.");
            agreement = await active.SingleOrDefaultAsync(x => x.SourceBranchId == sourceId
                && x.ReceivingBranchId == actorBranchId && x.ReceiverDispatches
                && db.WhatsAppBranchSettings.Any(l => l.Id == x.BranchLineId && l.IsActive && l.IsVerified), ct);
            if (agreement is null) throw new BusinessException("La sucursal de origen ya no tiene apoyo con despacho activo.");
        }

        if (agreement is null) return null;
        return new Route(agreement.Id, agreement.SourceBranchId,
            agreement.ReceiverDispatches ? agreement.ReceivingBranchId : agreement.SourceBranchId,
            agreement.ReceiverDispatches ? agreement.DeliverySurcharge : 0);
    }

    public sealed record DeliveryPrice(int BaseFee, int Surcharge)
    {
        public int CourierFee => checked(BaseFee + Surcharge);
    }

    public static IQueryable<AddressBranch> CoveredAddresses(IApplicationDbContext db, int tenantId, int branchId) =>
        db.AddressBranches.AsNoTracking().Where(x => x.TenantId == tenantId && x.BranchId == branchId
            && x.Branch.IsActive && x.IsCovered && x.DeliveryFee >= 0);

    public static async Task<DeliveryPrice?> PriceAsync(IApplicationDbContext db, int tenantId,
        CreateOrderDto order, Route? route, CancellationToken ct)
    {
        if (route is null || route.SourceBranchId == route.DispatchBranchId || order.Type == OrderType.Onsite
            || order.AddressId is not int addressId) return null;

        var sourceFee = await CoveredAddresses(db, tenantId, route.SourceBranchId)
            .Where(x => x.AddressId == addressId && x.Address.CustomerId == order.CustomerId)
            .Select(x => (int?)x.DeliveryFee).SingleOrDefaultAsync(ct)
            ?? throw new BusinessException("Configura la tarifa habitual de esta dirección en la sucursal de origen.");
        if (order.OrderDetails.Sum(x => (long)x.UnitPrice * x.Quantity - x.Discount) < route.Surcharge)
            throw new BusinessException("El valor de los productos es insuficiente para compensar el adicional de domicilio.");
        return new(sourceFee, route.Surcharge);
    }

    public static async Task<int?> FullReceiverAsync(IApplicationDbContext db, int tenantId, int branchId, int lineId, CancellationToken ct) =>
        await Active(db, tenantId).Where(x => x.SourceBranchId == branchId && x.BranchLineId == lineId && x.ReceiverDispatches)
            .Select(x => (int?)x.ReceivingBranchId).SingleOrDefaultAsync(ct);
}

using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Kitchen;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Application.Features.Orders.Commands;

public class UpdateOrderHandler : IRequestHandler<UpdateOrderCommand, OrderDto>
{
    private const string ModSchedule = "schedule";
    private const string ModContent = "content";
    private const string ModMultiple = "multiple";
    private const string ScheduleKindReservation = "reservation";
    private const string ScheduleKindPrepareNow = "prepare_now";
    private const string ScheduleKindUpdated = "updated";

    private readonly IOrderRepository _orderRepository;
    private readonly IApplicationDbContext _db;
    private readonly IAddressRepository _addressRepository;
    private readonly IBankPaymentRepository _bankPaymentRepository;
    private readonly IReservationDepositRepository _reservationDepositRepository;
    private readonly IMapper _mapper;
    private readonly ICurrentUser _currentUser;
    private readonly IOrderBusinessRulesService _businessRules;
    private readonly IOrderNotificationService _notificationService;
    private readonly IOrderMutationContext? _mutationContext;
    private readonly IClock _clock;
    private readonly IInventoryService? _inventory;

    public UpdateOrderHandler(
        IOrderRepository orderRepository,
        IApplicationDbContext db,
        IAddressRepository addressRepository,
        IBankPaymentRepository bankPaymentRepository,
        IReservationDepositRepository reservationDepositRepository,
        IMapper mapper,
        ICurrentUser currentUser,
        IOrderBusinessRulesService businessRules,
        IOrderNotificationService notificationService,
        IClock clock,
        IInventoryService? inventory = null,
        IOrderMutationContext? mutationContext = null)
    {
        _orderRepository = orderRepository;
        _db = db;
        _addressRepository = addressRepository;
        _bankPaymentRepository = bankPaymentRepository;
        _reservationDepositRepository = reservationDepositRepository;
        _mapper = mapper;
        _currentUser = currentUser;
        _businessRules = businessRules;
        _notificationService = notificationService;
        _mutationContext = mutationContext;
        _clock = clock;
        _inventory = inventory;
    }

    public async Task<OrderDto> Handle(UpdateOrderCommand request, CancellationToken cancellationToken)
    {
        var existingOrder = await _orderRepository.GetByIdWithDetailsAsync(request.Id, cancellationToken);
        if (existingOrder == null)
            throw new BusinessException("Pedido no encontrado");

        // Validate branch access
        OrderAccessRules.EnsureAccess(existingOrder, _currentUser);

        // Validar si puede actualizar el pedido
        if (!_businessRules.CanUpdateOrder(existingOrder, _currentUser.Role))
            throw new BusinessException("No tienes permisos para modificar este pedido en su estado actual");

        var addressBranchId = existingOrder.WhatsAppAssistanceSourceBranchId ?? existingOrder.BranchId;
        var assistedDispatch = addressBranchId != existingOrder.BranchId;
        if (request.Order.DeliveryFee.HasValue)
        {
            if (request.Order.DeliveryFee.Value < 0)
                throw new BusinessException("La tarifa de domicilio no puede ser negativa");
            if (assistedDispatch && existingOrder.Type != OrderType.Onsite && request.Order.DeliveryFee != existingOrder.DeliveryFee
                && (!request.Order.AddressId.HasValue || request.Order.AddressId == existingOrder.AddressId))
                throw new BusinessException("La tarifa de este pedido incluye el ajuste de despacho confirmado en WhatsApp.");
            var type = request.Order.Type ?? existingOrder.Type;
            if (type != OrderType.Delivery && !(type == OrderType.Reservation
                && (request.Order.AddressId ?? existingOrder.AddressId).HasValue))
                throw new BusinessException("La tarifa solo aplica a pedidos con domicilio");
            if (Roles.IsCashier(_currentUser.Role)
                && request.Order.DeliveryFee != existingOrder.DeliveryFee
                && existingOrder.Status is OrderStatus.Delivered or OrderStatus.Cancelled or OrderStatus.AwaitingPayment)
                throw new BusinessException("El cajero solo puede cambiar el domicilio antes de entregar el pedido");
        }

        // Validar si puede modificar productos
        if (request.Order.OrderDetails != null && !_businessRules.CanUpdateOrderProducts(existingOrder, _currentUser.Role))
            throw new BusinessException("No tienes permisos para modificar los productos de este pedido");

        if (request.Order.DeleteReservationAssociatedPayments && existingOrder.Type == OrderType.Reservation)
            await DeleteReservationAssociatedPaymentsAsync(existingOrder, cancellationToken);

        var beforeReservedFor = existingOrder.ReservedFor;
        var beforePrepareAt = existingOrder.PrepareAt;
        var beforeNotes = existingOrder.Notes;
        var beforeType = existingOrder.Type;
        var beforeAddressId = existingOrder.AddressId;
        var beforeDeliveryFee = existingOrder.DeliveryFee;
        var beforeStatus = existingOrder.Status;

        IReadOnlyList<DetailSnap>? lineSnapshotBefore = null;
        if (request.Order.OrderDetails != null)
            lineSnapshotBefore = KitchenOrderModificationDiff.SnapshotFromOrder(existingOrder);

        // Validar prepare_at <= reserved_for cuando ambos tienen valor
        if (request.Order.PrepareAt.HasValue && request.Order.ReservedFor.HasValue
            && request.Order.PrepareAt.Value > request.Order.ReservedFor.Value)
        {
            throw new BusinessException("La hora de preparación no puede ser posterior a la hora de entrega");
        }

        // Validar distancia mínima de 40 min entre preparación y entrega
        if (request.Order.PrepareAt.HasValue && request.Order.ReservedFor.HasValue)
        {
            var diff = request.Order.ReservedFor.Value - request.Order.PrepareAt.Value;
            if (diff.TotalMinutes < 40)
            {
                throw new BusinessException("Debe haber al menos 40 minutos entre la hora de preparación y la hora de entrega");
            }
        }

        // Cambio automático a Reservation: si se pone reserved_for con valor futuro
        if (request.Order.ReservedFor.HasValue && request.Order.ReservedFor.Value > _clock.UtcNow)
        {
            existingOrder.Type = OrderType.Reservation;
        }

        // Únicamente las recogidas originadas desde otra sucursal necesitan un
        // nombre para identificar a la persona en el punto de entrega.
        // Los pedidos locales e históricos conservan su comportamiento previo.
        var isRemotePickup = existingOrder.OriginBranchId.HasValue
            && existingOrder.OriginBranchId.Value != existingOrder.BranchId;
        var becomesOnsite = existingOrder.Type != OrderType.Onsite && request.Order.Type == OrderType.Onsite;
        var editsOnsiteName = existingOrder.Type == OrderType.Onsite && request.Order.GuestName is not null;
        if (isRemotePickup && (becomesOnsite || editsOnsiteName)
            && string.IsNullOrWhiteSpace(request.Order.GuestName ?? existingOrder.GuestName))
            throw new BusinessException("Los pedidos para recoger en otra sucursal requieren el nombre de quien recoge");

        // Apply scalar field mapping first (details are handled explicitly below)
        await ValidateManualBenefitAsync(request.Order, existingOrder, cancellationToken);
        _mapper.Map(request.Order, existingOrder);
        ApplyBenefitTrace(request.Order, existingOrder);

        if (request.Order.OrderDetails != null)
        {
            if (!request.Order.OrderDetails.Any())
            {
                throw new BusinessException("El pedido debe tener al menos un producto. Si es el último, cancela el pedido.");
            }

            var incomingById = request.Order.OrderDetails
                .Where(d => d.Id > 0)
                .ToDictionary(d => d.Id);

            var detailsToRemove = existingOrder.OrderDetails
                .Where(d => d.Id > 0 && !incomingById.ContainsKey(d.Id))
                .ToList();

            foreach (var detailToRemove in detailsToRemove)
            {
                existingOrder.OrderDetails.Remove(detailToRemove);
            }

            foreach (var incoming in request.Order.OrderDetails)
            {
                var lineSubtotal = incoming.Quantity * incoming.UnitPrice - incoming.Discount;
                if (incoming.Id > 0)
                {
                    var existingDetail = existingOrder.OrderDetails.FirstOrDefault(d => d.Id == incoming.Id);
                    if (existingDetail == null)
                    {
                        continue;
                    }

                    existingDetail.ProductId = incoming.ProductId;
                    existingDetail.Quantity = incoming.Quantity;
                    existingDetail.UnitPrice = incoming.UnitPrice;
                    existingDetail.Discount = incoming.Discount;
                    existingDetail.Notes = incoming.Notes;
                    existingDetail.Subtotal = lineSubtotal;
                }
                else
                {
                    existingOrder.OrderDetails.Add(new Domain.Entities.OrderDetail
                    {
                        ProductId = incoming.ProductId,
                        Quantity = incoming.Quantity,
                        UnitPrice = incoming.UnitPrice,
                        Discount = incoming.Discount,
                        Notes = incoming.Notes,
                        Subtotal = lineSubtotal
                    });
                }
            }
        }

        // Recalcular prepare_at solo si en esta petición se envió reserved_for y no prepare_at (evita pisar horarios al cambiar solo el tipo)
        if (request.Order.ReservedFor is { } rfFromRequest && !request.Order.PrepareAt.HasValue)
        {
            existingOrder.PrepareAt = rfFromRequest.AddHours(-1);
        }

        // Handle order type changes - clear delivery fields when changing to Onsite
        if (request.Order.Type.HasValue)
        {
            if (request.Order.Type == OrderType.Onsite)
            {
                existingOrder.AddressId = null;
                existingOrder.DeliveryFee = null;
                existingOrder.DeliveryManId = null;
                existingOrder.WhatsAppAssistanceSurcharge = 0;
                existingOrder.FreeDeliveryRequested = false;
            }
        }

        // "Preparar ya" de una reserva: promover abonos bancarios de reserva a bank_payment
        // para que expected balance no cuente doble ni deje faltantes.
        if (beforeType == OrderType.Reservation
            && request.Order.Type is OrderType.Onsite or OrderType.Delivery
            && request.Order.PrepareAt.HasValue
            && !request.Order.ReservedFor.HasValue)
        {
            await PromoteReservationDepositsToBankPaymentsAsync(existingOrder.Id, cancellationToken);
        }

        // The destination remains immutable. Validate customer/address within the tenant and use its service tariff.
        if (request.Order.CustomerId.HasValue && !await _db.Customers.AsNoTracking().AnyAsync(
            c => c.Id == existingOrder.CustomerId && c.TenantId == existingOrder.TenantId, cancellationToken))
            throw new BusinessException("El cliente no pertenece al restaurante actual");
        var addsAssistedDelivery = assistedDispatch && existingOrder.Type != OrderType.Onsite
            && existingOrder.AddressId.HasValue && (beforeType == OrderType.Onsite || !beforeAddressId.HasValue);
        if (addsAssistedDelivery || (request.Order.AddressId.HasValue && existingOrder.Type != OrderType.Onsite))
        {
            var service = await _db.AddressBranches.AsNoTracking().SingleOrDefaultAsync(a =>
                a.AddressId == existingOrder.AddressId && a.BranchId == addressBranchId
                && a.TenantId == existingOrder.TenantId && a.Address.CustomerId == existingOrder.CustomerId, cancellationToken);
            if (service is null || !service.IsCovered)
                throw new BusinessException("La dirección no está cubierta por la sucursal que fija la tarifa del pedido");
            if (addsAssistedDelivery)
            {
                existingOrder.WhatsAppAssistanceSurcharge = await WhatsAppAssistance.Active(_db, existingOrder.TenantId)
                    .Where(a => a.SourceBranchId == addressBranchId && a.ReceivingBranchId == existingOrder.BranchId && a.ReceiverDispatches)
                    .Select(a => a.DeliverySurcharge).SingleOrDefaultAsync(cancellationToken);
            }
            if (assistedDispatch && (addsAssistedDelivery || beforeAddressId != existingOrder.AddressId))
                existingOrder.DeliveryFee = checked(service.DeliveryFee + existingOrder.WhatsAppAssistanceSurcharge);
            else if (!assistedDispatch && !request.Order.DeliveryFee.HasValue)
                existingOrder.DeliveryFee = service.DeliveryFee;
        }

        var scheduleChanged = !NullableUtcInstantEquals(beforeReservedFor, existingOrder.ReservedFor)
            || !NullableUtcInstantEquals(beforePrepareAt, existingOrder.PrepareAt);

        if (scheduleChanged && existingOrder.Status == OrderStatus.Taken)
        {
            if (existingOrder.PrepareAt.HasValue && existingOrder.PrepareAt.Value <= _clock.UtcNow)
                existingOrder.PreparedNotifiedAt = _clock.UtcNow;
            else
                existingOrder.PreparedNotifiedAt = null;
        }

        if (assistedDispatch && existingOrder.WhatsAppAssistanceSurcharge > 0)
        {
            if (!existingOrder.AddressId.HasValue)
                throw new BusinessException("El pedido con adicional de domicilio requiere una dirección.");
            if (!addsAssistedDelivery && beforeAddressId == existingOrder.AddressId)
                existingOrder.DeliveryFee = beforeDeliveryFee;
            if (existingOrder.OrderDetails.Sum(d => (long)d.Quantity * d.UnitPrice - d.Discount) < existingOrder.WhatsAppAssistanceSurcharge)
                throw new BusinessException("El valor de los productos es insuficiente para compensar el adicional de domicilio.");
        }
        OrderTotalsHelper.RecalculateFromOrderDetails(existingOrder);

        await using var inventoryTransaction = _inventory is not null && _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
        if (_inventory is not null && request.Order.OrderDetails is not null && existingOrder.Status == OrderStatus.Taken)
        {
            await _inventory.ReleaseOrderAsync(existingOrder, $"order:{existingOrder.Id}:edit:{_clock.UtcNow.Ticks}:release", cancellationToken);
            var oldAllocations = await _db.OrderInventoryAllocations.Where(x => x.OrderId == existingOrder.Id).ToListAsync(cancellationToken);
            _db.OrderInventoryAllocations.RemoveRange(oldAllocations);
            await _db.SaveChangesAsync(cancellationToken);
        }
        await _orderRepository.UpdateAsync(existingOrder, cancellationToken);
        if (_inventory is not null && request.Order.OrderDetails is not null && existingOrder.Status == OrderStatus.Taken)
        {
            var deferReservation = existingOrder.Type == OrderType.Reservation && existingOrder.PrepareAt > _clock.UtcNow;
            await _inventory.SnapshotAndReserveAsync(existingOrder, deferReservation, $"order:{existingOrder.Id}:edit:{_clock.UtcNow.Ticks}:reserve", cancellationToken);
        }
        if (inventoryTransaction is not null) await inventoryTransaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (inventoryTransaction is not null) await inventoryTransaction.RollbackAsync(cancellationToken);
            throw;
        }
        // When an active delivery changes, preserve payment information in its realtime snapshot.
        var persisted = existingOrder.Status == OrderStatus.OnTheWay
            ? await _orderRepository.GetByIdWithFullDetailsAsync(request.Id, cancellationToken)
            : await _orderRepository.GetByIdWithDetailsAsync(request.Id, cancellationToken);
        if (persisted is null)
            throw new InvalidOperationException("No se pudo recargar el pedido tras actualizar.");
        var result = _mapper.Map<OrderDto>(persisted);

        var notesChanged = request.Order.Notes != null
            && !string.Equals(beforeNotes ?? "", persisted.Notes ?? "", StringComparison.Ordinal);
        var productsChanged = request.Order.OrderDetails != null;

        string? modificationKind = (scheduleChanged, notesChanged, productsChanged) switch
        {
            (true, true, _) or (true, _, true) or (_, true, true) => ModMultiple,
            (true, false, false) => ModSchedule,
            _ when notesChanged || productsChanged => ModContent,
            _ => null,
        };

        if (modificationKind != null)
        {
            KitchenOrderModificationSummary kitchenChanges;
            if (lineSnapshotBefore != null)
            {
                var afterSnap = KitchenOrderModificationDiff.SnapshotFromOrder(persisted);
                kitchenChanges = KitchenOrderModificationDiff.Build(lineSnapshotBefore, afterSnap);
            }
            else
            {
                kitchenChanges = new KitchenOrderModificationSummary();
            }

            kitchenChanges.ScheduleChanged = scheduleChanged;
            kitchenChanges.NotesChanged = notesChanged;
            kitchenChanges.ScheduleChangeKind = scheduleChanged
                ? GetScheduleChangeKind(request.Order, persisted, _clock.UtcNow)
                : null;

            var utc = _clock.UtcNow;
            var wasVisibleToKitchen = IsVisibleToKitchen(
                beforeStatus,
                beforeType,
                beforeReservedFor,
                beforePrepareAt,
                utc);
            var isVisibleToKitchen = KitchenOrderNotificationEligibility.IsVisibleToActiveKitchen(persisted, utc);
            var shouldNotifyKitchen =
                persisted.Status is OrderStatus.Taken or OrderStatus.InPreparation
                && (
                    isVisibleToKitchen
                    || (scheduleChanged && persisted.Type == OrderType.Reservation)
                    || (scheduleChanged && wasVisibleToKitchen)
                );

            if (shouldNotifyKitchen)
            {
                await OrderPostCommitNotifications.Publish(_mutationContext,
                    () => _notificationService.NotifyOrderModifiedToKitchen(result, modificationKind, kitchenChanges));
            }

            if (persisted.Status == OrderStatus.OnTheWay)
                await OrderPostCommitNotifications.Publish(_mutationContext,
                    () => _notificationService.NotifyOrderModifiedToDelivery(result, modificationKind, kitchenChanges));
        }

        return result;
    }

    private static bool NullableUtcInstantEquals(DateTime? a, DateTime? b)
    {
        if (a.HasValue != b.HasValue)
            return false;
        if (!a.HasValue)
            return true;
        var av = a.GetValueOrDefault();
        var bv = b.GetValueOrDefault();
        return DateTime.Equals(NormalizeToUtc(av), NormalizeToUtc(bv));
    }

    private static DateTime NormalizeToUtc(DateTime dt) =>
        dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
        };

    private static bool IsVisibleToKitchen(
        OrderStatus status,
        OrderType? type,
        DateTime? reservedFor,
        DateTime? prepareAt,
        DateTime utcNow)
    {
        if (status is not OrderStatus.Taken and not OrderStatus.InPreparation)
            return false;

        if (type != OrderType.Reservation)
            return true;

        var kitchenEntry = prepareAt
            ?? (reservedFor.HasValue ? reservedFor.Value.AddHours(-1) : (DateTime?)null);

        if (!kitchenEntry.HasValue)
            return false;

        return NormalizeToUtc(kitchenEntry.Value) <= NormalizeToUtc(utcNow);
    }

    private static string GetScheduleChangeKind(UpdateOrderDto request, Order order, DateTime utcNow)
    {
        if (request.Type is OrderType.Onsite or OrderType.Delivery
            && request.PrepareAt.HasValue
            && !request.ReservedFor.HasValue)
            return ScheduleKindPrepareNow;

        if (order.Type == OrderType.Reservation && order.ReservedFor.HasValue)
            return ScheduleKindReservation;

        if (!order.ReservedFor.HasValue
            && order.PrepareAt.HasValue
            && NormalizeToUtc(order.PrepareAt.Value) <= NormalizeToUtc(utcNow))
            return ScheduleKindPrepareNow;

        return ScheduleKindUpdated;
    }

    private async Task DeleteReservationAssociatedPaymentsAsync(Order order, CancellationToken cancellationToken)
    {
        var orderId = order.Id;
        var appliedReceipts = await _db.ReservationDeposits
            .Where(d => d.OrderId == orderId && (d.CashAppliedToOrder || d.AppId.HasValue))
            .ToListAsync(cancellationToken);
        foreach (var receipt in appliedReceipts)
            await ReservationReceiptHelper.DeleteAsync(_db, receipt, cancellationToken);
        if (appliedReceipts.Any(d => d.CashAppliedToOrder))
        {
            var refreshed = await _db.ReloadOrderForManagementAsync(orderId, cancellationToken);
            if (refreshed is not null)
            {
                order.PaidInStoreCash = refreshed.PaidInStoreCash;
                order.PaidInStoreCashAmount = refreshed.PaidInStoreCashAmount;
                order.PaidInStoreCashAt = refreshed.PaidInStoreCashAt;
                order.ManagementVersion = refreshed.ManagementVersion;
            }
        }
        var bankPayments = await _bankPaymentRepository.GetByOrderIdAsync(orderId, cancellationToken);
        foreach (var bankPayment in bankPayments)
            await _bankPaymentRepository.DeleteAsync(bankPayment.Id, cancellationToken);

        await _reservationDepositRepository.DeleteByOrderIdAsync(orderId, cancellationToken);
    }

    private async Task PromoteReservationDepositsToBankPaymentsAsync(int orderId, CancellationToken cancellationToken)
    {
        var deposits = await _reservationDepositRepository.GetByOrderIdAsync(orderId, cancellationToken);
        if (deposits.Count == 0)
            return;

        var bankDeposits = deposits
            .Where(d => !d.IsEffective && d.BankId.HasValue && !d.AppId.HasValue)
            .OrderBy(d => d.ReceivedAt)
            .ThenBy(d => d.Id)
            .ToList();

        if (bankDeposits.Count == 0)
            return;

        var existingBankPayments = await _bankPaymentRepository.GetByOrderIdAsync(orderId, cancellationToken);
        var linkedDepositIds = existingBankPayments
            .Where(bp => bp.SourceReservationDepositId.HasValue)
            .Select(bp => bp.SourceReservationDepositId!.Value)
            .ToHashSet();

        foreach (var deposit in bankDeposits)
        {
            if (linkedDepositIds.Contains(deposit.Id))
                continue;

            await _bankPaymentRepository.CreateAsync(new BankPayment
            {
                OrderId = orderId,
                BankId = deposit.BankId!.Value,
                Amount = deposit.Amount,
                SourceReservationDepositId = deposit.Id,
                IsVerified = false,
            }, cancellationToken);
        }
    }

    private void ApplyBenefitTrace(UpdateOrderDto request, Order order)
    {
        if (!request.AppliedBenefitType.HasValue)
            return;

        order.AppliedBenefitType = request.AppliedBenefitType.Value;
        order.AppliedBenefitSourceId = request.AppliedBenefitSourceId;
        order.AppliedBenefitCode = request.AppliedBenefitCode;
        order.AppliedBenefitLabel = request.AppliedBenefitLabel;
        order.AppliedBenefitRewardType = request.AppliedBenefitRewardType;
        order.AppliedBenefitAmount = request.AppliedBenefitAmount;
        order.AppliedBenefitSnapshot = request.AppliedBenefitSnapshot;

        if (request.AppliedBenefitType.Value == OrderBenefitType.Manual)
        {
            order.ManualBenefitReason = request.ManualBenefitReason!.Trim();
            order.ManualBenefitGiftProductId = request.ManualBenefitGiftProductId;
            order.ManualBenefitGrantedByUserId = _currentUser.Id;
            order.ManualBenefitGrantedByUserName = _db.Users.AsNoTracking()
                .Where(x => x.Id == _currentUser.Id).Select(x => x.Name).FirstOrDefault();
            order.ManualBenefitGrantedAt = _clock.UtcNow;
        }
        else
        {
            order.ManualBenefitReason = null;
            order.ManualBenefitGiftProductId = null;
            order.ManualBenefitGrantedByUserId = null;
            order.ManualBenefitGrantedByUserName = null;
            order.ManualBenefitGrantedAt = null;
        }

        if (request.AppliedBenefitType.Value == OrderBenefitType.None)
        {
            order.AppliedBenefitSourceId = null;
            order.AppliedBenefitCode = null;
            order.AppliedBenefitLabel = null;
            order.AppliedBenefitRewardType = null;
            order.AppliedBenefitAmount = null;
            order.AppliedBenefitSnapshot = null;
            order.LoyaltyCycleStepId = null;
            order.LoyaltyRewardSnapshot = null;
            order.FreeDeliveryRequested = false;
            order.ManualBenefitReason = null;
            order.ManualBenefitGiftProductId = null;
            order.ManualBenefitGrantedByUserId = null;
            order.ManualBenefitGrantedByUserName = null;
            order.ManualBenefitGrantedAt = null;
        }
    }

    private async Task ValidateManualBenefitAsync(UpdateOrderDto dto, Order order, CancellationToken ct)
    {
        if (dto.AppliedBenefitType != OrderBenefitType.Manual) return;
        if (!OrderGiftEligibility.CanGrantManualBenefit(_currentUser.Role, dto.AppliedBenefitRewardType))
            throw new BusinessException("No tienes permisos para conceder este beneficio manual");
        if (string.IsNullOrWhiteSpace(dto.ManualBenefitReason)) throw new BusinessException("El motivo del beneficio manual es obligatorio");
        var type = dto.Type ?? order.Type;
        var addressId = dto.AddressId ?? order.AddressId;
        if (dto.AppliedBenefitRewardType == LoyaltyRewardType.FreeDelivery)
        {
            if (type != OrderType.Delivery && !(type == OrderType.Reservation && addressId.HasValue))
                throw new BusinessException("El domicilio gratis solo aplica a domicilios o reservas con direccion");
            return;
        }
        if (dto.AppliedBenefitRewardType == LoyaltyRewardType.PercentageDiscount)
        {
            if (dto.AppliedBenefitAmount is null or <= 0 or > 100 || dto.ManualBenefitGiftProductId.HasValue)
                throw new BusinessException("Indica un porcentaje de descuento valido entre 1 y 100");
            return;
        }
        if (dto.AppliedBenefitRewardType != LoyaltyRewardType.GiftProduct || !dto.ManualBenefitGiftProductId.HasValue)
            throw new BusinessException("Selecciona un producto regalo valido");
        var validGift = await OrderGiftEligibility.IsValidProductAsync(_db, dto.ManualBenefitGiftProductId.Value, ct);
        if (!validGift) throw new BusinessException("El producto debe estar activo y pertenecer a la categoria Regalos del restaurante");
    }
}

using SenorArroz.Application.Common.Helpers;
using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Orders;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using BranchPrintSettingsEntity = SenorArroz.Domain.Entities.BranchPrintSettings;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Options;
using SenorArroz.Application.Features.DeliveryRouting.Services;

namespace SenorArroz.Application.Features.Orders.Commands;

public class ChangeOrderStatusHandler : IRequestHandler<ChangeOrderStatusCommand, OrderDto>
{
    private readonly IOrderRepository _orderRepository;
    private readonly IApplicationDbContext? _context;
    private readonly IMapper _mapper;
    private readonly ICurrentUser _currentUser;
    private readonly IOrderBusinessRulesService _businessRules;
    private readonly IOrderNotificationService _notificationService;
    private readonly IOrderMutationContext? _mutationContext;
    private readonly IDeliveryRouteWorkflowService _deliveryRouteWorkflow;
    private readonly IPrintQueueService _printQueue;
    private readonly ILoyaltyCycleService _loyaltyCycle;
    private readonly ILogger<ChangeOrderStatusHandler> _logger;
    private readonly IExternalDeliveryStatusSyncService? _externalDeliveryStatusSync;
    private readonly IInventoryService? _inventory;
    private readonly RoutingMeasurementOptions _routingMeasurement;

    public ChangeOrderStatusHandler(
        IOrderRepository orderRepository,
        IApplicationDbContext context,
        IMapper mapper,
        ICurrentUser currentUser,
        IOrderBusinessRulesService businessRules,
        IOrderNotificationService notificationService,
        IDeliveryRouteWorkflowService deliveryRouteWorkflow,
        IPrintQueueService printQueue,
        ILoyaltyCycleService loyaltyCycle,
        ILogger<ChangeOrderStatusHandler> logger,
        IExternalDeliveryStatusSyncService? externalDeliveryStatusSync = null,
        IInventoryService? inventory = null,
        IOrderMutationContext? mutationContext = null, IOptions<DeliveryRoutingOptions>? routingOptions = null)
    {
        _orderRepository = orderRepository;
        _context = context;
        _mapper = mapper;
        _currentUser = currentUser;
        _businessRules = businessRules;
        _notificationService = notificationService;
        _mutationContext = mutationContext;
        _deliveryRouteWorkflow = deliveryRouteWorkflow;
        _printQueue = printQueue;
        _loyaltyCycle = loyaltyCycle;
        _logger = logger;
        _externalDeliveryStatusSync = externalDeliveryStatusSync;
        _inventory = inventory;
        _routingMeasurement = routingOptions?.Value.Measurement ?? new RoutingMeasurementOptions();
    }

    public ChangeOrderStatusHandler(
        IOrderRepository orderRepository,
        IMapper mapper,
        ICurrentUser currentUser,
        IOrderBusinessRulesService businessRules,
        IOrderNotificationService notificationService,
        IDeliveryRouteWorkflowService deliveryRouteWorkflow,
        IPrintQueueService printQueue,
        ILoyaltyCycleService loyaltyCycle,
        ILogger<ChangeOrderStatusHandler> logger,
        IExternalDeliveryStatusSyncService? externalDeliveryStatusSync = null)
        : this(
            orderRepository,
            context: null!,
            mapper,
            currentUser,
            businessRules,
            notificationService,
            deliveryRouteWorkflow,
            printQueue,
            loyaltyCycle,
            logger,
            externalDeliveryStatusSync,
            inventory: null)
    {
    }

    public async Task<OrderDto> Handle(ChangeOrderStatusCommand request, CancellationToken cancellationToken)
    {
        if (request.KitchenReady && (_context is null || _inventory is null))
            throw new InvalidOperationException("Cocina requiere una transacción con inventario.");
        if (_context is null)
            return await HandleLegacyAsync(request, cancellationToken);

        var existingOrder = request.KitchenReady
            ? await _context.Orders.SingleOrDefaultAsync(o => o.Id == request.Id, cancellationToken)
            : await _orderRepository.GetByIdAsync(request.Id, cancellationToken);
        if (existingOrder == null)
            throw new BusinessException("Pedido no encontrado");

        if (request.RouteCompletionSource is null || existingOrder.TenantId != _currentUser.TenantId
            || existingOrder.DeliveryManId != _currentUser.Id)
            OrderAccessRules.EnsureAccess(existingOrder, _currentUser);

        if (request.KitchenReady)
        {
            if (!Roles.IsKitchen(_currentUser.Role) && !Roles.IsAdminOrSuperadmin(_currentUser.Role))
                throw new BranchAccessDeniedException();
            if (request.StatusChange.Status != OrderStatus.Ready
                || existingOrder.Status is not (OrderStatus.Taken or OrderStatus.InPreparation)
                || _mutationContext?.Expected is not { } expected
                || expected.OrderId != request.Id || expected.Version != existingOrder.ManagementVersion)
                throw new OrderConcurrencyException();
        }

        var startPreparation = request.KitchenReady && existingOrder.Status == OrderStatus.Taken;
        EnsureStatusTransition(existingOrder, startPreparation ? OrderStatus.InPreparation : request.StatusChange.Status,
            request.RouteCompletionSource is not null);

        await using var tx = _context.Database.CurrentTransaction is null
            ? await _context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            if (startPreparation)
            {
                existingOrder = await _orderRepository.ChangeStatusAsync(request.Id, OrderStatus.InPreparation,
                    cancellationToken: cancellationToken);
                EnsureStatusTransition(existingOrder, OrderStatus.Ready);
                await _inventory!.ConsumeOrderAsync(existingOrder, $"order:{request.Id}:consume", cancellationToken);
            }

            if (existingOrder.Type == OrderType.Reservation
                && request.StatusChange.Status == OrderStatus.Ready)
            {
                var orderForTypeUpdate = await _orderRepository.GetByIdWithDetailsAsync(request.Id, cancellationToken)
                    ?? throw new BusinessException("Pedido no encontrado");

                var detailCount = orderForTypeUpdate.OrderDetails?.Count ?? 0;
                if (detailCount < 1)
                {
                    _logger.LogWarning(
                        "Reserva a preparacion: pedido {OrderId} sin lineas al cargar detalle; se aborta para no vaciar el pedido en BD",
                        request.Id);
                    throw new BusinessException(
                        "No se pudo preparar el pedido: faltan los productos en el sistema. Vuelva a abrir el pedido o pida a administracion verificarlo.");
                }

                var targetType = orderForTypeUpdate.AddressId.HasValue
                    ? OrderType.Delivery
                    : OrderType.Onsite;

                await PromoteReservationDepositsToBankPaymentsAsync(orderForTypeUpdate.Id, cancellationToken);

                var trackedOrder = await _context.Orders.FindAsync([request.Id], cancellationToken)
                    ?? throw new BusinessException("Pedido no encontrado");
                trackedOrder.Type = targetType;
            }

            var routeIdSnapshot = existingOrder.DeliveryRouteId;
            var previousStatus = existingOrder.Status;

            if (request.IsAutomaticDelivery)
            {
                var routeStop = await _context.DeliveryRouteStops.FirstOrDefaultAsync(
                    stop => stop.OrderId == request.Id
                            && stop.DeliveryRouteId == routeIdSnapshot,
                    cancellationToken);
                if (routeStop is null
                    || !request.AutoDeliveredAtUtc.HasValue
                    || !request.AutoDeliveryTriggerLocationId.HasValue
                    || !request.AutoDeliveryDepartureDistanceMeters.HasValue)
                {
                    throw new BusinessException("No se encontro evidencia valida para la entrega automatica.");
                }

                routeStop.AutoDeliveredAtUtc = request.AutoDeliveredAtUtc.Value;
                routeStop.AutoDeliveryTriggerLocationId = request.AutoDeliveryTriggerLocationId.Value;
                routeStop.AutoDeliveryDepartureDistanceMeters = request.AutoDeliveryDepartureDistanceMeters.Value;
            }

            if (ShouldClearDeliveryAssignment(previousStatus, request.StatusChange.Status))
            {
                await ClearDeliveryAssignmentAsync(request.Id, cancellationToken);
            }

            var order = await _orderRepository.ChangeStatusAsync(
                request.Id,
                request.StatusChange.Status,
                request.StatusChange.Reason,
                cancellationToken);

            if (_inventory is not null
                && previousStatus != request.StatusChange.Status
                && (request.StatusChange.Status == OrderStatus.InPreparation
                    || previousStatus == OrderStatus.Taken && request.StatusChange.Status == OrderStatus.Ready))
            {
                await _inventory.ConsumeOrderAsync(order, $"order:{order.Id}:consume", cancellationToken);
            }

            if (previousStatus == OrderStatus.Delivered && request.StatusChange.Status != OrderStatus.Delivered)
                await _loyaltyCycle.OnOrderLeftDeliveredAsync(order.Id, cancellationToken);

            if (request.StatusChange.Status == OrderStatus.Delivered
                && previousStatus != OrderStatus.Delivered
                && order.CustomerId.HasValue)
            {
                await _loyaltyCycle.OnOrderDeliveredAsync(order.Id, order.BranchId, order.CustomerId, cancellationToken);
            }

            if (request.StatusChange.Status == OrderStatus.Delivered) {
                var tracked = await _context.Orders.SingleAsync(o => o.Id == order.Id, cancellationToken);
                tracked.DeliveryCompletionSource = request.RouteCompletionSource ?? (request.IsAutomaticDelivery ? "gps" : "manual");
                await _context.SaveChangesAsync(cancellationToken);
            }
            var orderForResponse = await _orderRepository.GetByIdWithFullDetailsAsync(order.Id, cancellationToken) ?? order;
            var orderDto = _mapper.Map<OrderDto>(orderForResponse);
            await NotifyKitchenOfCashierRollbackAsync(orderDto, previousStatus);

            if (request.StatusChange.Status == OrderStatus.Ready)
            {
                if (DeliveryReadyNotificationEligibility.ShouldNotifyOwnDeliverymen(order))
                    await OrderPostCommitNotifications.Publish(_mutationContext,
                    () => _notificationService.NotifyOrderReadyToDelivery(orderDto));
                if (_externalDeliveryStatusSync is not null)
                    await _externalDeliveryStatusSync.SyncReadyForPickupAsync(order.Id, cancellationToken);
                await TryEnqueueKitchenPrintWhenReadyAsync(
                    order,
                    previousStatus,
                    cancellationToken);
            }

            if (request.StatusChange.Status == OrderStatus.OnTheWay)
                await OrderPostCommitNotifications.Publish(_mutationContext,
                () => _notificationService.NotifyOrderAssignedToDelivery(orderDto));

            if (previousStatus == OrderStatus.OnTheWay
                && request.StatusChange.Status != OrderStatus.OnTheWay
                && (Roles.IsSuperadminOrAdminOrCashier(_currentUser.Role)
                    || request.IsAutomaticDelivery))
            {
                await OrderPostCommitNotifications.Publish(_mutationContext,
                    () => _notificationService.NotifyOrderModifiedToDelivery(orderDto, "status"));
            }

            if (request.StatusChange.Status == OrderStatus.Cancelled)
                await _deliveryRouteWorkflow.OnOrderCancelledWhileRouteOpenAsync(request.Id, cancellationToken);

            if (request.StatusChange.Status is OrderStatus.Delivered or OrderStatus.Cancelled)
                await _deliveryRouteWorkflow.TryFinalizeRouteWhenAllTerminalAsync(
                    request.Id,
                    routeIdSnapshot,
                    cancellationToken);

            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            if (previousStatus != OrderStatus.Ready && order.Status == OrderStatus.Ready)
                await OrderPostCommitNotifications.Publish(_mutationContext, () =>
                {
                    RoutingMeasurement.Observe(_logger, _routingMeasurement, DateTime.UtcNow, order.TenantId,
                        order.BranchId, "ready", order.DeliveryRouteId, order.Id,
                        occurredAtUtc: order.GetStatusTimes().GetValueOrDefault("ready", DateTime.UtcNow));
                    return Task.CompletedTask;
                });
            return orderDto;
        }
        catch
        {
            if (tx is not null)
                await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<OrderDto> HandleLegacyAsync(ChangeOrderStatusCommand request, CancellationToken cancellationToken)
    {
        var existingOrder = await _orderRepository.GetByIdAsync(request.Id, cancellationToken);
        if (existingOrder == null)
            throw new BusinessException("Pedido no encontrado");

        OrderAccessRules.EnsureAccess(existingOrder, _currentUser);

        EnsureStatusTransition(existingOrder, request.StatusChange.Status);

        if (existingOrder.Type == OrderType.Reservation
            && request.StatusChange.Status == OrderStatus.Ready)
        {
            var orderForTypeUpdate = await _orderRepository.GetByIdWithDetailsAsync(request.Id, cancellationToken)
                ?? throw new BusinessException("Pedido no encontrado");

            var detailCount = orderForTypeUpdate.OrderDetails?.Count ?? 0;
            if (detailCount < 1)
                throw new BusinessException(
                    "No se pudo preparar el pedido: faltan los productos en el sistema. Vuelva a abrir el pedido o pida a administracion verificarlo.");

            orderForTypeUpdate.Type = orderForTypeUpdate.AddressId.HasValue
                ? OrderType.Delivery
                : OrderType.Onsite;
            await _orderRepository.UpdateAsync(orderForTypeUpdate, cancellationToken);
            existingOrder.Type = orderForTypeUpdate.Type;
        }

        var routeIdSnapshot = existingOrder.DeliveryRouteId;
        var previousStatus = existingOrder.Status;

        if (ShouldClearDeliveryAssignment(previousStatus, request.StatusChange.Status))
        {
            await ClearDeliveryAssignmentAsync(request.Id, cancellationToken);
        }

        var order = await _orderRepository.ChangeStatusAsync(
            request.Id,
            request.StatusChange.Status,
            request.StatusChange.Reason,
            cancellationToken);

        if (previousStatus == OrderStatus.Delivered && request.StatusChange.Status != OrderStatus.Delivered)
            await _loyaltyCycle.OnOrderLeftDeliveredAsync(order.Id, cancellationToken);

        if (request.StatusChange.Status == OrderStatus.Delivered
            && previousStatus != OrderStatus.Delivered
            && order.CustomerId.HasValue)
        {
            await _loyaltyCycle.OnOrderDeliveredAsync(order.Id, order.BranchId, order.CustomerId, cancellationToken);
        }

        var orderDto = _mapper.Map<OrderDto>(order);
        await NotifyKitchenOfCashierRollbackAsync(orderDto, previousStatus);

        if (request.StatusChange.Status == OrderStatus.Ready)
        {
            if (DeliveryReadyNotificationEligibility.ShouldNotifyOwnDeliverymen(order))
                await OrderPostCommitNotifications.Publish(_mutationContext,
                    () => _notificationService.NotifyOrderReadyToDelivery(orderDto));
            if (_externalDeliveryStatusSync is not null)
                await _externalDeliveryStatusSync.SyncReadyForPickupAsync(order.Id, cancellationToken);
            await TryEnqueueKitchenPrintWhenReadyAsync(
                order,
                previousStatus,
                cancellationToken);
        }

        if (request.StatusChange.Status == OrderStatus.OnTheWay)
            await OrderPostCommitNotifications.Publish(_mutationContext,
                () => _notificationService.NotifyOrderAssignedToDelivery(orderDto));

        if (previousStatus == OrderStatus.OnTheWay
            && request.StatusChange.Status != OrderStatus.OnTheWay
            && (Roles.IsSuperadminOrAdminOrCashier(_currentUser.Role)
                || request.IsAutomaticDelivery))
        {
            await OrderPostCommitNotifications.Publish(_mutationContext,
                () => _notificationService.NotifyOrderModifiedToDelivery(orderDto, "status"));
        }

        if (request.StatusChange.Status == OrderStatus.Cancelled)
            await _deliveryRouteWorkflow.OnOrderCancelledWhileRouteOpenAsync(request.Id, cancellationToken);

        if (request.StatusChange.Status is OrderStatus.Delivered or OrderStatus.Cancelled)
            await _deliveryRouteWorkflow.TryFinalizeRouteWhenAllTerminalAsync(
                request.Id,
                routeIdSnapshot,
                cancellationToken);

        return orderDto;
    }

    private void EnsureStatusTransition(Order order, OrderStatus target, bool isRouteCompletion = false)
    {
        if (target == OrderStatus.Cancelled
            && order.ExternalFulfillmentProvider?.Equals(
                "rappi",
                StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new BusinessException(
                "Las órdenes Rappi aceptadas solo se cancelan desde Rappi y se sincronizan por webhook");
        }

        if (Roles.IsDeliveryman(_currentUser.Role))
        {
            if (order.DeliveryManId != _currentUser.Id)
                throw new BusinessException("Solo puedes cambiar el estado de pedidos asignados a ti.");
            if (!isRouteCompletion && !OrderBusinessRulesService.CanTransition(
                order.Status, target, order.Type, order.ExternalFulfillmentProvider, _currentUser.Role))
                throw new BusinessException("Solo puedes cambiar el estado entre En camino y Entregado.");
            return;
        }

        if (!_businessRules.IsStatusTransitionValid(order, target, _currentUser.Role))
            throw new BusinessException("El cambio de estado no está permitido para este pedido. Actualiza el detalle y elige un estado disponible.");
    }

    private async Task TryEnqueueKitchenPrintWhenReadyAsync(
        Order order,
        OrderStatus previousStatus,
        CancellationToken cancellationToken)
    {
        if (previousStatus == OrderStatus.Ready)
            return;

        if (_context is not null)
        {
            var settings = await _context.BranchPrintSettings.AsNoTracking()
                .Where(s => s.BranchId == order.BranchId)
                .Select(s => new { s.EnableKitchenJobs, s.KitchenAutoPrintTrigger })
                .FirstOrDefaultAsync(cancellationToken);

            if (settings is not null
                && (!settings.EnableKitchenJobs
                    || settings.KitchenAutoPrintTrigger == BranchPrintSettingsEntity.KitchenAutoPrintWhenOrderCreated))
            {
                return;
            }
        }

        var isRappiOrder = order.ExternalFulfillmentProvider?.Equals(
            "rappi",
            StringComparison.OrdinalIgnoreCase) == true;
        if (!isRappiOrder && !Roles.IsKitchen((_currentUser.Role ?? string.Empty).Trim()))
            return;

        try
        {
            await _printQueue.EnqueueAsync(
                order.BranchId,
                PrintJobKind.Kitchen,
                [order.Id],
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "No se encolo comanda de cocina para pedido {OrderId} (sucursal {BranchId}). El estado si se actualizo.",
                order.Id,
                order.BranchId);
        }
    }

    private Task NotifyKitchenOfCashierRollbackAsync(OrderDto order, OrderStatus previous)
    {
        var returnedToKitchen = (order.Status == OrderStatus.Taken && previous == OrderStatus.InPreparation)
            || ((order.Status is OrderStatus.Taken or OrderStatus.InPreparation)
                && (previous is OrderStatus.Ready or OrderStatus.OnTheWay));
        return Roles.IsCashier(_currentUser.Role) && returnedToKitchen
            ? OrderPostCommitNotifications.Publish(_mutationContext,
                () => _notificationService.NotifyOrderModifiedToKitchen(order, "status"))
            : Task.CompletedTask;
    }

    private static bool ShouldClearDeliveryAssignment(OrderStatus previous, OrderStatus next) =>
        previous is OrderStatus.OnTheWay or OrderStatus.Delivered or OrderStatus.Cancelled
        && next is OrderStatus.Taken or OrderStatus.InPreparation or OrderStatus.Ready;

    private async Task ClearDeliveryAssignmentAsync(int orderId, CancellationToken cancellationToken)
    {
        await _deliveryRouteWorkflow.OnOrderUnassignedAsync(orderId, cancellationToken);
        await _orderRepository.UnassignDeliveryManAsync(orderId, cancellationToken);
    }

    private async Task PromoteReservationDepositsToBankPaymentsAsync(int orderId, CancellationToken cancellationToken)
    {
        var deposits = await _context.ReservationDeposits
            .AsNoTracking()
            .Where(d =>
                d.OrderId == orderId
                && !d.IsEffective
                && d.BankId.HasValue
                && !d.AppId.HasValue)
            .OrderBy(d => d.ReceivedAt)
            .ThenBy(d => d.Id)
            .ToListAsync(cancellationToken);

        if (deposits.Count == 0)
            return;

        var depositIds = deposits.Select(d => d.Id).ToList();
        var existingSourceIds = await _context.BankPayments
            .Where(bp => bp.SourceReservationDepositId.HasValue
                && depositIds.Contains(bp.SourceReservationDepositId.Value))
            .Select(bp => bp.SourceReservationDepositId!.Value)
            .ToListAsync(cancellationToken);

        var existingSet = existingSourceIds.ToHashSet();
        var newBankPayments = deposits
            .Where(d => !existingSet.Contains(d.Id))
            .Select(d => new BankPayment
            {
                OrderId = orderId,
                BankId = d.BankId!.Value,
                Amount = d.Amount,
                SourceReservationDepositId = d.Id,
                IsVerified = false,
            })
            .ToList();

        if (newBankPayments.Count == 0)
            return;

        _context.BankPayments.AddRange(newBankPayments);
        await _context.SaveChangesAsync(cancellationToken);
    }
}

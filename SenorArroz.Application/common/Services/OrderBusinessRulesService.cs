using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Application.Common.Services;

public class OrderBusinessRulesService : IOrderBusinessRulesService
{
    private readonly IClock _clock;

    public OrderBusinessRulesService(IClock clock)
    {
        _clock = clock;
    }

    public bool CanUpdateOrder(Order order, string userRole)
    {
        if (order.Status == OrderStatus.Cancelled)
            return Roles.IsSuperadmin(userRole);

        if (order.Status == OrderStatus.Delivered)
        {
            if (Roles.IsSuperadmin(userRole))
                return true;

            return (Roles.IsAdminOrCashier(userRole)) && IsSameDay(order.CreatedAt);
        }

        return Roles.IsSuperadminOrAdminOrCashier(userRole);
    }

    public bool CanUpdateOrderProducts(Order order, string userRole)
    {
        if (order.Status == OrderStatus.Cancelled)
            return Roles.IsSuperadmin(userRole);

        if (order.Status == OrderStatus.Delivered)
        {
            if (Roles.IsSuperadmin(userRole))
                return true;

            return (Roles.IsAdminOrCashier(userRole)) && IsSameDay(order.CreatedAt);
        }

        return Roles.IsSuperadminOrAdminOrCashier(userRole);
    }

    public bool CanModifyPayments(Order order, string userRole)
    {
        if (IsSameDay(order.CreatedAt)
            || (order.PrepareAt.HasValue && IsSameDay(order.PrepareAt.Value)))
            return Roles.IsSuperadminOrAdminOrCashier(userRole);

        return Roles.IsSuperadmin(userRole);
    }

    public bool CanChangeStatus(Order order, OrderStatus newStatus, string userRole)
    {
        return IsStatusTransitionValid(order, newStatus, userRole);
    }

    public bool IsStatusTransitionValid(Order order, OrderStatus newStatus, string userRole) =>
        order.Status == newStatus
        || CanTransition(order.Status, newStatus, order.Type, order.ExternalFulfillmentProvider, userRole);

    public static IReadOnlyList<OrderStatus> GetAllowedStatusTransitions(
        OrderStatus current, OrderType? type, string? provider, string role) =>
        Statuses.Where(next => CanTransition(current, next, type, provider, role)).ToArray();

    private static readonly OrderStatus[] Statuses = Enum.GetValues<OrderStatus>();

    public static bool CanTransition(
        OrderStatus current, OrderStatus next, OrderType? type, string? provider, string role)
    {
        if (current == next || current == OrderStatus.AwaitingPayment || next == OrderStatus.AwaitingPayment
            || !Enum.IsDefined(next))
            return false;

        var isRappi = string.Equals(provider, "rappi", StringComparison.OrdinalIgnoreCase);
        if (isRappi && next == OrderStatus.Cancelled)
            return false;

        // Admin y Superadmin pueden corregir libremente el estado, incluso si el
        // pedido ya fue entregado o cancelado.
        if (Roles.IsAdminOrSuperadmin(role))
            return true;

        if (current == OrderStatus.Cancelled || next == OrderStatus.Cancelled)
            return false;

        return role.ToLowerInvariant() switch
        {
            Roles.Cashier when !isRappi => IsValidCashierTransition(current, next, type),
            Roles.Cashier or Roles.Kitchen => IsValidKitchenTransition(current, next),
            Roles.Deliveryman => IsValidDeliverymanTransition(current, next),
            _ => false,
        };
    }

    public bool IsSameDay(DateTime orderCreatedAt) =>
        ColombiaTimeHelper.IsColombiaTodayFromUtc(orderCreatedAt, _clock.UtcNow);

    #region Private Helper Methods

    private static bool IsValidCashierTransition(OrderStatus current, OrderStatus next, OrderType? type)
    {

        return (current, next) switch
        {
            (OrderStatus.Taken, OrderStatus.InPreparation) => true,
            (OrderStatus.InPreparation, OrderStatus.Ready) => true,
            (OrderStatus.Ready, OrderStatus.OnTheWay) => true,
            (OrderStatus.Ready, OrderStatus.Delivered) => type == OrderType.Onsite,
            (OrderStatus.OnTheWay, OrderStatus.Delivered) => true,
            (OrderStatus.InPreparation, OrderStatus.Taken)
                or (OrderStatus.Ready, OrderStatus.Taken or OrderStatus.InPreparation)
                or (OrderStatus.OnTheWay, OrderStatus.Taken or OrderStatus.InPreparation or OrderStatus.Ready)
                => true,
            _ => false
        };
    }

    private static bool IsValidKitchenTransition(OrderStatus current, OrderStatus next)
    {
        return (current, next) switch
        {
            (OrderStatus.Taken, OrderStatus.InPreparation) => true,
            (OrderStatus.InPreparation, OrderStatus.Ready) => true,
            _ => false
        };
    }

    private static bool IsValidDeliverymanTransition(OrderStatus current, OrderStatus next)
    {
        return (current, next) switch
        {
            (OrderStatus.OnTheWay, OrderStatus.Delivered) => true,
            (OrderStatus.Delivered, OrderStatus.OnTheWay) => true,
            _ => false
        };
    }

    #endregion
}

using Microsoft.EntityFrameworkCore;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Application.Common.Helpers;

public static class DeliverymanOnTheWayOrdersQuery
{
    // Count the same two types as the summary's former paged searches.
    // No date filter: active deliveries can belong to an earlier day.
    public static Task<int> CountAsync(IQueryable<Order> orders, int branchId,
        int deliverymanId, CancellationToken cancellationToken = default)
        => orders.AsNoTracking().CountAsync(o =>
            o.BranchId == branchId &&
            o.DeliveryManId == deliverymanId &&
            o.Status == OrderStatus.OnTheWay &&
            (o.Type == OrderType.Delivery || o.Type == OrderType.Onsite),
            cancellationToken);
}

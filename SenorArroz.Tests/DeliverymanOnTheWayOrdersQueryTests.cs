using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Tests;

public sealed class DeliverymanOnTheWayOrdersQueryTests
{
    [Fact]
    public async Task Count_matches_two_type_counts_and_preserves_scope()
    {
        var tenant = new TestTenantContext();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options,
            currentTenant: tenant, tenantExecutionContext: tenant);

        static Order Make(int id, OrderType type = OrderType.Delivery,
            OrderStatus status = OrderStatus.OnTheWay, int branch = 101,
            int? driver = 7, int tenantId = 1) => new()
        {
            Id = id, TenantId = tenantId, BranchId = branch, TakenById = 1,
            DeliveryManId = driver, Type = type, Status = status,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        using (tenant.BeginSystemScope())
        {
            db.Orders.AddRange(
                Make(1), Make(2), Make(3, OrderType.Onsite),
                Make(4, OrderType.Reservation), Make(5, status: OrderStatus.Ready),
                Make(6, status: OrderStatus.Delivered), Make(7, branch: 202),
                Make(8, driver: 8), Make(9, driver: null), Make(10, tenantId: 2),
                Make(11, status: OrderStatus.Cancelled));
            await db.SaveChangesAsync();
        }

        using var scope = tenant.BeginTenantScope(1);
        var expected = 0;
        foreach (var type in new[] { OrderType.Delivery, OrderType.Onsite })
            expected += await db.Orders.CountAsync(o => o.BranchId == 101 &&
                o.DeliveryManId == 7 && o.Status == OrderStatus.OnTheWay && o.Type == type);

        Assert.Equal(3, expected);
        Assert.Equal(expected, await DeliverymanOnTheWayOrdersQuery.CountAsync(db.Orders, 101, 7));
        Assert.Equal(0, await DeliverymanOnTheWayOrdersQuery.CountAsync(db.Orders, 101, 999));
        Assert.Equal(1, await DeliverymanOnTheWayOrdersQuery.CountAsync(db.Orders, 202, 7));
    }
}

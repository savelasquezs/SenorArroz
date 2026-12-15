using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.DeliverymanAdvances.DTOs;
using SenorArroz.Application.Features.Deliverymen.Queries;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public class DailyOverviewAdvanceLookupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overview_IndexesAdvancesOnce_PreservesSettlementAndTable(bool singleDay)
    {
        var date = new DateTime(2026, 4, 19);
        var from = new DateTime(2026, 4, 19, 5, 0, 0, DateTimeKind.Utc);
        var cutoff = from.AddHours(8);
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            currentTenant: TestTenantContext.Default,
            tenantExecutionContext: TestTenantContext.Default);
        db.DeliverymanDayStates.Add(new DeliverymanDayState
        {
            BranchId = 7, DeliverymanId = 1, Date = DateOnly.FromDateTime(date),
            LastLiquidationAtUtc = cutoff,
        });
        await db.SaveChangesAsync();

        var userRepo = new Mock<IUserRepository>();
        userRepo.Setup(r => r.GetAllAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new User { Id = 1, BranchId = 8, Active = false, Name = "A" },
                new User { Id = 2, BranchId = 7, Name = "B" },
                new User { Id = 3, BranchId = 7, Name = "C" },
                new User { Id = 4, BranchId = 7, Name = "D" },
            });
        var orderRepo = new Mock<IOrderRepository>();
        var inTransit = new PagedResult<Order>
        {
            Items = new[]
            {
                new Order { Id = 11, DeliveryManId = 1, Status = OrderStatus.OnTheWay },
                new Order { Id = 12, DeliveryManId = 2, Status = OrderStatus.OnTheWay },
                new Order { Id = 13, DeliveryManId = 3, Status = OrderStatus.OnTheWay },
            },
            TotalCount = 3,
        };
        orderRepo.SetReturnsDefault(Task.FromResult(inTransit));
        orderRepo.Setup(r => r.SearchDeliveredOrdersByDeliveredAtRangeAsync(
                7, null, It.IsAny<OrderType>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                1, 500, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<Order>());

        var rows = new[]
        {
            new DeliverymanAdvance { Id = 1, DeliverymanId = 1, Amount = 100m, CreatedAt = cutoff.AddMinutes(1) },
            new DeliverymanAdvance { Id = 2, DeliverymanId = 2, Amount = 40m, CreatedAt = cutoff },
            new DeliverymanAdvance { Id = 3, DeliverymanId = 1, Amount = 20m, CreatedAt = cutoff },
            new DeliverymanAdvance { Id = 4, DeliverymanId = 1, Amount = 10m, CreatedAt = from },
            new DeliverymanAdvance { Id = 5, DeliverymanId = 4, Amount = 90m, CreatedAt = from },
        };
        var enumerations = 0;
        IEnumerable<DeliverymanAdvance> CountedRows()
        {
            enumerations++;
            foreach (var row in rows) yield return row;
        }

        var advanceRepo = new Mock<IDeliverymanAdvanceRepository>();
        advanceRepo.Setup(r => r.GetPagedAsync(null, 7, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                1, 3000, "createdAt", "desc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<DeliverymanAdvance> { Items = CountedRows(), TotalCount = rows.Length });

        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map<DeliverymanAdvanceDto>(It.IsAny<object>()))
            .Returns((object source) =>
            {
                var row = (DeliverymanAdvance)source;
                return new DeliverymanAdvanceDto { Id = row.Id, DeliverymanId = row.DeliverymanId, Amount = row.Amount };
            });
        var branch = new Mock<IBranchContext>();
        branch.Setup(b => b.RequireBranch(It.IsAny<int?>())).Returns(7);
        var handler = new GetDailyOverviewHandler(userRepo.Object, orderRepo.Object, advanceRepo.Object,
            db, Mock.Of<ICurrentUser>(), branch.Object, mapper.Object);

        var query = singleDay
            ? new GetDailyOverviewQuery { Date = date }
            : new GetDailyOverviewQuery { FromDate = date, ToDate = date };
        var result = await handler.Handle(query, default);

        Assert.Equal(new[] { 1, 2, 3 }, result.Deliverymen.Select(x => x.DeliverymanId));
        var first = result.Deliverymen[0];
        Assert.Equal(singleDay ? 100m : 130m, first.TotalAdvances);
        Assert.Equal(55000m - first.TotalAdvances, first.CashToDeliver);
        Assert.Equal(first.CashToDeliver, first.CurrentBalance);
        Assert.Equal(40m, result.Deliverymen[1].TotalAdvances);
        Assert.Equal(0m, result.Deliverymen[2].TotalAdvances);
        Assert.All(result.Deliverymen, x => Assert.Equal(1, x.OrdersOnTheWayCount));
        // The table still includes prior-cycle advances, in their original order,
        // and excludes advances for users not visible in this overview.
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.Advances.Select(x => x.Id));
        Assert.Equal(2, enumerations); // DTO mapping + one index build, independent of driver count.
    }
}

using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Orders.Commands;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Mappings;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Tests;

public sealed class DeliveryOperationsNextRouteConfirmationTests
{
    private static readonly DateTime Now = new(2026, 11, 3, 17, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task NewRouteCannotImplicitlyDeliverPreviousOrders()
    {
        await using var f = await Fixture.CreateAsync();
        var conflict = await Assert.ThrowsAsync<OrderConcurrencyException>(() =>
            f.Service.ExecuteAsync(f.Take(), default));
        Assert.Equal("Entrega tus pedidos pendientes (#30) antes de tomar más pedidos.", conflict.Message);
        Assert.Equal(OrderStatus.OnTheWay, (await f.Db.Orders.SingleAsync(x => x.Id == 30)).Status);
        Assert.Empty(f.DeliveredIds);
        Assert.Equal(0, f.NewRouteAttempts);
        Assert.Empty(f.Db.EntityAuditLogs);
    }

    [Fact]
    public async Task ReopenedOrderOnClosedRouteIsVisibleAndCanBeDeliveredIndividually()
    {
        await using var f = await Fixture.CreateAsync();
        f.Db.DeliveryRoutes.Add(new DeliveryRoute
        {
            Id = 21, BranchId = 7, DeliverymanId = 2, WorkSessionId = 10,
            Status = DeliveryRouteStatus.Completed, CompletedAtUtc = Now.AddMinutes(-15)
        });
        f.Db.Orders.Add(new Order
        {
            Id = 36, TakenById = 2, BranchId = 7, DeliveryManId = 2, DeliveryRouteId = 21,
            Type = OrderType.Delivery, Status = OrderStatus.OnTheWay, ManagementVersion = 4, StatusTimes = "{}"
        });
        f.Db.DeliveryRouteStops.Add(new DeliveryRouteStop
        {
            Id = 44, DeliveryRouteId = 21, OrderId = 36, StopSequence = 1
        });
        await f.Db.SaveChangesAsync();

        var context = await f.Service.ContextAsync(default);
        Assert.Equal(30, Assert.Single(context.Orders).Id);
        Assert.Equal(36, Assert.Single(context.PendingOutsideRoute!).Id);
        var conflict = await Assert.ThrowsAsync<OrderConcurrencyException>(() =>
            f.Service.ExecuteAsync(f.Take([new ConfirmedPreviousDelivery(30, 3)]), default));

        Assert.Contains("(#30, #36)", conflict.Message);
        Assert.Equal(OrderStatus.OnTheWay, (await f.Db.Orders.SingleAsync(order => order.Id == 36)).Status);
        Assert.Empty(f.DeliveredIds);
        Assert.Equal(0, f.NewRouteAttempts);
        Assert.Empty(f.Db.EntityAuditLogs);

        var delivery = await f.Service.ExecuteAsync(f.Deliver(36, 21, 4), default);
        Assert.Empty(delivery.Context.PendingOutsideRoute!);
        Assert.Equal([36], f.DeliveredIds);
    }

    [Fact]
    public async Task NewRouteIsAcceptedExactlyOnceAfterIndividualDelivery()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.ExecuteAsync(f.Deliver(), default);
        var request = f.Take();
        var first = await f.Service.ExecuteAsync(request, default);
        Assert.False(first.Replayed);
        Assert.Equal([30], f.DeliveredIds);
        Assert.Equal(1, f.NewRouteAttempts);
        var completed = await f.Db.Orders.SingleAsync(x => x.Id == 30);
        Assert.Equal(OrderStatus.Delivered, completed.Status);
        Assert.Equal("offline_confirmation", completed.DeliveryCompletionSource);
        Assert.Single(f.Db.EntityAuditLogs, x => x.EntityType == "delivery_operation" && x.SummaryText == "take");

        var replay = await f.Service.ExecuteAsync(request, default);
        Assert.True(replay.Replayed);
        Assert.Equal([30], f.DeliveredIds);
        Assert.Equal(1, f.NewRouteAttempts);
    }

    [Fact]
    public async Task LostResponseReplayCannotChangeTheOriginalSelection()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.ExecuteAsync(f.Deliver(), default);
        var request = f.Take();
        await f.Service.ExecuteAsync(request, default);
        var changed = request with { Selection = new SelfAssignOrdersDto { OrderIds = [32] } };
        await Assert.ThrowsAsync<OrderConcurrencyException>(() => f.Service.ExecuteAsync(changed, default));
        Assert.Equal(1, f.NewRouteAttempts);
        Assert.Equal([30], f.DeliveredIds);
        Assert.Single(f.Db.EntityAuditLogs, x => x.EntityType == "delivery_operation" && x.SummaryText == "take");
    }

    [Fact]
    public async Task PreviousWorkSessionRouteRemainsConfirmableButIsNotTheCurrentRoute()
    {
        await using var f = await Fixture.CreateAsync();
        var priorRoute = await f.Db.DeliveryRoutes.SingleAsync();
        priorRoute.WorkSessionId = 9;
        priorRoute.LastAssignmentAtUtc = Now.AddDays(-1);
        await f.Db.SaveChangesAsync();

        var context = await f.Service.ContextAsync(default);
        Assert.Equal("previous_session", context.Phase);
        Assert.Equal(20, context.RouteId); // needed by the explicit next-route confirmation
        Assert.Contains(context.Orders, order => order.Id == 30);
        Assert.Equal(OrderStatus.OnTheWay,
            (await f.Db.Orders.SingleAsync(order => order.Id == 30)).Status);
    }

    [Fact]
    public async Task CurrentWorkSessionRouteStillReportsDelivering()
    {
        await using var f = await Fixture.CreateAsync();
        var context = await f.Service.ContextAsync(default);
        Assert.Equal("delivering", context.Phase);
        Assert.Equal(20, context.RouteId);
    }

    [Fact]
    public async Task CurrentRouteCountsOnlyDrinksToPickUp()
    {
        var mapper = new MapperConfiguration(
            config => config.AddProfile<OrderMappingProfile>(),
            NullLoggerFactory.Instance).CreateMapper();
        await using var f = await Fixture.CreateAsync(mapper);
        f.Db.ProductCategories.Add(new ProductCategory
        {
            Id = 50, BranchId = 7, Name = "Gaseosas", StorefrontRole = "beverage"
        });
        f.Db.Products.Add(new Product
        {
            Id = 60, CategoryId = 50, Name = "Colombiana 1.5L", Price = 6500
        });
        f.Db.OrderDetails.Add(new OrderDetail
        {
            Id = 70, OrderId = 30, ProductId = 60, Quantity = 2, UnitPrice = 6500
        });
        f.Db.ProductCategories.Add(new ProductCategory
        {
            Id = 51, BranchId = 7, Name = "Paisa", StorefrontRole = "rice"
        });
        f.Db.Products.Add(new Product
        {
            Id = 61, CategoryId = 51, Name = "Arroz paisa", Price = 20000
        });
        f.Db.OrderDetails.Add(new OrderDetail
        {
            Id = 71, OrderId = 30, ProductId = 61, Quantity = 1, UnitPrice = 20000
        });
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();

        var context = await f.Service.ContextAsync(default);
        Assert.Equal(2, Assert.Single(context.Orders).PickupDrinkCount);
    }

    [Fact]
    public async Task LegacyBatchConfirmationCannotDeliverOrTake()
    {
        await using var f = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<OrderConcurrencyException>(() =>
            f.Service.ExecuteAsync(f.Take([new ConfirmedPreviousDelivery(30, 3)]), default));
        Assert.Empty(f.DeliveredIds);
        Assert.Equal(0, f.NewRouteAttempts);
    }

    [Fact]
    public async Task UnlistedPreviousOrdersCannotBeSilentlyCompleted()
    {
        await using var f = await Fixture.CreateAsync();
        f.Db.Orders.Add(new Order
        {
            Id = 32, TakenById = 7, BranchId = 7, DeliveryManId = 2,
            DeliveryRouteId = 20, Type = OrderType.Delivery,
            Status = OrderStatus.OnTheWay, ManagementVersion = 4, StatusTimes = "{}"
        });
        await f.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<OrderConcurrencyException>(() =>
            f.Service.ExecuteAsync(f.Take([new ConfirmedPreviousDelivery(30, 3)]), default));
        Assert.Empty(f.DeliveredIds);
        Assert.Equal(0, f.NewRouteAttempts);
    }

    [Fact]
    public async Task OtherDriversAndDuplicateIdsCannotBeConfirmed()
    {
        await using var f = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<OrderConcurrencyException>(() =>
            f.Service.ExecuteAsync(f.Take([
                new ConfirmedPreviousDelivery(30, 3),
                new ConfirmedPreviousDelivery(31, 1)
            ]), default));
        await Assert.ThrowsAsync<OrderConcurrencyException>(() =>
            f.Service.ExecuteAsync(f.Take([
                new ConfirmedPreviousDelivery(30, 3),
                new ConfirmedPreviousDelivery(30, 3)
            ]), default));
        Assert.Empty(f.DeliveredIds);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public ApplicationDbContext Db { get; private init; } = null!;
        public DeliveryOperationsService Service { get; private set; } = null!;
        public List<int> DeliveredIds { get; } = [];
        public int NewRouteAttempts { get; private set; }

        public DeliveryOperationRequest Take(IReadOnlyList<ConfirmedPreviousDelivery>? confirmed = null) =>
            new(Guid.NewGuid(), "take", Now, RouteId: 20, WorkSessionId: 10,
                Selection: new SenorArroz.Application.Features.Orders.DTOs.SelfAssignOrdersDto
                { OrderIds = [31] }, ConfirmedPreviousDeliveries: confirmed);

        public DeliveryOperationRequest Deliver(int id = 30, int routeId = 20, long version = 3) =>
            new(Guid.NewGuid(), "deliver", Now, id, routeId, 10, version);

        public static async Task<Fixture> CreateAsync(IMapper? orderMapper = null)
        {
            var db = new ApplicationDbContext(
                new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
                currentTenant: TestTenantContext.Default,
                tenantExecutionContext: TestTenantContext.Default);
            db.Branches.Add(new Branch { Id = 7, Name = "Santander", Address = "Sucursal" });
            db.Users.Add(new User
            {
                Id = 2, BranchId = 7, Role = UserRole.Deliveryman,
                Active = true, Name = "Courier", Email = "courier@example.invalid"
            });
            db.DeliveryWorkSessions.Add(new DeliveryWorkSession
            {
                Id = 10, BranchId = 7, DeliverymanId = 2,
                StartedAt = Now.AddHours(-1), AutoCloseAt = Now.AddHours(6),
                LastCommunicationAt = Now.AddMinutes(-3),
                Status = DeliveryWorkSessionStatus.Active,
                DeviceInstallationId = "device-a", DevicePlatform = "android"
            });
            db.DeliveryRoutes.Add(new DeliveryRoute
            {
                Id = 20, BranchId = 7, DeliverymanId = 2,
                WorkSessionId = 10, Status = DeliveryRouteStatus.InProgress,
                LastAssignmentAtUtc = Now.AddMinutes(-40)
            });
            db.Orders.AddRange(
                new Order
                {
                    Id = 30, TakenById = 2, BranchId = 7, DeliveryManId = 2,
                    DeliveryRouteId = 20, Type = OrderType.Delivery,
                    Status = OrderStatus.OnTheWay, ManagementVersion = 3, StatusTimes = "{}"
                },
                new Order
                {
                    Id = 31, TakenById = 2, BranchId = 7, Type = OrderType.Delivery,
                    Status = OrderStatus.Ready, StatusTimes = "{}"
                });
            db.DeliveryRouteStops.Add(new DeliveryRouteStop
                { Id = 40, OrderId = 30, DeliveryRouteId = 20, StopSequence = 1 });
            await db.SaveChangesAsync();
            var f = new Fixture { Db = db };
            var sender = new Mock<ISender>();
            sender.Setup(x => x.Send(It.IsAny<ChangeOrderStatusCommand>(), It.IsAny<CancellationToken>()))
                .Returns<ChangeOrderStatusCommand, CancellationToken>(async (command, ct) =>
                {
                    f.DeliveredIds.Add(command.Id);
                    var order = await db.Orders.SingleAsync(o => o.Id == command.Id, ct);
                    order.Status = command.StatusChange.Status;
                    order.DeliveryCompletionSource = command.RouteCompletionSource;
                    await db.SaveChangesAsync(ct);
                    return new OrderDto { Id = order.Id, Status = order.Status };
                });
            sender.Setup(x => x.Send(It.IsAny<SelfAssignOrdersCommand>(), It.IsAny<CancellationToken>()))
                .Returns<SelfAssignOrdersCommand, CancellationToken>((command, ct) =>
                {
                    Assert.Equal([31], command.OrderIds);
                    Assert.True(command.ReplaceActiveRoute);
                    Assert.Equal(OrderStatus.Delivered,
                        db.Orders.Single(x => x.Id == 30).Status);
                    f.NewRouteAttempts++;
                    return Task.FromResult(new List<OrderDto>());
                });
            var actor = new Mock<ICurrentUser>();
            actor.SetupGet(x => x.Id).Returns(2);
            actor.SetupGet(x => x.TenantId).Returns(1);
            actor.SetupGet(x => x.BranchId).Returns(7);
            var mapper = new Mock<IMapper>();
            mapper.Setup(x => x.Map<List<OrderDto>>(It.IsAny<object>()))
                .Returns<object>(source => ((IEnumerable<Order>)source)
                    .Select(o => new OrderDto { Id = o.Id, Status = o.Status }).ToList());
            f.Service = new DeliveryOperationsService(db, actor.Object,
                new FixedClock(), sender.Object, orderMapper ?? mapper.Object, new InlineRouteLock());
            return f;
        }

        private sealed class FixedClock : IClock
        {
            public DateTime UtcNow => Now;
        }

        private sealed class InlineRouteLock : IDeliveryAutoCompletionRouteLock
        {
            public Task ExecuteAsync(int id, Func<CancellationToken, Task> action,
                CancellationToken ct = default) => action(ct);
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.DeliveryRouting.Services;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Tests;

public sealed class DeliveryRoutingPlanServiceTests
{
    private static readonly DateTime Now = new(2026, 8, 10, 17, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetPlan_ReusesActivePlan_WhenOperationalInputsHaveNotChanged()
    {
        await using var db = CreateContext();
        db.Branches.Add(CreateBranch());
        await db.SaveChangesAsync();
        var clock = new FakeClock(Now);
        var notifications = new Mock<IOrderNotificationService>();
        var service = CreateService(db, clock, notifications);

        var first = await service.GetOrCreateActivePlanAsync(1);
        clock.UtcNow = Now.AddMinutes(1);
        var second = await service.GetOrCreateActivePlanAsync(1);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Version, second.Version);
        Assert.Single(await db.DeliveryRoutingPlans.ToListAsync());
        notifications.Verify(x => x.NotifyDeliveryRoutingPlanChanged(1, first.Id, first.Version), Times.Once);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(119, true)]
    [InlineData(120, false)]
    public async Task GetPlan_OnlyReusesWithinOriginalAgeWindow(int elapsedSeconds, bool reuse)
    {
        await using var db = CreateContext();
        db.Branches.Add(CreateBranch());
        await db.SaveChangesAsync();
        var clock = new FakeClock(Now);
        var notifications = new Mock<IOrderNotificationService>();
        var service = CreateService(db, clock, notifications);
        var first = await service.GetOrCreateActivePlanAsync(1);

        clock.UtcNow = Now.AddSeconds(elapsedSeconds);
        var next = await service.GetOrCreateActivePlanAsync(1);

        Assert.Equal(reuse ? first.Version : first.Version + 1, next.Version);
        Assert.Equal(reuse ? 1 : 2, await db.DeliveryRoutingPlans.CountAsync());
    }

    [Fact]
    public async Task GetPlan_DoesNotReuseOlderMatchingPlan_WhenNewestActiveFingerprintDiffers()
    {
        await using var db = CreateContext();
        db.Branches.Add(CreateBranch());
        await db.SaveChangesAsync();
        var clock = new FakeClock(Now);
        var service = CreateService(db, clock, new Mock<IOrderNotificationService>());
        var first = await service.GetOrCreateActivePlanAsync(1);
        // Simulate an inconsistent legacy store with two active records.
        // The SQL installation normally prevents this using a unique partial index.
        db.DeliveryRoutingPlans.Add(new DeliveryRoutingPlan
        {
            BranchId = 1, Status = DeliveryRoutingPlanStatus.Active,
            GenerationNumber = first.Version + 1, GeneratedAtUtc = Now,
            InputFingerprint = "different"
        });
        await db.SaveChangesAsync();

        var next = await service.GetOrCreateActivePlanAsync(1);

        Assert.Equal(first.Version + 2, next.Version);
        Assert.Single(await db.DeliveryRoutingPlans.Where(p => p.Status == DeliveryRoutingPlanStatus.Active).ToListAsync());
    }

    [Fact]
    public async Task GetPlan_ReusesActivePlan_WhenReadyEstimateMovesWithCurrentTime()
    {
        await using var db = CreateContext();
        db.Branches.Add(CreateBranch());
        var address = new Address
        {
            Id = 10,
            CustomerId = 10,
            NeighborhoodId = 10,
            AddressText = "Calle 10 # 20-30",
            Latitude = 7.1254m,
            Longitude = -73.1198m,
        };
        db.Addresses.Add(address);
        db.Orders.Add(new Order
        {
            Id = 20,
            BranchId = 1,
            TakenById = 1,
            AddressId = address.Id,
            Address = address,
            Type = OrderType.Delivery,
            Status = OrderStatus.Ready,
            CreatedAt = Now.AddMinutes(-20),
        });
        await db.SaveChangesAsync();
        var clock = new FakeClock(Now);
        var notifications = new Mock<IOrderNotificationService>();
        var service = CreateService(db, clock, notifications);

        var first = await service.GetOrCreateActivePlanAsync(1);
        clock.UtcNow = Now.AddSeconds(5);
        var second = await service.GetOrCreateActivePlanAsync(1);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Version, second.Version);
        Assert.Single(await db.DeliveryRoutingPlans.ToListAsync());
        notifications.Verify(x => x.NotifyDeliveryRoutingPlanChanged(1, first.Id, first.Version), Times.Once);
    }

    [Fact]
    public async Task OverduePreparationDoesNotRegeneratePlanOnEveryReadAndKeepsItsUncertainty()
    {
        await using var db = CreateContext();
        db.Branches.Add(CreateBranch());
        var address = new Address { Id = 10, CustomerId = 10, AddressText = "Destino",
            Latitude = 6.3m, Longitude = -75.57m };
        db.Addresses.Add(address);
        db.Orders.Add(new Order { Id = 20, BranchId = 1, TakenById = 1,
            Type = OrderType.Delivery, Status = OrderStatus.InPreparation,
            AddressId = address.Id, Address = address, CreatedAt = Now.AddMinutes(-65) });
        await db.SaveChangesAsync();
        var clock = new FakeClock(Now);
        var options = Options.Create(new DeliveryRoutingOptions());
        var service = new DeliveryRoutingPlanService(db, clock, Mock.Of<IRoutingCostMatrixProvider>(),
            Mock.Of<IDeliveryRouteOptimizer>(), new SenorArroz.Application.Common.Services.KitchenPreparationEstimator(db, options),
            Mock.Of<IDeliverymanAvailabilityService>(), Mock.Of<IGoogleRoutesDrivingMetricsService>(),
            Mock.Of<IOrderNotificationService>(), options, Mock.Of<ILogger<DeliveryRoutingPlanService>>());
        var first = await service.GetOrCreateActivePlanAsync(1);
        clock.UtcNow = Now.AddSeconds(5);
        var second = await service.GetOrCreateActivePlanAsync(1);
        Assert.Equal(first.Version, second.Version);
        var stop = Assert.Single(second.UnroutedOrders);
        Assert.Equal("low", stop.PreparationConfidence);
        Assert.Equal(.5, stop.ReadyWithinWindowProbability);
        Assert.NotNull(stop.ConservativeReadyAtUtc);
    }

    [Fact]
    public async Task GetPlan_CreatesNewVersion_WhenOperationalInputsChange()
    {
        await using var db = CreateContext();
        db.Branches.Add(CreateBranch());
        await db.SaveChangesAsync();
        var clock = new FakeClock(Now);
        var notifications = new Mock<IOrderNotificationService>();
        var service = CreateService(db, clock, notifications);
        var first = await service.GetOrCreateActivePlanAsync(1);
        db.Orders.Add(new Order
        {
            Id = 20,
            BranchId = 1,
            TakenById = 1,
            Type = OrderType.Delivery,
            Status = OrderStatus.Taken,
            CreatedAt = Now,
        });
        await db.SaveChangesAsync();

        var second = await service.GetOrCreateActivePlanAsync(1);

        Assert.Equal(first.Version + 1, second.Version);
        Assert.Equal(2, await db.DeliveryRoutingPlans.CountAsync());
        Assert.Equal(DeliveryRoutingPlanStatus.Superseded,
            await db.DeliveryRoutingPlans.Where(x => x.Id == first.Id).Select(x => x.Status).SingleAsync());
        notifications.Verify(x => x.NotifyDeliveryRoutingPlanChanged(1, It.IsAny<int>(), It.IsAny<long>()), Times.Exactly(2));
    }

    private static ApplicationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options,
            currentTenant: TestTenantContext.Default,
            tenantExecutionContext: TestTenantContext.Default);

    [Fact]
    public async Task AutomaticExceptionAndReservationPrioritySurviveReloadAndPreview()
    {
        await using var db=CreateContext();
        var branch=CreateBranch();
        branch.Latitude=6.308047m;
        branch.Longitude=-75.574383m;
        db.Branches.Add(branch);
        (int Id,decimal Lat,decimal Lon)[] points=[(18,6.377581m,-75.446200m),(19,6.309520m,-75.559221m),(20,6.288625m,-75.573932m)];
        foreach(var point in points)
        {
            var address=new Address {Id=point.Id,CustomerId=1,AddressText=$"Destino {point.Id}",Latitude=point.Lat,Longitude=point.Lon};
            db.Addresses.Add(address);
            db.Orders.Add(new Order {Id=point.Id,BranchId=1,TakenById=1,AddressId=point.Id,Address=address,
                Type=point.Id==19 ? OrderType.Reservation : OrderType.Delivery,Status=OrderStatus.Ready,
                CreatedAt=point.Id==19 ? Now.AddDays(-2) : Now.AddMinutes(-50+point.Id-18),
                ReservedFor=point.Id==19 ? Now.AddMinutes(35) : null});
        }
        await db.SaveChangesAsync();
        var options=Options.Create(new DeliveryRoutingOptions {MaximumFinalistsToValidate=0,SolverTimeLimitMs=500});
        var availability=new Mock<IDeliverymanAvailabilityService>();
        availability.Setup(service=>service.GetCapacityAsync(1,It.IsAny<double>(),It.IsAny<double>(),It.IsAny<DateTime>(),It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveryRoutingCapacity([new RoutingVehicleSlot(0),new RoutingVehicleSlot(0)],2,0,[]));
        var service=new DeliveryRoutingPlanService(db,new FakeClock(Now),new SenorArroz.Infrastructure.Services.ApproximateRoutingCostMatrixProvider(options),
            new SenorArroz.Infrastructure.Services.OrToolsDeliveryRouteOptimizer(options),new SenorArroz.Application.Common.Services.KitchenPreparationEstimator(db,options),availability.Object,
            Mock.Of<IGoogleRoutesDrivingMetricsService>(),Mock.Of<IOrderNotificationService>(),options,Mock.Of<ILogger<DeliveryRoutingPlanService>>());
        var plan=await service.GetOrCreateActivePlanAsync(1);
        var reload=await service.GetOrCreateActivePlanAsync(1);
        var preview=await service.PreviewAsync(1,[19,18]);
        var distant=Assert.Single(plan.Proposals.SelectMany(route=>route.Stops),stop=>stop.OrderId==18);
        Assert.NotNull(distant.DeliveryTimeLimitSeconds);
        Assert.Equal(plan.Version,reload.Version);
        Assert.Equal(distant.DeliveryTimeLimitSeconds,reload.Proposals.SelectMany(route=>route.Stops).Single(stop=>stop.OrderId==18).DeliveryTimeLimitSeconds);
        Assert.Equal(distant.DeliveryTimeLimitSeconds,preview.Stops.Single(stop=>stop.OrderId==18).DeliveryTimeLimitSeconds);
        var reservation=preview.Stops.Single(stop=>stop.OrderId==19);
        Assert.Equal(Now,reservation.PriorityAnchorUtc);
        Assert.Null(reservation.DeliveryTimeLimitSeconds);
        Assert.All(db.Orders,order=>Assert.Null(order.DeliveryRouteId));
    }

    private static Branch CreateBranch() => new()
    {
        Id = 1,
        Name = "Principal",
        Address = "Sucursal",
        Phone1 = "3000000000",
    };

    private static DeliveryRoutingPlanService CreateService(
        ApplicationDbContext db,
        FakeClock clock,
        Mock<IOrderNotificationService> notifications)
    {
        var estimator = new Mock<IKitchenPreparationEstimator>();
        estimator
            .Setup(x => x.EstimateAsync(
                It.IsAny<int>(),
                It.IsAny<IReadOnlyCollection<int>>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .Returns((int _, IReadOnlyCollection<int> orderIds, DateTime nowUtc, CancellationToken _) =>
                Task.FromResult<IReadOnlyDictionary<int, KitchenPreparationEstimate>>(
                    orderIds.ToDictionary(id => id, _ => new KitchenPreparationEstimate(nowUtc, "low"))));

        return new DeliveryRoutingPlanService(
            db,
            clock,
            Mock.Of<IRoutingCostMatrixProvider>(),
            Mock.Of<IDeliveryRouteOptimizer>(),
            estimator.Object,
            Mock.Of<IDeliverymanAvailabilityService>(),
            Mock.Of<IGoogleRoutesDrivingMetricsService>(),
            notifications.Object,
            Options.Create(new DeliveryRoutingOptions()),
            Mock.Of<ILogger<DeliveryRoutingPlanService>>());
    }
}

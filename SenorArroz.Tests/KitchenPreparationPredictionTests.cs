using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Tests;

public sealed class KitchenPreparationPredictionTests
{
    private static readonly DateTime Now = new(2026, 10, 17, 17, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-10-17T17:00:00Z")]
    [InlineData("2026-10-17T17:00:00+00:00")]
    [InlineData("2026-10-17T12:00:00-05:00")]
    public void StatusTimeOffsetsAreNormalizedToUtc(string timestamp)
    {
        var order = new SenorArroz.Domain.Entities.Order { StatusTimes = "{\"ready\":\"" + timestamp + "\"}" };
        var ready = order.GetStatusTimes()["ready"];
        Assert.Equal(Now, ready);
        Assert.Equal(DateTimeKind.Utc, ready.Kind);
    }

    [Fact]
    public async Task RemainingTimeConditionsOnElapsedPreparationAndRejectsOtherBranchHistory()
    {
        await using var db = CreateDb();
        for (var i = 1; i <= 12; i++)
        {
            var order = Order(i, Now.AddDays(-1));
            order.Status = OrderStatus.Delivered;
            order.AddStatusTime(OrderStatus.InPreparation, order.CreatedAt.AddMinutes(5));
            order.AddStatusTime(OrderStatus.Ready, order.CreatedAt.AddMinutes(i <= 6 ? 10 : 25));
            db.Orders.Add(order);
            var other = Order(i + 100, Now.AddDays(-1));
            other.BranchId = 2;
            other.AddStatusTime(OrderStatus.Ready, other.CreatedAt.AddSeconds(1));
            db.Orders.Add(other);
        }
        var current = Order(30, Now.AddMinutes(-18));
        current.AddStatusTime(OrderStatus.InPreparation, Now.AddMinutes(-10));
        db.Orders.Add(current);
        await db.SaveChangesAsync();
        var result = (await Service(db).EstimateAsync(1, [30], Now))[30];
        Assert.Equal(Now.AddMinutes(10), result.EstimatedReadyAtUtc);
        Assert.Equal(12, result.SampleSize);
        Assert.InRange(result.ReadyWithinWindowProbability, 0, 1);
        Assert.Equal("high", result.Confidence);
    }

    [Fact]
    public async Task OverdueFoodNeverBecomesReadyWithoutTheKitchenTransition()
    {
        await using var db = CreateDb();
        db.Orders.Add(Order(1, Now.AddHours(-3)));
        await db.SaveChangesAsync();
        var first = (await Service(db).EstimateAsync(1, [1], Now))[1];
        var next = (await Service(db).EstimateAsync(1, [1], Now.AddMinutes(10)))[1];
        Assert.True(first.EstimatedReadyAtUtc > Now);
        Assert.True(next.EstimatedReadyAtUtc > Now.AddMinutes(10));
        Assert.Equal("low", next.Confidence);
        Assert.True(next.ReadyWithinWindowProbability < .6);
    }

    [Fact]
    public async Task OverdueFallbackIsStableBetweenReadsButNeverPretendsFoodIsReady()
    {
        await using var db = CreateDb();
        db.Orders.Add(Order(1, Now.AddMinutes(-65)));
        await db.SaveChangesAsync();
        var first = (await Service(db).EstimateAsync(1, [1], Now))[1];
        var next = (await Service(db).EstimateAsync(1, [1], Now.AddSeconds(5)))[1];
        Assert.Equal(first.EstimatedReadyAtUtc, next.EstimatedReadyAtUtc);
        Assert.Equal(first.ConservativeReadyAtUtc, next.ConservativeReadyAtUtc);
        Assert.True(next.EstimatedReadyAtUtc > Now.AddSeconds(5));
    }

    [Fact]
    public async Task OneFastHistoricalOrderCannotPromiseAHighChanceOfReadiness()
    {
        await using var db = CreateDb();
        var history = Order(1, Now.AddDays(-1));
        history.Status = OrderStatus.Delivered;
        history.AddStatusTime(OrderStatus.InPreparation, history.CreatedAt);
        history.AddStatusTime(OrderStatus.Ready, history.CreatedAt.AddMinutes(10));
        db.Orders.Add(history);
        db.Orders.Add(Order(2, Now.AddMinutes(-5)));
        await db.SaveChangesAsync();
        var estimate = (await Service(db).EstimateAsync(1, [2], Now))[2];
        Assert.Equal("low", estimate.Confidence);
        Assert.True(estimate.ReadyWithinWindowProbability < .6);
    }

    [Fact]
    public async Task FutureReservationUsesPreparationAnchorAndReadyHasConfirmedProbability()
    {
        await using var db = CreateDb();
        var reservation = Order(1, Now.AddDays(-1));
        reservation.Type = OrderType.Reservation;
        reservation.PrepareAt = Now.AddHours(3);
        db.Orders.Add(reservation);
        var ready = Order(2, Now.AddMinutes(-20));
        ready.Status = OrderStatus.Ready;
        db.Orders.Add(ready);
        await db.SaveChangesAsync();
        var result = await Service(db).EstimateAsync(1, [1, 2], Now);
        Assert.True(result[1].EstimatedReadyAtUtc > reservation.PrepareAt);
        Assert.Equal(1, result[2].ReadyWithinWindowProbability);
        Assert.Equal("confirmed", result[2].Confidence);
    }

    [PostgreSqlIntegrationFact]
    public async Task ConfirmedSelectionsSkipHistoryButMixedSelectionsStillPredict()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var reads = new ReadCounter();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(postgres.GetConnectionString()).AddInterceptors(reads).Options,
            currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
        await db.Database.EnsureCreatedAsync();
        db.Tenants.Add(new Tenant { Id = 1, Name = "Test", Slug = "test" });
        db.Branches.Add(new Branch { Id = 1, Name = "Test", Address = "Store", Phone1 = "3000000000" });
        db.Users.Add(new User { Id = 1, BranchId = 1, Name = "Test", Email = "test@test.local",
            PasswordHash = "test", Role = UserRole.Cashier, Active = true });
        var ready = Order(1, Now.AddMinutes(-20));
        ready.Status = OrderStatus.Ready;
        var pending = Order(2, Now.AddMinutes(-5));
        var historical = Order(3, Now.AddDays(-1));
        historical.Status = OrderStatus.Delivered;
        historical.AddStatusTime(OrderStatus.InPreparation, historical.CreatedAt);
        historical.AddStatusTime(OrderStatus.Ready, historical.CreatedAt.AddMinutes(10));
        db.Orders.AddRange(ready, pending, historical);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = Service(db);
        reads.Count = 0;
        var confirmed = await service.EstimateAsync(1, [1], Now);
        Assert.Equal(1, reads.Count);
        Assert.Equal(Now, confirmed[1].EstimatedReadyAtUtc);
        Assert.Equal("confirmed", confirmed[1].Confidence);
        Assert.Equal(1, confirmed[1].ReadyWithinWindowProbability);
        Assert.Null(confirmed[1].ConservativeReadyAtUtc);
        Assert.Equal(0, confirmed[1].SampleSize);

        reads.Count = 0;
        var mixed = await service.EstimateAsync(1, [1, 2], Now);
        Assert.Equal(2, reads.Count);
        Assert.Equal(confirmed[1], mixed[1]);
        Assert.Equal(1, mixed[2].SampleSize);
        Assert.True(mixed[2].EstimatedReadyAtUtc > Now);

        reads.Count = 0;
        Assert.Empty(await service.EstimateAsync(1, [999], Now));
        Assert.Equal(1, reads.Count);
        reads.Count = 0;
        Assert.Empty(await service.EstimateAsync(1, [], Now));
        Assert.Equal(0, reads.Count);
    }

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static Order Order(int id, DateTime created) => new()
    { Id = id, BranchId = 1, TakenById = 1, Type = OrderType.Delivery, Status = OrderStatus.InPreparation, CreatedAt = created };
    private static KitchenPreparationEstimator Service(ApplicationDbContext db) => new(db, Options.Create(new DeliveryRoutingOptions()));
    private static ApplicationDbContext CreateDb() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
}

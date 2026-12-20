using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Features.Dashboard.Queries;
using SenorArroz.Application.Features.Dashboard.Services;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Tests;

public class DeliveryDashboardRecentRoutesTests
{
    [Fact]
    public void NormalRangeLimitsRowsBeforeMaterializationAndBreaksTies()
    {
        var driver = new User { Id = 7, Name = "Synthetic driver" };
        var start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var rows = Enumerable.Range(1, 200).Select(i => new DeliveryRoute
        {
            Id = i, DeliverymanId = 7, Deliveryman = driver,
            CompletedAtUtc = start.AddMinutes(i / 2),
            ActualDurationSeconds = 600, MetaDurationSeconds = 500,
            PlannedDistanceMeters = 1000, ReturnToBranchMeters = 200
        }).AsQueryable();

        var result = GetDashboardDeliveryHandler.BuildRecentRoutesQuery(rows, false).ToList();
        Assert.Equal(80, result.Count);
        Assert.Equal(Enumerable.Range(121, 80).Reverse(), result.Select(x => x.Id));
        Assert.All(result, x =>
        {
            Assert.Equal(100, x.VarianceSeconds);
            Assert.Equal(1200, x.TotalDistanceMeters);
        });
    }

    [Fact]
    public void ExcludingWednesdaysMustFilterBeforeTakingEighty()
    {
        var driver = new User { Id = 7, Name = "Synthetic driver" };
        // 2026-12-02 is Wednesday in Colombia.
        var wednesday = new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc);
        var rows = Enumerable.Range(1, 180).Select(i => new DeliveryRoute
        {
            Id = i, DeliverymanId = 7, Deliveryman = driver,
            CompletedAtUtc = (i > 90 ? wednesday : wednesday.AddDays(-1)).AddSeconds(i)
        }).AsQueryable();

        var raw = GetDashboardDeliveryHandler.BuildRecentRoutesQuery(rows, true).ToList();
        Assert.Equal(180, raw.Count);
        var filtered = raw.Where(r => r.CompletedAtUtc.HasValue &&
            DeliveryPerformanceAnalytics.IncludesDay(r.CompletedAtUtc.Value, true)).Take(80);
        Assert.Equal(Enumerable.Range(11, 80).Reverse(), filtered.Select(x => x.Id));
    }

    [Fact]
    public void NpgsqlQueryContainsLimitOnlyForNormalRangeWithoutOpeningConnection()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=synthetic;Username=synthetic;Password=synthetic")
            .Options;
        using var db = new ApplicationDbContext(options, currentTenant: TestTenantContext.Default,
            tenantExecutionContext: TestTenantContext.Default);
        var scoped = db.DeliveryRoutes.AsNoTracking()
            .Where(r => r.Status == DeliveryRouteStatus.Completed && r.CompletedAtUtc != null &&
                r.DeliverymanId == 7 && r.BranchId == 1);
        var normal = GetDashboardDeliveryHandler.BuildRecentRoutesQuery(scoped, false).ToQueryString();
        var excluded = GetDashboardDeliveryHandler.BuildRecentRoutesQuery(scoped, true).ToQueryString();
        Assert.Contains("LIMIT", normal);
        Assert.DoesNotContain("LIMIT", excluded);
        Assert.Contains("ORDER BY", normal);
    }
}

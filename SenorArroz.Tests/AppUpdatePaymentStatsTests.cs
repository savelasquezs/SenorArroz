using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Apps.Commands;
using SenorArroz.Application.Features.Apps.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;

namespace SenorArroz.Tests;

public sealed class AppUpdatePaymentStatsTests
{
    [Fact]
    public async Task CombinedStatsMatchLegacyAggregatesAndPreserveReversalRules()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new ApplicationDbContext(options,
            currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
        db.AppPayments.AddRange(
            new AppPayment { Id = 1, AppId = 1, OrderId = 1, Amount = 12.34m },
            new AppPayment { Id = 2, AppId = 1, OrderId = 1, Amount = 20m, IsSetted = true },
            new AppPayment { Id = 3, AppId = 1, OrderId = 1, Amount = 30m, IsReversed = true },
            new AppPayment { Id = 4, AppId = 1, OrderId = 1, Amount = 40m, IsSetted = true, IsReversed = true },
            new AppPayment { Id = 5, AppId = 2, OrderId = 1, Amount = 99m, IsSetted = true });
        await db.SaveChangesAsync();
        var repo = new AppRepository(db);

        foreach (var appId in new[] { 1, 2, 3 })
        {
            var expected = (await repo.GetTotalAppPaymentsAsync(appId),
                await repo.GetUnsettledAppPaymentsAsync(appId),
                await repo.GetTotalAppPaymentsCountAsync(appId),
                await repo.GetUnsettledAppPaymentsCountAsync(appId));
            Assert.Equal(expected, await repo.GetPaymentStatsAsync(appId));
        }
        Assert.Equal((102.34m, 12.34m, 4, 1), await repo.GetPaymentStatsAsync(1));
        Assert.Equal((99m, 0m, 1, 0), await repo.GetPaymentStatsAsync(2));
        Assert.Equal((0m, 0m, 0, 0), await repo.GetPaymentStatsAsync(3));
    }

    [Fact]
    public async Task UpdateUsesSingleAggregateAndKeepsReturnedStatistics()
    {
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        var bank = new Bank { Id = 7, BranchId = 1 };
        var app = new App { Id = 11, BankId = 7, Bank = bank, Name = "Anterior" };
        var apps = new Mock<IAppRepository>(MockBehavior.Strict);
        var banks = new Mock<IBankRepository>(MockBehavior.Strict);
        apps.Setup(x => x.GetByIdAsync(11, ct)).ReturnsAsync(app);
        banks.Setup(x => x.GetByIdAsync(7, ct)).ReturnsAsync(bank);
        apps.Setup(x => x.NameExistsInBankAsync("Nueva", 7, 11, default)).ReturnsAsync(false);
        apps.Setup(x => x.UpdateAsync(app, ct)).ReturnsAsync(app);
        apps.Setup(x => x.GetPaymentStatsAsync(11, ct)).ReturnsAsync((120m, 20m, 3, 1));
        var user = new Mock<ICurrentUser>();
        user.SetupGet(x => x.Role).Returns(Roles.Admin);
        user.SetupGet(x => x.BranchId).Returns(1);
        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<AppDto>(It.IsAny<object>())).Returns((object value) =>
            new AppDto { Id = ((App)value).Id, Name = ((App)value).Name });
        var handler = new UpdateAppHandler(apps.Object, banks.Object, mapper.Object,
            user.Object, new TestBranchContext(1));

        var result = await handler.Handle(new UpdateAppCommand
            { Id = 11, BankId = 7, Name = "Nueva", Active = false }, ct);

        Assert.Equal("Nueva", result.Name);
        Assert.False(app.Active);
        Assert.Equal((120m, 20m, 3, 1),
            (result.TotalPayments, result.UnsettledPayments, result.TotalPaymentsCount, result.UnsettledPaymentsCount));
        apps.Verify(x => x.GetPaymentStatsAsync(11, ct), Times.Once);
        apps.Verify(x => x.GetTotalAppPaymentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        apps.Verify(x => x.GetUnsettledAppPaymentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        apps.Verify(x => x.GetTotalAppPaymentsCountAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        apps.Verify(x => x.GetUnsettledAppPaymentsCountAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

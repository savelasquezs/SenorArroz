using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Banks.DTOs;
using SenorArroz.Application.Features.Banks.Queries;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public sealed class BankListAppCountsTests
{
    [Fact]
    public async Task Repository_GroupedCountsMatchIndividualCountsAndExcludeUnrequestedBanks()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new ApplicationDbContext(options,
            currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
        var branch = new Branch { Id = 1, Name = "Sucursal", Address = "A", Phone1 = "1" };
        db.Branches.Add(branch);
        db.Banks.AddRange(
            new Bank { Id = 1, BranchId = 1, Name = "Uno", Branch = branch },
            new Bank { Id = 2, BranchId = 1, Name = "Dos", Branch = branch },
            new Bank { Id = 3, BranchId = 1, Name = "Tres", Branch = branch },
            new Bank { Id = 4, BranchId = 1, Name = "Cuatro", Branch = branch });
        db.Apps.AddRange(
            new App { Id = 1, BankId = 1, Name = "A", Active = true },
            new App { Id = 2, BankId = 1, Name = "B", Active = false },
            new App { Id = 3, BankId = 2, Name = "C", Active = false },
            new App { Id = 4, BankId = 4, Name = "D", Active = true });
        await db.SaveChangesAsync();

        var repo = new BankRepository(db);
        var counts = await repo.GetAppCountsAsync([1, 2, 3, 1]);
        foreach (var id in new[] { 1, 2, 3 })
        {
            var expected = (await repo.GetTotalAppsAsync(id), await repo.GetActiveAppsAsync(id));
            Assert.Equal(expected, counts.GetValueOrDefault(id));
        }
        Assert.Equal((2, 1), counts[1]);
        Assert.Equal((1, 0), counts[2]);
        Assert.False(counts.ContainsKey(3));
        Assert.False(counts.ContainsKey(4));
        Assert.Empty(await repo.GetAppCountsAsync([]));
    }

    [Fact]
    public async Task Handler_BatchesOnlyPageIdsAndKeepsBalancesAndEmptyCounts()
    {
        var repository = new Mock<IBankRepository>(MockBehavior.Strict);
        using var source = new CancellationTokenSource();
        var ct = source.Token;
        repository.Setup(x => x.GetPagedAsync(7, null, null, true, 2, 2, "name", "asc", default))
            .ReturnsAsync(new PagedResult<Bank>
            {
                Items = new List<Bank> { new() { Id = 9 }, new() { Id = 5 } },
                Page = 2, PageSize = 2, TotalCount = 6, TotalPages = 3
            });
        repository.Setup(x => x.GetAppCountsAsync(
                It.Is<int[]>(ids => ids.SequenceEqual(new[] { 9, 5 })), ct))
            .ReturnsAsync(new Dictionary<int, (int Total, int Active)> { [9] = (3, 1) });
        repository.Setup(x => x.GetCurrentBalanceAsync(9, ct)).ReturnsAsync(12.34m);
        repository.Setup(x => x.GetCurrentBalanceAsync(5, ct)).ReturnsAsync(-5m);

        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<BankDto>(It.IsAny<object>()))
            .Returns((object bank) => new BankDto { Id = ((Bank)bank).Id });
        var user = new Mock<ICurrentUser>();
        user.SetupGet(x => x.Role).Returns("Cashier");
        var handler = new GetBanksHandler(repository.Object, mapper.Object, user.Object, new TestBranchContext(7));
        var result = await handler.Handle(new GetBanksQuery { Page = 2, PageSize = 2 }, ct);

        Assert.Equal(new[] { 9, 5 }, result.Items.Select(x => x.Id));
        var items = result.Items.ToArray();
        Assert.Equal((3, 1, 12.34m), (items[0].TotalApps, items[0].ActiveApps, items[0].CurrentBalance));
        Assert.Equal((0, 0, -5m), (items[1].TotalApps, items[1].ActiveApps, items[1].CurrentBalance));
        Assert.Equal(6, result.TotalCount);
        Assert.Equal(3, result.TotalPages);
        Assert.Equal(2, result.Page);
        repository.Verify(x => x.GetAppCountsAsync(It.IsAny<int[]>(), ct), Times.Once);
        repository.Verify(x => x.GetTotalAppsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        repository.Verify(x => x.GetActiveAppsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

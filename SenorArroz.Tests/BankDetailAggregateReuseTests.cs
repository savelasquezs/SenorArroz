using AutoMapper;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Banks.DTOs;
using SenorArroz.Application.Features.Banks.Queries;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.Tests;

public sealed class BankDetailAggregateReuseTests
{
    [Theory]
    [InlineData(120, 35, 15, 20, 10, 5)]
    [InlineData(0, 0, 0, 0, 0, 0)]
    [InlineData(0, 0, 40, 5, 0, 0)]
    public async Task DetailReusesLedgerTotalsAndReadsEachAggregateOnce(
        int payments, int deposits, int expenses, int outgoing, int incoming, int deliveryman)
    {
        const int id = 7;
        var bank = new Bank { Id = id, BranchId = 1, Name = "Banco" };
        var repo = new Mock<IBankRepository>(MockBehavior.Strict);
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        repo.Setup(x => x.GetByIdWithAppsAsync(id, ct)).ReturnsAsync(bank);
        repo.Setup(x => x.GetTotalAppsAsync(id, ct)).ReturnsAsync(3);
        repo.Setup(x => x.GetActiveAppsAsync(id, ct)).ReturnsAsync(2);
        repo.Setup(x => x.GetTotalBankPaymentsAsync(id, default)).ReturnsAsync((decimal)payments);
        repo.Setup(x => x.GetTotalReservationDepositsAsync(id, null, ct)).ReturnsAsync((decimal)deposits);
        repo.Setup(x => x.GetTotalExpenseBankPaymentsAsync(id, default)).ReturnsAsync((decimal)expenses);
        repo.Setup(x => x.GetTotalOutgoingTransfersAsync(id, null, default)).ReturnsAsync((decimal)outgoing);
        repo.Setup(x => x.GetTotalIncomingTransfersAsync(id, null, default)).ReturnsAsync((decimal)incoming);
        repo.Setup(x => x.GetTotalDeliverymanBankTransferInAsync(id, null, default)).ReturnsAsync((decimal)deliveryman);
        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<BankDetailDto>(It.IsAny<object>()))
            .Returns(new BankDetailDto { Id = id });
        var user = new Mock<ICurrentUser>();
        user.SetupGet(x => x.Role).Returns(Roles.Admin);
        user.SetupGet(x => x.BranchId).Returns(1);
        var handler = new GetBankDetailHandler(repo.Object, new BankLedgerService(repo.Object),
            mapper.Object, user.Object, new TestBranchContext(1));

        var result = await handler.Handle(new GetBankDetailQuery { Id = id }, ct);

        Assert.NotNull(result);
        Assert.Equal((decimal)payments, result.TotalBankPayments);
        Assert.Equal((decimal)expenses, result.TotalExpenseBankPayments);
        Assert.Equal(result.BalanceBreakdown.BankPaymentsIn, result.TotalBankPayments);
        Assert.Equal(result.BalanceBreakdown.ExpenseBankPaymentsOut, result.TotalExpenseBankPayments);
        Assert.Equal((decimal)(payments + deposits - expenses - outgoing + incoming + deliveryman), result.CurrentBalance);
        Assert.Equal(result.BalanceBreakdown.NetBalance, result.CurrentBalance);
        Assert.Equal(3, result.TotalApps);
        Assert.Equal(2, result.ActiveApps);
        repo.Verify(x => x.GetTotalBankPaymentsAsync(id, It.IsAny<CancellationToken>()), Times.Once);
        repo.Verify(x => x.GetTotalExpenseBankPaymentsAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }
}

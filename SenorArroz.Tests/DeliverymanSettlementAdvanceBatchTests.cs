using Microsoft.EntityFrameworkCore;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;

namespace SenorArroz.Tests;

public sealed class DeliverymanSettlementAdvanceBatchTests
{
    [Fact]
    public async Task Batch_matches_individual_reads_in_requested_order_with_related_entities()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new ApplicationDbContext(options,
            currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
        var branch = new Branch { Id = 1, Name = "Fixture branch", Address = "-", Phone1 = "-" };
        var user = new User
        {
            Id = 1, BranchId = 1, Branch = branch, Name = "Fixture user",
            Email = "fixture@example.test", Phone = "1", PasswordHash = "fixture"
        };
        var bank = new Bank { Id = 1, BranchId = 1, Name = "Fixture bank", Active = true, Branch = branch };
        var cash = new DeliverymanAdvance
        {
            Id = 11, DeliverymanId = 1, CreatedBy = 1, BranchId = 1,
            Deliveryman = user, Creator = user, Branch = branch, Amount = 100m,
            PaymentMethod = DeliverymanAdvancePaymentMethod.Cash
        };
        var transfer = new DeliverymanAdvance
        {
            Id = 12, DeliverymanId = 1, CreatedBy = 1, BranchId = 1,
            Deliveryman = user, Creator = user, Branch = branch, Amount = 250m,
            PaymentMethod = DeliverymanAdvancePaymentMethod.BankTransfer, BankId = 1, Bank = bank
        };
        var unrelated = new DeliverymanAdvance
        {
            Id = 13, DeliverymanId = 1, CreatedBy = 1, BranchId = 1,
            Deliveryman = user, Creator = user, Branch = branch, Amount = 900m
        };
        db.AddRange(branch, user, bank, cash, transfer, unrelated);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var repo = new DeliverymanAdvanceRepository(db);
        int[] ids = [12, 999, 11];
        var expected = new List<DeliverymanAdvance>();
        foreach (var id in ids)
        {
            var entity = await repo.GetByIdAsync(id);
            if (entity != null) expected.Add(entity);
        }

        var actual = await repo.GetByIdsAsync(ids);
        Assert.Equal(new[] { 12, 11 }, actual.Select(a => a.Id).ToArray());
        Assert.Equal(expected.Select(a => (a.Id, a.Amount, a.PaymentMethod, a.Deliveryman.Name,
                a.Creator.Name, a.Branch.Name, a.Bank?.Name)).ToArray(),
            actual.Select(a => (a.Id, a.Amount, a.PaymentMethod, a.Deliveryman.Name,
                a.Creator.Name, a.Branch.Name, a.Bank?.Name)).ToArray());
        Assert.Equal("Fixture bank", actual[0].Bank?.Name);
        Assert.Null(actual[1].Bank);
        Assert.Empty(await repo.GetByIdsAsync([]));
        Assert.Empty(await repo.GetByIdsAsync([999]));
    }
}

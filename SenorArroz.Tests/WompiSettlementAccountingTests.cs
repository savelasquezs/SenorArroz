using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.AppPayments.Commands;
using SenorArroz.Application.Features.CashRegister.DTOs;
using SenorArroz.Application.Features.CashRegister.Helpers;
using SenorArroz.Application.Features.CashRegister.Queries;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;

namespace SenorArroz.Tests;

public sealed class WompiSettlementAccountingTests
{
    private static readonly DateTime SaleAt = new(2026, 12, 6, 18, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PaidAt = SaleAt.AddDays(1);
    private sealed class Actor : ICurrentUser
    {
        public int Id => 1;
        public string Role => Roles.Admin;
        public int BranchId => 1;
        public bool IsAuthenticated => true;
    }
    private sealed record Clock(DateTime UtcNow) : IClock;

    private static ApplicationDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);

    [Fact]
    public async Task PostgreSql_settlement_rolls_back_commission_and_payment_when_bank_insert_fails()
    {
        var localConnection = Environment.GetEnvironmentVariable("WOMPI_TEST_CONNECTION");
        await using var container = localConnection is null
            ? new Testcontainers.PostgreSql.PostgreSqlBuilder("postgres:16-alpine").Build() : null;
        if (container is not null) await container.StartAsync();
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(localConnection ?? container!.GetConnectionString());
        var database = "wompi_test_" + Guid.NewGuid().ToString("N");
        await using (var admin = new Npgsql.NpgsqlConnection(connection.ConnectionString))
        {
            await admin.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand($"CREATE DATABASE {database}", admin);
            await command.ExecuteNonQueryAsync();
        }
        connection.Database = database;
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var db = new ApplicationDbContext(options, currentTenant: TestTenantContext.Default,
            tenantExecutionContext: TestTenantContext.Default);
        await db.Database.EnsureCreatedAsync();
        db.Tenants.Add(new Tenant { Id = 1, Name = "Test", Slug = "test" });
        await db.SaveChangesAsync();
        await Seed(db);
        // Exercise the real PostgreSQL query translation as well as the transaction.
        Assert.Equal(61000m, (await CashRegisterUnsettledAppsHelper.LoadUnsettledForBranchAsync(db, 1, default)).Total);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_wompi_bank_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'simulated bank insert failure'; END $$;
            CREATE TRIGGER reject_wompi_bank_insert BEFORE INSERT ON bank_payment
            FOR EACH ROW EXECUTE FUNCTION reject_wompi_bank_insert();
            """);
        await Assert.ThrowsAsync<DbUpdateException>(() => Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = 57000 }, default));
        db.ChangeTracker.Clear();
        Assert.False((await db.AppPayments.SingleAsync()).IsSetted);
        Assert.Empty(await db.ExpenseHeaders.ToListAsync());
        Assert.Empty(await db.ExpenseBankPayments.ToListAsync());
        Assert.Empty(await db.BankPayments.ToListAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_wompi_bank_insert ON bank_payment");
        await Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = 57000 }, default);
        Assert.Equal(4000m, (await db.ExpenseHeaders.SingleAsync()).Total);
        Assert.Equal(61000m, (await db.BankPayments.SingleAsync()).Amount);
        Assert.Equal(0m, (await CashRegisterUnsettledAppsHelper.LoadUnsettledForBranchAsync(db, 1, default)).Total);
    }

    private static async Task Seed(ApplicationDbContext db, int count = 1)
    {
        var branch = new Branch { Id = 1, Name = "Santander", Address = "-", Phone1 = "-" };
        var bank = new Bank { Id = 1, Branch = branch, Name = "Bancolombia", Active = true };
        var actor = new User { Id = 1, Branch = branch, Name = "Caja", Email = "caja@test.local", Phone = "1", PasswordHash = "x" };
        var app = new App { Id = 1, Bank = bank, Name = "Wompi" };
        db.AddRange(branch, bank, actor, app,
            new WompiPaymentIntegration { Branch = branch, FinancialApp = app });
        for (var id = 1; id <= count; id++)
        {
            var order = new Order
            {
                Id = id, Branch = branch, TakenBy = actor, Status = OrderStatus.Delivered,
                Type = OrderType.Delivery, Total = 61000, StatusTimes = "{}", CreatedAt = SaleAt, UpdatedAt = SaleAt
            };
            db.Add(new AppPayment
            {
                Id = id, Order = order, App = app, Amount = 61000, ExpectedNetAmount = 57340,
                CreatedAt = SaleAt, UpdatedAt = SaleAt
            });
        }
        await db.SaveChangesAsync();
    }

    private static SettleMultipleAppPaymentsHandler Settle(ApplicationDbContext db) =>
        new(db, new Actor(), new TestBranchContext(), new Clock(PaidAt));

    private static async Task<CashRegisterExpectedDto> Expected(ApplicationDbContext db, DateTime asOf, CashRegisterClosure? last = null)
    {
        var closures = new Mock<ICashRegisterClosureRepository>();
        closures.Setup(x => x.GetLastByBranchAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(last);
        var banks = new Mock<IBankRepository>();
        banks.Setup(x => x.GetByBranchIdAsync(1, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(await db.Banks.ToListAsync());
        return await new GetCashRegisterExpectedHandler(closures.Object, banks.Object, db, new Actor(), new Clock(asOf))
            .Handle(new GetCashRegisterExpectedQuery { BranchId = 1 }, default);
    }

    [Fact]
    public async Task Pending_Wompi_keeps_gross_and_does_not_recognize_estimated_commission()
    {
        await using var db = CreateDb();
        await Seed(db);
        var expected = await Expected(db, SaleAt.AddHours(1));
        Assert.Equal(61000m, expected.ExpectedGlobalTotal);
        Assert.Equal(61000m, expected.UnsettledAppsTotal);
        Assert.Equal(0m, expected.ExpensesInPeriodTotal);
        Assert.Empty(await db.ExpenseHeaders.ToListAsync());
        Assert.Equal(61000m, await new AppPaymentRepository(db).GetUnsettledAmountByAppAsync(1));
    }

    [Fact]
    public async Task Next_day_settlement_recognizes_only_actual_commission_and_net_bank_increase()
    {
        await using var db = CreateDb();
        await Seed(db);
        var closure = new CashRegisterClosure
        {
            BranchId = 1, ClosedAt = SaleAt.AddHours(2), ClosingCash = 0,
            PendingAppPaymentsSnapshot = CashRegisterUnsettledAppsHelper.SerializeSnapshot(
                [new UnsettledAppLineDto { AppId = 1, AppName = "Wompi", Amount = 61000 }])
        };
        await Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = 57000 }, default);
        var result = await Expected(db, PaidAt.AddHours(1), closure);
        Assert.Equal(0m, result.SalesInPeriodTotal);
        Assert.Equal(4000m, result.ExpensesInPeriodTotal);
        Assert.Equal(57000m, result.ExpectedGlobalTotal);
        Assert.Equal(57000m, Assert.Single(result.Banks).ExpectedBalance);
        Assert.Equal(0m, result.UnsettledAppsTotal);
        var expense = await db.ExpenseHeaders.Include(x => x.ExpenseDetails).ThenInclude(x => x.Expense)
            .Include(x => x.ExpenseBankPayments).SingleAsync();
        Assert.Equal(PaidAt, expense.CreatedAt);
        Assert.Equal(4000m, expense.Total);
        Assert.Equal("Comisión Wompi", Assert.Single(expense.ExpenseDetails).Expense.Name);
        Assert.Equal(1, Assert.Single(expense.ExpenseBankPayments).BankId);
        Assert.Equal(4000m, Assert.Single(expense.ExpenseBankPayments).Amount);
        Assert.Equal(57000m, (await db.AppPayments.SingleAsync()).ActualSettledAmount);
        Assert.Equal(61000m, (await db.BankPayments.SingleAsync()).Amount);
        await Assert.ThrowsAsync<BusinessException>(() => Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = 57000 }, default));
        Assert.Single(await db.ExpenseHeaders.ToListAsync());
    }

    [Theory]
    [InlineData(62000)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(57000.5)]
    public async Task Invalid_actual_does_not_write_any_settlement(decimal actual)
    {
        await using var db = CreateDb();
        await Seed(db);
        await Assert.ThrowsAsync<BusinessException>(() => Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = actual }, default));
        Assert.False((await db.AppPayments.SingleAsync()).IsSetted);
        Assert.Empty(await db.ExpenseHeaders.ToListAsync());
        Assert.Empty(await db.BankPayments.ToListAsync());
    }

    [Fact]
    public async Task Actual_amount_is_required_even_without_a_net_estimate()
    {
        await using var db = CreateDb();
        await Seed(db);
        (await db.AppPayments.SingleAsync()).ExpectedNetAmount = null;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BusinessException>(() => Settle(db).Handle(new() { PaymentIds = [1] }, default));
    }

    [Fact]
    public async Task No_fee_creates_no_expense()
    {
        await using var db = CreateDb();
        await Seed(db);
        await Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = 61000 }, default);
        Assert.Empty(await db.ExpenseHeaders.ToListAsync());
        Assert.Equal(61000m, (await db.BankPayments.SingleAsync()).Amount);
    }

    [Fact]
    public async Task Partial_batch_reversal_removes_only_its_gross_credit_and_commission()
    {
        await using var db = CreateDb();
        await Seed(db, 2);
        await Settle(db).Handle(new() { PaymentIds = [1, 2], ActualAmount = 114001 }, default);
        Assert.Equal(7999m, await db.ExpenseHeaders.SumAsync(x => x.Total));
        await new UnsettleAppPaymentHandler(new AppPaymentRepository(db), db, new Actor(), new TestBranchContext())
            .Handle(new() { Id = 1 }, default);
        Assert.Equal(61000m, (await db.BankPayments.SingleAsync()).Amount);
        Assert.Equal("[2]", (await db.BankPayments.SingleAsync()).AppSettlementSourcePaymentIds);
        Assert.False((await db.AppPayments.SingleAsync(x => x.Id == 1)).IsSetted);
        Assert.True((await db.AppPayments.SingleAsync(x => x.Id == 2)).IsSetted);
        Assert.Equal(WompiSettlementAccounting.ExpenseKey(2), (await db.ExpenseHeaders.SingleAsync()).InventoryOperationKey);
    }

    [Fact]
    public async Task Closed_commission_cannot_be_reversed()
    {
        await using var db = CreateDb();
        await Seed(db);
        await Settle(db).Handle(new() { PaymentIds = [1], ActualAmount = 57000 }, default);
        db.CashRegisterClosures.Add(new CashRegisterClosure
        {
            BranchId = 1, CreatedById = 1, ClosedAt = PaidAt.AddHours(1), DenominationCounts = "{}"
        });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BusinessException>(() =>
            new UnsettleAppPaymentHandler(new AppPaymentRepository(db), db, new Actor(), new TestBranchContext())
                .Handle(new() { Id = 1 }, default));
        Assert.True((await db.AppPayments.SingleAsync()).IsSetted);
        Assert.Single(await db.ExpenseHeaders.ToListAsync());
    }
}

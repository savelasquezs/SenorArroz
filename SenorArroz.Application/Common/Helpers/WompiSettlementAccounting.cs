using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Common.Helpers;

public static class WompiSettlementAccounting
{
    public const string ExpenseKeyPrefix = "wompi-settlement:";
    public static string ExpenseKey(int paymentId) => $"{ExpenseKeyPrefix}{paymentId}";

    public static Task<bool> IsWompiAsync(IApplicationDbContext db, int appId, CancellationToken ct) =>
        db.WompiPaymentIntegrations.AnyAsync(x => x.FinancialAppId == appId, ct);

    // The invoice idempotency key links the generated commission to its source payment.
    // The existing unique tenant/branch/key index also prevents duplicate commissions.
    public static async Task AddCommissionAsync(
        IApplicationDbContext db, AppPayment payment, decimal actual, int userId, DateTime settledAt, CancellationToken ct)
    {
        var commission = payment.Amount - actual;
        if (commission == 0) return;
        if (commission < 0 || commission != decimal.Truncate(commission) || commission > int.MaxValue)
            throw new BusinessException("La comisión de Wompi debe ser un valor positivo en pesos enteros.");

        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(742091, {payment.TenantId})", ct);

        var expense = await db.Expenses.Include(x => x.Category)
            .FirstOrDefaultAsync(x => x.Name == "Comisión Wompi" && !x.TracksInventory, ct);
        if (expense is null)
        {
            var category = await db.ExpenseCategories.FirstOrDefaultAsync(x => x.Name == "Comisiones financieras", ct)
                ?? new ExpenseCategory { Name = "Comisiones financieras" };
            expense = new Expense { Name = "Comisión Wompi", Category = category };
            db.Expenses.Add(expense);
        }
        var branchId = payment.Order.BranchId;
        var supplier = await db.Suppliers.FirstOrDefaultAsync(x => x.Name == "Wompi" && x.BranchId == branchId, ct)
            ?? new Supplier { Name = "Wompi", BranchId = branchId, Phone = "" };

        db.ExpenseHeaders.Add(new ExpenseHeader
        {
            BranchId = branchId,
            CreatedById = userId,
            Supplier = supplier,
            InventoryOperationKey = ExpenseKey(payment.Id),
            Notes = $"Comisión por liquidación Wompi. Pedido #{payment.OrderId}, pago app #{payment.Id}. Bruto: {payment.Amount}; recibido: {actual}.",
            Total = commission,
            CreatedAt = settledAt,
            UpdatedAt = settledAt,
            ExpenseDetails = [new ExpenseDetail
            {
                Expense = expense, Quantity = 1, Amount = (int)commission, Total = commission,
                CreatedAt = settledAt, UpdatedAt = settledAt
            }],
            ExpenseBankPayments = [new ExpenseBankPayment
            {
                BankId = payment.App.BankId, Amount = commission, CreatedAt = settledAt, UpdatedAt = settledAt
            }]
        });
        // Persist within the settlement transaction so catalog creation is visible to the next allocation.
        await db.SaveChangesAsync(ct);
    }
}

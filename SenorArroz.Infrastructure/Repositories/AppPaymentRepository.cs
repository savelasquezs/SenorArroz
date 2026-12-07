// SenorArroz.Infrastructure/Repositories/AppPaymentRepository.cs
using Microsoft.EntityFrameworkCore;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Common;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.Infrastructure.Repositories;

public class AppPaymentRepository : IAppPaymentRepository
{
    private readonly ApplicationDbContext _context;

    public AppPaymentRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<PagedResult<AppPayment>> GetPagedAsync(
        int? orderId = null,
        int? appId = null,
        bool? settled = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int page = 1,
        int pageSize = 10,
        string sortBy = "createdAt",
        string sortOrder = "desc",
        CancellationToken cancellationToken = default)
    {
        var query = _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.Order)
            .Include(ap => ap.App)
            .ThenInclude(a => a.Bank)
            .ThenInclude(b => b.Branch)
            .AsQueryable();

        if (orderId.HasValue)
            query = query.Where(ap => ap.OrderId == orderId.Value);

        if (appId.HasValue)
            query = query.Where(ap => ap.AppId == appId.Value);

        if (settled.HasValue)
            query = settled.Value
                ? query.Where(ap => ap.IsSetted)
                : query.Where(ap => !ap.IsSetted && !ap.IsReversed);

        if (fromDate.HasValue)
            query = query.Where(ap => ap.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(ap => ap.CreatedAt <= toDate.Value);

        query = sortBy.ToLower() switch
        {
            "amount" => sortOrder.ToLower() == "desc" ? query.OrderByDescending(ap => ap.Amount) : query.OrderBy(ap => ap.Amount),
            "createdat" => sortOrder.ToLower() == "desc" ? query.OrderByDescending(ap => ap.CreatedAt) : query.OrderBy(ap => ap.CreatedAt),
            "app" => sortOrder.ToLower() == "desc" ? query.OrderByDescending(ap => ap.App.Name) : query.OrderBy(ap => ap.App.Name),
            "order" => sortOrder.ToLower() == "desc" ? query.OrderByDescending(ap => ap.OrderId) : query.OrderBy(ap => ap.OrderId),
            "settled" => sortOrder.ToLower() == "desc" ? query.OrderByDescending(ap => ap.IsSetted) : query.OrderBy(ap => ap.IsSetted),
            _ => query.OrderByDescending(ap => ap.CreatedAt)
        };

        return await query.ToPagedResultAsync(page, pageSize, cancellationToken);
    }

    public async Task<IEnumerable<AppPayment>> GetByOrderIdAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.App)
            .ThenInclude(a => a.Bank)
            .ThenInclude(b => b.Branch)
            .Where(ap => ap.OrderId == orderId)
            .OrderBy(ap => ap.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IEnumerable<AppPayment>> GetByAppIdAsync(int appId, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.Order)
            .Where(ap => ap.AppId == appId)
            .OrderByDescending(ap => ap.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IEnumerable<AppPayment>> GetUnsettledAsync(CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.App)
            .ThenInclude(a => a.Bank)
            .ThenInclude(b => b.Branch)
            .Include(ap => ap.Order)
            .Where(ap => !ap.IsSetted && !ap.IsReversed)
            .OrderBy(ap => ap.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IEnumerable<AppPayment>> GetUnsettledByAppIdAsync(int appId, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.App)
            .ThenInclude(a => a.Bank)
            .ThenInclude(b => b.Branch)
            .Include(ap => ap.Order)
            .Where(ap => ap.AppId == appId && !ap.IsSetted && !ap.IsReversed)
            .OrderBy(ap => ap.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IEnumerable<AppPayment>> GetUnsettledByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.App)
            .ThenInclude(a => a.Bank)
            .ThenInclude(b => b.Branch)
            .Include(ap => ap.Order)
            .Where(ap => !ap.IsSetted
                         && !ap.IsReversed
                         && ap.CreatedAt >= fromDate
                         && ap.CreatedAt <= toDate)
            .OrderBy(ap => ap.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<AppPayment?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .AsNoTracking()
            .Include(ap => ap.Order)
            .Include(ap => ap.App)
            .ThenInclude(a => a.Bank)
            .ThenInclude(b => b.Branch)
            .FirstOrDefaultAsync(ap => ap.Id == id, cancellationToken);
    }

    public async Task<AppPayment> CreateAsync(AppPayment appPayment, CancellationToken cancellationToken = default)
    {
        _context.AppPayments.Add(appPayment);
        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(appPayment.Id, cancellationToken) ?? appPayment;
    }

    public async Task<AppPayment> UpdateAsync(AppPayment appPayment, CancellationToken cancellationToken = default)
    {
        var tracked = await _context.AppPayments.FindAsync([appPayment.Id], cancellationToken)
            ?? throw new SenorArroz.Domain.Exceptions.NotFoundException("Pago no encontrado");
        tracked.Amount = appPayment.Amount;
        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(appPayment.Id, cancellationToken) ?? appPayment;
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var appPayment = await _context.AppPayments.FindAsync([id], cancellationToken);
        if (appPayment == null)
            return false;

        _context.AppPayments.Remove(appPayment);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments.AnyAsync(ap => ap.Id == id, cancellationToken);
    }

    public async Task<bool> SettlePaymentsAsync(IEnumerable<int> paymentIds, CancellationToken cancellationToken = default)
    {
        var payments = await _context.AppPayments
            .Where(ap => paymentIds.Contains(ap.Id) && !ap.IsReversed)
            .ToListAsync(cancellationToken);

        if (!payments.Any())
            return false;

        foreach (var payment in payments)
            payment.IsSetted = true;

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> UnsettlePaymentsAsync(IEnumerable<int> paymentIds, CancellationToken cancellationToken = default)
    {
        var payments = await _context.AppPayments
            .Where(ap => paymentIds.Contains(ap.Id) && !ap.IsReversed)
            .ToListAsync(cancellationToken);

        if (!payments.Any())
            return false;

        foreach (var payment in payments)
            payment.IsSetted = false;

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<decimal> GetTotalAmountByAppAsync(int appId, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        var query = _context.AppPayments.Where(ap => ap.AppId == appId);

        if (fromDate.HasValue)
            query = query.Where(ap => ap.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(ap => ap.CreatedAt <= toDate.Value);

        return await query.SumAsync(ap => ap.Amount, cancellationToken);
    }

    public async Task<decimal> GetTotalAmountByOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .Where(ap => ap.OrderId == orderId)
            .SumAsync(ap => ap.Amount, cancellationToken);
    }

    public async Task<decimal> GetUnsettledAmountByAppAsync(int appId, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .Where(ap => ap.AppId == appId && !ap.IsSetted && !ap.IsReversed)
            .SumAsync(ap => _context.WompiPaymentIntegrations.Any(w => w.FinancialAppId == ap.AppId)
                ? ap.Amount : ap.ExpectedNetAmount ?? ap.Amount, cancellationToken);
    }

    public async Task<int> GetTotalCountByAppAsync(int appId, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        var query = _context.AppPayments.Where(ap => ap.AppId == appId);

        if (fromDate.HasValue)
            query = query.Where(ap => ap.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(ap => ap.CreatedAt <= toDate.Value);

        return await query.CountAsync(cancellationToken);
    }

    public async Task<int> GetUnsettledCountByAppAsync(int appId, CancellationToken cancellationToken = default)
    {
        return await _context.AppPayments
            .CountAsync(ap => ap.AppId == appId && !ap.IsSetted && !ap.IsReversed, cancellationToken);
    }
}

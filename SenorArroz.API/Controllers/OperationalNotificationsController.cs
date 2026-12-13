using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Controllers;

[ApiController]
[Route("api/operational-notifications")]
[Authorize(Roles = "Admin, Superadmin")]
public sealed class OperationalNotificationsController(IApplicationDbContext db, IBranchContext branches) : ControllerBase
{
    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary(CancellationToken ct)
    {
        var branch = branches.RequireBranch();
        var payments = await db.WompiPaymentAttempts.AsNoTracking()
            .CountAsync(x => x.Order.BranchId == branch && x.RequiresManualReview, ct);
        var tracking = await db.DeliveryTrackingAlerts.AsNoTracking()
            .CountAsync(x => x.BranchId == branch && x.Status == DeliveryTrackingAlertStatus.Active, ct);
        var transfers = await db.InventoryTransfers.AsNoTracking()
            .CountAsync(x => x.DestinationBranchId == branch && x.Status == InventoryTransferStatus.Dispatched, ct);
        return Ok(new { payments, tracking, transfers });
    }
}

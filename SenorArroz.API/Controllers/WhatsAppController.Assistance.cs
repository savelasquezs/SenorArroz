using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Hubs;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Helpers;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    public sealed record AssistanceInput(int ReceivingBranchId, int BranchLineId, bool ReceiverDispatches, int DeliverySurcharge);

    [HttpGet("branch-assistance")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> GetBranchAssistance(CancellationToken ct)
    {
        var branchId = _branchContext.EffectiveBranchId;
        if (branchId is null) return Ok(new { requests = Array.Empty<object>(), branches = Array.Empty<object>(),
            lines = Array.Empty<object>(), defaultSurcharge = WhatsAppAssistance.DefaultSurcharge });

        var canManage = Roles.IsAdminOrSuperadmin(_currentUser.Role);
        var visible = _db.WhatsAppBranchAssistances.AsNoTracking().Where(a =>
            a.TenantId == TenantId && (a.SourceBranchId == branchId || a.ReceivingBranchId == branchId));
        var recent = visible.Where(a => a.Status != "pending" && a.Status != "active")
            .OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Take(40).Select(a => a.Id);
        var requests = await (from a in visible
                              join source in _db.Branches.AsNoTracking() on a.SourceBranchId equals source.Id
                              join receiver in _db.Branches.AsNoTracking() on a.ReceivingBranchId equals receiver.Id
                              join line in _db.WhatsAppBranchSettings.AsNoTracking() on a.BranchLineId equals line.Id
                              where a.Status == "active" || a.Status == "pending"
                                  || canManage && recent.Contains(a.Id)
                              orderby a.Status == "pending" descending, a.Status == "active" descending, a.UpdatedAt descending
                              select new { a.Id, a.SourceBranchId, sourceName = source.Name, a.ReceivingBranchId, receiverName = receiver.Name,
                                  a.BranchLineId, line.CoexistenceEnabled, a.ReceiverDispatches, a.DeliverySurcharge, a.Status, a.UpdatedAt })
            .ToListAsync(ct);

        var branches = await _db.Branches.AsNoTracking()
            .Where(x => x.TenantId == TenantId && x.Id != branchId && x.IsActive)
            .OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        var lines = await _db.WhatsAppBranchSettings.AsNoTracking()
            .Where(x => x.TenantId == TenantId && x.BranchId == branchId && x.IsVerified && x.IsActive)
            .Select(x => new { x.Id, name = x.DisplayPhoneNumber }).ToListAsync(ct);
        var defaultSurcharge = canManage ? await _db.WhatsAppBranchAssistances.AsNoTracking()
            .Where(x => x.TenantId == TenantId && x.SourceBranchId == branchId && x.ReceiverDispatches)
            .OrderByDescending(x => x.Id).Select(x => (int?)x.DeliverySurcharge).FirstOrDefaultAsync(ct) : null;

        return Ok(new { branchId, requests, branches, lines, defaultSurcharge = defaultSurcharge ?? WhatsAppAssistance.DefaultSurcharge });
    }

    [HttpPost("branch-assistance")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> RequestBranchAssistance(AssistanceInput input,
        [FromServices] IHubContext<WhatsAppHub> hub, CancellationToken ct)
    {
        if (input.ReceiverDispatches && !Roles.IsAdminOrSuperadmin(_currentUser.Role)) return Forbid();
        var source = _branchContext.RequireBranch();
        if (input.ReceivingBranchId == source || input.DeliverySurcharge is < 0 or > 1000000)
            return BadRequest(new { message = "Revisa la sucursal de apoyo y el adicional de domicilio." });

        await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        await WhatsAppAssistance.LockAsync(_db, TenantId, ct, exclusive: true);
        if (!await AssistanceBranchesAvailableAsync(source, input.ReceivingBranchId, input.BranchLineId, ct))
            return BadRequest(new { message = "Selecciona una línea verificada y dos sucursales activas." });
        if (await _db.WhatsAppBranchAssistances.AnyAsync(x => x.TenantId == TenantId && x.SourceBranchId == source
            && (x.Status == "pending" || x.Status == "active"), ct))
            return Conflict(new { message = "La sucursal ya tiene una solicitud pendiente o un apoyo activo." });

        var request = new WhatsAppBranchAssistance
        {
            TenantId = TenantId, SourceBranchId = source, ReceivingBranchId = input.ReceivingBranchId,
            BranchLineId = input.BranchLineId, ReceiverDispatches = input.ReceiverDispatches,
            DeliverySurcharge = input.ReceiverDispatches ? input.DeliverySurcharge : 0, RequestedById = _currentUser.Id,
            CreatedAt = _clock.UtcNow, UpdatedAt = _clock.UtcNow
        };
        _db.WhatsAppBranchAssistances.Add(request);
        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        await NotifyAssistanceAsync(hub, request, ct);
        return Ok(new { request.Id });
    }

    [HttpPost("branch-assistance/{id:int}/{operation:regex(^(accept|reject|resume|cancel)$)}")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> ChangeBranchAssistance(int id, string operation,
        [FromServices] IHubContext<WhatsAppHub> hub, CancellationToken ct)
    {
        var branchId = _branchContext.RequireBranch();
        var receiverAction = operation is "accept" or "reject";
        if (operation != "accept" && !Roles.IsAdminOrSuperadmin(_currentUser.Role)) return Forbid();

        await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        await WhatsAppAssistance.LockAsync(_db, TenantId, ct, exclusive: true);
        var request = await _db.WhatsAppBranchAssistances.SingleOrDefaultAsync(x => x.TenantId == TenantId && x.Id == id
            && (receiverAction ? x.ReceivingBranchId == branchId : x.SourceBranchId == branchId), ct);
        if (request is null) return NotFound();
        if (request.Status != (operation == "resume" ? "active" : "pending"))
            return Conflict(new { message = "La solicitud ya fue resuelta." });
        if (operation == "accept" && !await AssistanceBranchesAvailableAsync(request.SourceBranchId, request.ReceivingBranchId, request.BranchLineId, ct))
            return Conflict(new { message = "La línea o una de las sucursales ya no está activa." });

        if (operation is "resume" or "accept")
            await UpdateAssistedConversationsAsync(request, ending: operation == "resume", ct);

        request.Status = operation switch { "accept" => "active", "reject" => "rejected", "resume" => "ended", _ => "cancelled" };
        request.UpdatedAt = _clock.UtcNow;
        if (receiverAction)
        {
            request.DecidedById = _currentUser.Id;
            request.DecidedAt = request.UpdatedAt;
        }
        else
        {
            request.EndedById = _currentUser.Id;
            request.EndedAt = request.UpdatedAt;
        }

        try
        {
            await _db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || PostgresExceptionHelper.IsTransactionConflict(ex))
        {
            return Conflict(new { message = "La atención cambió. Actualiza antes de continuar." });
        }
        await NotifyAssistanceAsync(hub, request, ct);
        return Ok(new { request.Id, request.Status });
    }

    private async Task UpdateAssistedConversationsAsync(WhatsAppBranchAssistance request, bool ending, CancellationToken ct)
    {
        var line = await _db.WhatsAppBranchSettings.AsNoTracking().SingleAsync(x => x.TenantId == TenantId && x.Id == request.BranchLineId, ct);
        var query = WhatsAppAssistance.ForLine(_db, line);
        var sourceUsers = _db.Users.Where(u => u.TenantId == TenantId && u.BranchId == request.SourceBranchId).Select(u => u.Id);
        var assignedToRelease = query.Where(c => c.AssignedUserId.HasValue
            && (ending ? !sourceUsers.Contains(c.AssignedUserId.Value) : request.ReceiverDispatches));
        var now = _clock.UtcNow;
        if (_db.Database.IsRelational())
        {
            await query.ExecuteUpdateAsync(set => set.SetProperty(x => x.AttentionRevision, x => x.AttentionRevision + 1)
                .SetProperty(x => x.UpdatedAt, now), ct);
            await assignedToRelease.ExecuteUpdateAsync(set => set.SetProperty(x => x.AssignedUserId, (int?)null)
                .SetProperty(x => x.HumanAssignedAt, (DateTime?)null)
                .SetProperty(x => x.AttentionMode, WhatsAppAttentionMode.WaitingForHuman)
                .SetProperty(x => x.AttentionModeUpdatedAt, x => x.AttentionModeUpdatedAt > now ? x.AttentionModeUpdatedAt : now)
                .SetProperty(x => x.AttentionModeUpdatedByUserId, _currentUser.Id)
                .SetProperty(x => x.NeedsHumanResponse, true), ct);
            return;
        }
        var releaseIds = await assignedToRelease.Select(x => x.Id).ToListAsync(ct);
        foreach (var conversation in await query.ToListAsync(ct))
        {
            conversation.UpdatedAt = now;
            if (releaseIds.Contains(conversation.Id))
                new SenorArroz.Domain.Services.WhatsAppAttentionService().Release(conversation, _currentUser.Id, now);
            else conversation.AttentionRevision++;
        }
    }

    private async Task<bool> AssistanceBranchesAvailableAsync(int source, int receiver, int lineId, CancellationToken ct) =>
        await _db.Branches.CountAsync(x => x.TenantId == TenantId && x.IsActive && (x.Id == source || x.Id == receiver), ct) == 2
        && await _db.WhatsAppBranchSettings.AnyAsync(x => x.TenantId == TenantId && x.BranchId == source
            && x.Id == lineId && x.IsActive && x.IsVerified, ct);

    private async Task NotifyAssistanceAsync(IHubContext<WhatsAppHub> hub, WhatsAppBranchAssistance request, CancellationToken ct)
    {
        var groups = new[] { request.SourceBranchId, request.ReceivingBranchId }
            .Select(x => TenantRealtimeGroups.BranchRole(TenantId, x, "WhatsApp")).ToArray();
        try { await hub.Clients.Groups(groups).SendAsync("WhatsAppBranchAssistanceChanged", ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not invalidate WhatsApp assistance {AssistanceId}", request.Id); }
    }
}

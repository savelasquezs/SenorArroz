using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Controllers;

[ApiController, Route("api/delivery-cases"), Authorize(Roles = "Deliveryman")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DeliveryCasesController(IApplicationDbContext db, ICurrentUser user, ITenantExecutionContext execution,
    IClock clock, DeliveryCaseMessenger messenger, IDataProtectionProvider protection, IConfiguration? disciplineConfig = null) : ControllerBase
{
    private IQueryable<DeliveryCaseAccess> Mine => db.DeliveryCaseAccesses.Where(x =>
        x.DeliverymanId == user.Id && x.BranchId == user.BranchId && x.RevokedAt == null &&
        x.Incident.DeliverymanId == user.Id && x.Incident.BranchId == user.BranchId &&
        x.Incident.ReviewStatus == DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess &&
        x.Incident.ClassificationReason != DeliveryTrackingEvidencePolicy.RetractedStay);

    private bool IncludesDiscipline => disciplineConfig!=null && DisciplinaryDispatcher.Active(disciplineConfig,user.TenantId) &&
        ControllerContext.HttpContext?.Request.Query["includeDiscipline"].ToString()=="true";
    private IQueryable<DisciplinaryNotice> PrivateNotices(DateTime now) => db.DisciplinaryNotices.Where(x=>
        x.UserId==user.Id && x.RevokedAt==null && x.ExpiresAt>now && (x.Status=="accepted"||x.Status=="delivered") &&
        db.DisciplinaryCases.Any(c=>c.Id==x.CaseId && c.UserId==user.Id && c.BranchId==user.BranchId));

    [HttpGet("summary")]
    public async Task<IActionResult> Summary(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var unread = await Mine.Where(x => x.ReadAt == null && x.ExpiresAt > now).Select(x => 1)
            .Concat(db.EmployeeLeaveRequests.Where(x => x.UserId == user.Id && x.Version > x.LastReadVersion)
                .Select(x => 1)).CountAsync(ct);
        if(IncludesDiscipline)unread+=await PrivateNotices(now).CountAsync(n=>n.AccessedAt==null,ct);
        return Ok(new { unread });
    }

    [HttpGet("inbox")]
    public async Task<IActionResult> Inbox([FromQuery] int page = 1, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        page = Math.Clamp(page, 1, 10000);
        var cases = Mine.Select(x => new { id = x.Id, kind = "case", at = x.ReferredAt,
            unread = x.ReadAt == null && x.ExpiresAt > now, status = x.ExpiresAt > now ? "referred" : "expired",
            support = "", expires = (DateTime?)x.ExpiresAt });
        var leaves = db.EmployeeLeaveRequests.Where(x => x.UserId == user.Id && (x.Version > 1 || x.Version > x.LastReadVersion))
            .Select(x => new { id = x.PublicId, kind = "leave", at = x.UpdatedAt, unread = x.Version > x.LastReadVersion,
                status = x.Status, support = x.SupportStatus, expires = (DateTime?)null });
        if(IncludesDiscipline)cases=cases.Concat(PrivateNotices(now).Select(n=>new {id=n.Id,kind="discipline",at=n.CreatedAt,
            unread=n.AccessedAt==null,status="published",support="",expires=(DateTime?)n.ExpiresAt}));
        var rows = await cases.Concat(leaves).OrderByDescending(x => x.at).ThenBy(x => x.id)
            .Skip((page - 1) * 20).Take(21).ToListAsync(ct);
        var contact = user.TenantId > 0 && page == 1
            ? await messenger.ContactAsync(user.TenantId, user.Id, user.BranchId, ct) : default;
        return Ok(new { items = rows.Take(20), hasMore = rows.Count > 20,
            whatsapp = page != 1 ? null : contact.Verified ? "verified" : contact.Phone == null ? "unavailable" : "confirm",
            ending = contact.Phone?[^4..] });
    }

    [HttpPost("{id:guid}/open")]
    public async Task<IActionResult> Open(Guid id, CancellationToken ct)
    {
        var entry = await Mine.Include(x => x.Incident).SingleOrDefaultAsync(x => x.Id == id, ct);
        return entry == null ? NotFound() : await Display(entry, ct);
    }

    public record ContactRequest(string? Code);

    [HttpPost("contact"), EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> Contact(ContactRequest request, CancellationToken ct)
    {
        var tenant = user.TenantId;
        var owner = user.Id;
        var (phone, verified) = await messenger.ContactAsync(tenant, owner, user.BranchId, ct);
        if (phone == null || verified) return Conflict();
        var tag = DeliveryCaseMessenger.PhoneTag(phone)!;
        var now = clock.UtcNow;
        var row = await db.DeliveryCaseContacts.SingleOrDefaultAsync(x => x.TenantId == tenant && x.UserId == owner, ct);
        var protector = protection.CreateProtector("DeliveryContact.v1", $"{tenant}:{owner}:{tag}");
        if (request.Code == null)
        {
            if (row == null)
            {
                row = new DeliveryCaseContact { TenantId = tenant, UserId = owner };
                db.DeliveryCaseContacts.Add(row);
            }
            if (row.SentAt > now.AddSeconds(-45)) return StatusCode(429);
            if (row.SentAt <= now.AddHours(-1)) row.Sends = 0;
            if (row.Sends >= 5) return StatusCode(429);
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
            row.PhoneTag = tag;
            row.VerifiedAt = null;
            row.Challenge = protector.Protect(code);
            row.Sends++;
            row.SentAt = now;
            row.Attempts = 0;
            row.Revision = Guid.NewGuid();
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Conflict(); }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            { return Conflict(); }
            var result = await messenger.SendEnrollmentAsync(tenant, phone, code, ct);
            return result.Success && !result.OutcomeUncertain ? NoContent() : StatusCode(503);
        }
        if (row?.Challenge == null || row.PhoneTag != tag || row.SentAt <= now.AddMinutes(-5) ||
            row.Attempts >= 5 || request.Code.Length != 6) return BadRequest();
        row.Revision = Guid.NewGuid();
        row.Attempts++;
        string expected;
        try { expected = protector.Unprotect(row.Challenge); }
        catch (CryptographicException) { return BadRequest(); }
        var match = CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(request.Code),
            System.Text.Encoding.UTF8.GetBytes(expected));
        if (match)
        {
            row.VerifiedAt = now;
            row.Challenge = null;
            var waiting = await Mine.Where(x => x.State == "unverified" && x.ExpiresAt > now &&
                x.PhoneTag == tag && x.MessageId == null).ToListAsync(ct);
            foreach (var item in waiting)
            {
                item.State = "pending";
                item.NextAttempt = now;
                item.Revision = Guid.NewGuid();
            }
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        return match ? NoContent() : BadRequest();
    }

    public record ChallengeRequest(Guid Id, string? Code);

    [HttpPost("code"), AllowAnonymous, EnableRateLimiting("auth-sensitive")]
    public Task<IActionResult> Code(ChallengeRequest request, CancellationToken ct) => ChallengeAsync(request, true, ct);

    [HttpPost("verify"), AllowAnonymous, EnableRateLimiting("auth-sensitive")]
    public Task<IActionResult> Verify(ChallengeRequest request, CancellationToken ct) => ChallengeAsync(request, false, ct);

    private async Task<IActionResult> ChallengeAsync(ChallengeRequest request, bool send, CancellationToken ct)
    {
        int tenant;
        using (execution.BeginSystemScope())
            tenant = await db.DeliveryCaseAccesses.IgnoreQueryFilters().Where(x => x.Id == request.Id)
                .Select(x => x.TenantId).SingleOrDefaultAsync(ct);
        if (tenant <= 0) return NotFound();
        using var scope = execution.BeginTenantScope(tenant);
        var entry = await db.DeliveryCaseAccesses.Include(x => x.Incident)
            .SingleOrDefaultAsync(x => x.Id == request.Id && x.TenantId == tenant, ct);
        var now = clock.UtcNow;
        if (entry == null || !DeliveryCaseWorker.CanSend(entry, now) ||
            !await messenger.ValidRecipientAsync(entry, ct)) return NotFound();
        var protector = protection.CreateProtector("DeliveryCase.v1", entry.Id.ToString("N"));
        if (send)
        {
            if (entry.SentAt > now.AddSeconds(-45)) return StatusCode(429);
            if (entry.SentAt <= now.AddHours(-1)) entry.Sends = 0;
            if (entry.Sends >= 5 || await db.DeliveryCaseAccesses.CountAsync(x => x.PhoneTag == entry.PhoneTag &&
                x.SentAt > now.AddMinutes(-1) && x.Id != entry.Id, ct) >= 2) return StatusCode(429);
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
            entry.Challenge = protector.Protect(code);
            entry.CodeUntil = now.AddMinutes(5);
            entry.Attempts = 0;
            entry.SentAt = now;
            entry.Sends++;
            if (!await Save(entry, ct)) return Conflict();
            var result = await messenger.SendAsync(entry, code, ct);
            if (!result.Success || result.OutcomeUncertain) return StatusCode(503);
            return NoContent();
        }
        if (entry.Challenge == null || entry.CodeUntil <= now || entry.Attempts >= 5 || request.Code is not { Length: 6 })
            return BadRequest();
        entry.Attempts++;
        string expected;
        try { expected = protector.Unprotect(entry.Challenge); }
        catch (CryptographicException) { return BadRequest(); }
        if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(request.Code),
            System.Text.Encoding.UTF8.GetBytes(expected)))
        {
            await Save(entry, ct);
            return BadRequest();
        }
        entry.Challenge = null;
        return await Display(entry, ct);
    }

    private async Task<bool> Save(DeliveryCaseAccess row, CancellationToken ct)
    {
        row.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException) { return false; }
    }

    private async Task<IActionResult> Display(DeliveryCaseAccess entry, CancellationToken ct)
    {
        if (!DeliveryCaseWorker.CanSend(entry, clock.UtcNow)) return NotFound();
        var incident = entry.Incident;
        var session = await (from s in db.DeliveryWorkSessions.AsNoTracking()
            join b in db.Branches on s.BranchId equals b.Id
            where s.Id == incident.WorkSessionId && s.DeliverymanId == entry.DeliverymanId && s.BranchId == entry.BranchId
            select new { s.StartedAt, s.EndedAt, b.DeliveryTrackingActiveIntervalSeconds, b.DeliveryTrackingLightIntervalSeconds })
            .SingleOrDefaultAsync(ct);
        if (session == null) return NotFound();
        var day = ColombiaTimeHelper.ColombiaCalendarDayStartUtc(ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(incident.StartedAt));
        var start = new[] { day, incident.StartedAt.AddMinutes(-5), session.StartedAt }.Max();
        var end = new[] { day.AddDays(1).AddTicks(-10), incident.EndedAt.AddMinutes(5), session.EndedAt ?? clock.UtcNow }.Min();
        if (end < start) return NotFound();
        var points = await db.DeliverymanLocations.AsNoTracking()
            .Where(x => x.WorkSessionId == incident.WorkSessionId && x.DeliverymanId == entry.DeliverymanId &&
                x.RecordedAt >= start && x.RecordedAt <= end)
            .OrderBy(x => x.RecordedAt).ThenBy(x => x.Id)
            .Select(x => new { x.RecordedAt, x.Latitude, x.Longitude, x.AccuracyMeters, x.TrackingMode })
            .Take(20001).ToListAsync(ct);
        if (points.Count > 20000) return StatusCode(413);
        var coverage = TrackingCoverage.Calculate(start, end, points.Select(p => (p.RecordedAt, p.TrackingMode)),
            session.DeliveryTrackingActiveIntervalSeconds, session.DeliveryTrackingLightIntervalSeconds);
        var stayContext = incident.IncidentType == DeliveryTrackingIncidentType.Stay
            ? await DeliveryStayContext.LoadAsync(db, incident, ct) : null;
        var now = clock.UtcNow;
        if (!entry.Available(now)) return NotFound();
        entry.ReadAt ??= now;
        entry.LastAccessAt = now;
        entry.Views++;
        if (!await Save(entry, ct)) return Conflict();
        return Ok(new { from = start, to = end, entry.ExpiresAt, serverTime = now, incident.StartedAt,
            endedAt = (stayContext?.EndedAt ?? incident.EndedAt) > end ? end : stayContext?.EndedAt ?? incident.EndedAt, stayContext,
            isStay = incident.IncidentType == DeliveryTrackingIncidentType.Stay,
            incident.CenterLatitude, incident.CenterLongitude, incident.RadiusMeters, incident.AverageAccuracyMeters, points, coverage });
    }
}

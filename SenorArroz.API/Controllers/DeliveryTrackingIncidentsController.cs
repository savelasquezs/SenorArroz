using Microsoft.AspNetCore.SignalR;
using SenorArroz.API.Hubs;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

[ApiController]
[Authorize(Roles = "Superadmin, Admin")]
[Route("api/delivery-tracking-incidents")]
public class DeliveryTrackingIncidentsController : ControllerBase
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branchContext;
    private readonly IClock _clock;
    private readonly IConfiguration? _configuration;
    private readonly IHubContext<OrderHub>? _hub;

    public DeliveryTrackingIncidentsController(
        IApplicationDbContext db,
        ICurrentUser currentUser,
        IBranchContext branchContext,
        IClock clock, IHubContext<OrderHub>? hub = null, IConfiguration? configuration = null)
    {
        _db = db;
        _currentUser = currentUser;
        _branchContext = branchContext;
        _clock = clock;
        _hub = hub;
        _configuration = configuration;
    }

    private sealed class IncidentReview
    {
        public required DeliveryTrackingIncident Incident { get; init; }
        public Guid? CaseId { get; init; }
        public string? CaseState { get; init; }
    }

    private IQueryable<IncidentReview> Reviews()
    {
        var incidents = _db.DeliveryTrackingIncidents.AsNoTracking();
        if (!Services.DisciplinaryDispatcher.IsStaff(_configuration, _currentUser))
            return incidents.Select(i => new IncidentReview { Incident = i, CaseId = null, CaseState = null });

        var links = from source in _db.DisciplinarySources
                    join record in _db.DisciplinaryCases on source.CaseId equals record.Id
                    where source.TenantId == _currentUser.TenantId && record.TenantId == source.TenantId
                          && record.UserId != _currentUser.Id
                    select new { source.IncidentId, record.BranchId, record.UserId, Id = (Guid?)record.Id, record.State };
        return from incident in incidents
               join link in links on new { IncidentId = incident.Id, incident.BranchId, UserId = incident.DeliverymanId }
                   equals new { link.IncidentId, link.BranchId, link.UserId } into matches
               from link in matches.DefaultIfEmpty()
               select new IncidentReview
               {
                   Incident = incident,
                   CaseId = link.Id,
                   CaseState = link.State
               };
    }

    private static IQueryable<IncidentReview> Pending(IQueryable<IncidentReview> query) =>
        query.Where(x => x.CaseId == null && x.Incident.ReviewStatus == DeliveryIncidentReviewStatus.Pending
            && x.Incident.ClassificationReason != DeliveryTrackingEvidencePolicy.RetractedStay);

    private IQueryable<IncidentReview>? FilterReviews(string? status, int? branch, DateTime? from, DateTime? to)
    {
        var query = Reviews();
        if (branch.HasValue)
            query = query.Where(x => x.Incident.BranchId == branch.Value);
        if (from.HasValue)
            query = query.Where(x => x.Incident.StartedAt >= ColombiaTimeHelper.EnsureUtc(from.Value));
        if (to.HasValue)
            query = query.Where(x => x.Incident.StartedAt < ColombiaTimeHelper.EnsureUtc(to.Value));
        if (status == "with_case") return query.Where(x => x.CaseId != null);
        if (!TryParseReviewStatus(status, out var parsed)) return null;
        if (parsed == DeliveryIncidentReviewStatus.Pending) return Pending(query);
        return parsed.HasValue ? query.Where(x => x.Incident.ReviewStatus == parsed.Value) : query;
    }

    [HttpGet("pending-count")]
    public async Task<IActionResult> PendingCount([FromQuery] int? branchId, CancellationToken ct)
    {
        var branch = _branchContext.RequireBranch(branchId);
        var count = await Pending(Reviews()).CountAsync(x => x.Incident.BranchId == branch, ct);
        return Ok(new { count });
    }

    [HttpGet("{id:long}/dispatch")]
    public async Task<IActionResult> Dispatch(long id, CancellationToken ct)
    {
        var entry = await _db.DeliveryCaseAccesses.AsNoTracking()
            .Where(x => x.IncidentId == id)
            .OrderByDescending(x => x.ReferredAt)
            .Select(x => new { x.BranchId, x.State, x.ExpiresAt, x.LastAccessAt,
                retracted = x.Incident.ClassificationReason == DeliveryTrackingEvidencePolicy.RetractedStay })
            .FirstOrDefaultAsync(ct);
        if (entry == null) return NotFound();
        if (!CanAccessBranch(entry.BranchId)) return Forbid();
        return Ok(entry);
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>>> GetAll(
        [FromQuery] int? branchId = null,
        [FromQuery] int? deliverymanId = null,
        [FromQuery] string? incidentType = null,
        [FromQuery] string? reviewStatus = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveBranch(branchId, out var resolvedBranchId))
            return Forbid();
        var query = FilterReviews(reviewStatus, resolvedBranchId, from, to);
        if (query == null)
            return BadRequest(ApiResponse.Error("Estado de revisión inválido."));
        if (!TryParseIncidentType(incidentType, out var parsedIncidentType))
            return BadRequest(ApiResponse.Error("Tipo de incidente inválido."));

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        if (deliverymanId.HasValue)
            query = query.Where(x => x.Incident.DeliverymanId == deliverymanId.Value);
        if (parsedIncidentType.HasValue)
            query = query.Where(x => x.Incident.IncidentType == parsedIncidentType.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        var reviews = await query
            .OrderByDescending(x => x.Incident.StartedAt)
            .ThenByDescending(x => x.Incident.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        var incidents = reviews.Select(x => x.Incident).ToList();
        var names = await LoadNamesAsync(incidents.Select(x => x.DeliverymanId), cancellationToken);
        var branches = await LoadBranchNamesAsync(incidents.Select(x => x.BranchId), cancellationToken);
        var incidentIds = incidents.Select(x => x.Id).ToList();
        var locationStates = await _db.DeliveryIncidentLocationEvidence.AsNoTracking()
            .Where(x => incidentIds.Contains(x.IncidentId))
            .Select(x => new IncidentStateRow(
                x.IncidentId,
                x.Id,
                x.RecordedAt,
                x.GpsEnabled,
                x.InternetAvailable))
            .ToListAsync(cancellationToken);
        var deviceStates = await _db.DeliveryIncidentDeviceEventEvidence.AsNoTracking()
            .Where(x => incidentIds.Contains(x.IncidentId))
            .Select(x => new IncidentStateRow(
                x.IncidentId,
                x.Id,
                x.RecordedAt,
                x.GpsEnabled,
                x.InternetAvailable))
            .ToListAsync(cancellationToken);
        var lastStates = locationStates.Concat(deviceStates).GroupBy(x => x.IncidentId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id)
                    .Select(x => new IncidentLastState(x.IncidentId, x.GpsEnabled, x.InternetAvailable))
                    .First());
        var nowUtc = ColombiaTimeHelper.EnsureUtc(_clock.UtcNow);

        var result = new PagedResult<DeliveryTrackingIncidentListItemDto>
        {
            Items = reviews.Select(review =>
            {
                var incident = review.Incident;
                lastStates.TryGetValue(incident.Id, out var state);
                return new DeliveryTrackingIncidentListItemDto(
                    incident.Id,
                    incident.IncidentType,
                    incident.BranchId,
                    branches.GetValueOrDefault(incident.BranchId, $"Sucursal #{incident.BranchId}"),
                    incident.DeliverymanId,
                    names.GetValueOrDefault(incident.DeliverymanId, $"Domiciliario #{incident.DeliverymanId}"),
                    incident.WorkSessionId,
                    incident.StartedAt,
                    incident.EndedAt,
                    incident.DurationSeconds,
                    incident.InterruptionCause,
                    incident.InterruptionCertainty,
                    incident.StayClassification,
                    incident.FinalClassification,
                    incident.ReviewStatus,
                    incident.OrderId,
                    incident.OrderAddressSnapshot,
                    incident.DistanceToOrderMeters,
                    incident.AverageAccuracyMeters,
                    state?.GpsEnabled,
                    state?.InternetAvailable,
                    incident.EvidenceComplete)
                {
                    DisciplinaryCaseId = review.CaseId,
                    DisciplinaryState = review.CaseState
                };
            }).ToList(),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize),
        };
        return Ok(ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>.SuccessResponse(result));
    }

    /// <summary>Opciones de filtros basadas en los incidentes reales, no en la página actual.</summary>
    [HttpGet("filter-options")]
    public async Task<ActionResult<ApiResponse<DeliveryTrackingIncidentFilterOptionsDto>>> GetFilterOptions(
        [FromQuery] int? branchId = null,
        [FromQuery] string? reviewStatus = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveBranch(branchId, out var resolvedBranchId))
            return Forbid();
        var query = FilterReviews(reviewStatus, resolvedBranchId, from, to);
        if (query == null)
            return BadRequest(ApiResponse.Error("Estado de revisión inválido."));

        var combinations = await query
            .Select(x => new { x.Incident.DeliverymanId, x.Incident.IncidentType })
            .Distinct()
            .ToListAsync(cancellationToken);
        var names = await LoadNamesAsync(combinations.Select(x => x.DeliverymanId), cancellationToken);
        var deliverymen = combinations
            .Select(x => x.DeliverymanId)
            .Distinct()
            .Select(id => new DeliveryTrackingIncidentDeliverymanOptionDto(
                id, names.GetValueOrDefault(id, $"Domiciliario #{id}")))
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToList();
        var typesByDeliveryman = combinations
            .Select(x => new DeliveryTrackingIncidentTypeOptionDto(x.DeliverymanId, x.IncidentType))
            .ToList();

        return Ok(ApiResponse<DeliveryTrackingIncidentFilterOptionsDto>.SuccessResponse(
            new DeliveryTrackingIncidentFilterOptionsDto(deliverymen, typesByDeliveryman)));
    }

    [HttpGet("{id:long}")]
    public async Task<ActionResult<ApiResponse<DeliveryTrackingIncidentDetailDto>>> GetById(
        long id,
        CancellationToken cancellationToken)
    {
        var detail = await Reviews()
            .Where(x => x.Incident.Id == id)
            .Select(x => new
            {
                x.Incident, x.CaseId, x.CaseState,
                DeliverymanName = _db.Users.Where(u => u.Id == x.Incident.DeliverymanId).Select(u => u.Name).FirstOrDefault(),
                BranchName = _db.Branches.Where(b => b.Id == x.Incident.BranchId).Select(b => b.Name).FirstOrDefault(),
                ReviewerName = _db.Users.Where(u => u.Id == x.Incident.ReviewedByUserId).Select(u => u.Name).FirstOrDefault(),
            }).FirstOrDefaultAsync(cancellationToken);
        if (detail is null)
            return NotFound(ApiResponse.Error("Incidente no encontrado."));
        var incident = detail.Incident;
        if (!CanAccessBranch(incident.BranchId))
            return Forbid();

        var locations = await _db.DeliveryIncidentLocationEvidence.AsNoTracking()
            .Where(x => x.IncidentId == id)
            .OrderBy(x => x.RecordedAt)
            .ThenBy(x => x.Id)
            .Select(x => new DeliveryIncidentLocationEvidenceDto(
                x.SourceLocationId,
                x.IsCorePoint,
                x.Latitude,
                x.Longitude,
                x.AccuracyMeters,
                x.HeadingDegrees,
                x.BatteryLevelPercent,
                x.InternetAvailable,
                x.GpsEnabled,
                x.TrackingMode,
                x.RecordedAt,
                x.SyncedAt))
            .ToListAsync(cancellationToken);
        var events = await _db.DeliveryIncidentDeviceEventEvidence.AsNoTracking()
            .Where(x => x.IncidentId == id)
            .OrderBy(x => x.RecordedAt)
            .ThenBy(x => x.Id)
            .Select(x => new DeliveryIncidentDeviceEventEvidenceDto(
                x.SourceDeviceEventId,
                x.EventType,
                x.BatteryLevelPercent,
                x.InternetAvailable,
                x.GpsEnabled,
                x.LocationPermissionGranted,
                x.Details,
                x.OfflineLocationCount,
                x.OfflineStartedAt,
                x.OfflineEndedAt,
                x.RecordedAt,
                x.SyncedAt))
            .ToListAsync(cancellationToken);
        var isActive = incident.IncidentType switch
        {
            DeliveryTrackingIncidentType.Stay =>
                await IsActiveStayAsync(incident.WorkSessionId, incident.DeliveryStayId, cancellationToken),
            DeliveryTrackingIncidentType.TrackingInterruption => !incident.EvidenceComplete
                && await _db.DeliveryWorkSessions.AsNoTracking().AnyAsync(session =>
                    session.Id == incident.WorkSessionId && session.Status == DeliveryWorkSessionStatus.Active
                    && session.AutoCloseAt > _clock.UtcNow, cancellationToken),
            _ => false,
        };
        var pointCount = locations.Count(x => x.IsCorePoint);

        var dto = new DeliveryTrackingIncidentDetailDto(
            incident.Id,
            incident.IncidentType,
            incident.BranchId,
            detail.BranchName ?? $"Sucursal #{incident.BranchId}",
            incident.DeliverymanId,
            detail.DeliverymanName ?? $"Domiciliario #{incident.DeliverymanId}",
            incident.WorkSessionId,
            incident.DeliveryRouteId,
            incident.OrderId,
            incident.StayClassification,
            incident.ClassificationReason,
            incident.InterruptionCause,
            incident.InterruptionCertainty,
            incident.FinalClassification,
            incident.ReviewStatus,
            incident.StartedAt,
            isActive && incident.IncidentType != DeliveryTrackingIncidentType.Stay ? null : incident.EndedAt,
            isActive,
            pointCount,
            incident.DurationSeconds,
            incident.CenterLatitude,
            incident.CenterLongitude,
            incident.RadiusMeters,
            incident.AverageAccuracyMeters,
            incident.DistanceToBranchMeters,
            incident.DistanceToOrderMeters,
            incident.OrderAddressSnapshot,
            incident.OrderLatitudeSnapshot,
            incident.OrderLongitudeSnapshot,
            incident.OrderStatusSnapshot,
            incident.AdminNotes,
            incident.DeliverymanExplanation,
            incident.ReviewedByUserId,
            detail.ReviewerName,
            incident.ReviewedAt,
            incident.EvidenceComplete,
            locations,
            events)
        {
            DisciplinaryCaseId = detail.CaseId,
            DisciplinaryState = detail.CaseState,
            StayContext = incident.IncidentType == DeliveryTrackingIncidentType.Stay
                ? await DeliveryStayContext.LoadAsync(_db, incident, cancellationToken) : null
        };
        return Ok(ApiResponse<DeliveryTrackingIncidentDetailDto>.SuccessResponse(dto));
    }

    [HttpPut("{id:long}/review")]
    public async Task<ActionResult<ApiResponse<DeliveryTrackingIncidentDetailDto>>> Review(
        long id,
        [FromBody] ReviewDeliveryTrackingIncidentRequest request,
        CancellationToken cancellationToken)
    {
        var incident = await _db.DeliveryTrackingIncidents
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (incident is null)
            return NotFound(ApiResponse.Error("Incidente no encontrado."));
        if (!CanAccessBranch(incident.BranchId))
            return Forbid();

        const DeliveryIncidentReviewStatus referred = DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess;
        var now = ColombiaTimeHelper.EnsureUtc(_clock.UtcNow);
        var changed = (incident.ReviewStatus == referred) != (request.ReviewStatus == referred);
        if (request.ReviewStatus == referred && incident.ReviewStatus != referred)
        {
            if (_configuration?.GetValue<bool>($"Discipline:{incident.TenantId}:Enabled") == true)
                return Conflict(ApiResponse.Error("Usa Preparar expediente. Guardar la revisión no envía avisos."));
            if (incident.ClassificationReason == DeliveryTrackingEvidencePolicy.RetractedStay)
                return Conflict(ApiResponse.Error("La evidencia del caso fue retractada."));
            var phone = await _db.Users.Where(x => x.Id == incident.DeliverymanId && x.BranchId == incident.BranchId && x.Active)
                .Select(x => x.Phone).SingleOrDefaultAsync(cancellationToken);
            _db.DeliveryCaseAccesses.Add(new SenorArroz.Domain.Entities.DeliveryCaseAccess
            {
                TenantId = incident.TenantId, BranchId = incident.BranchId, IncidentId = incident.Id,
                DeliverymanId = incident.DeliverymanId, ReferredAt = now, ExpiresAt = now.AddDays(7),
                NextAttempt = now, PhoneTag = Services.DeliveryCaseMessenger.PhoneTag(phone)
            });
        }
        else if (request.ReviewStatus != referred && incident.ReviewStatus == referred)
        {
            var access = await _db.DeliveryCaseAccesses.SingleOrDefaultAsync(x => x.IncidentId == id && x.RevokedAt == null, cancellationToken);
            access?.Revoke(now);
        }
        incident.ReviewStatus = request.ReviewStatus;
        incident.FinalClassification = incident.IncidentType == DeliveryTrackingIncidentType.Stay
            ? request.FinalClassification
            : null;
        incident.AdminNotes = Clean(request.AdminNotes);
        incident.DeliverymanExplanation = Clean(request.DeliverymanExplanation);
        incident.ReviewedByUserId = _currentUser.Id;
        incident.ReviewedAt = ColombiaTimeHelper.EnsureUtc(_clock.UtcNow);
        incident.UpdatedAt = incident.ReviewedAt.Value;
        try { await _db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return Conflict(ApiResponse.Error("El caso cambió. Actualiza la revisión.")); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { ConstraintName: "ux_case_current" })
        { return Conflict(ApiResponse.Error("El caso ya fue remitido.")); }

        if (changed && _hub != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await _hub.Clients.Group(EmployeeLeaveRealtime.UserGroup(incident.TenantId, incident.DeliverymanId))
                    .SendAsync("DeliveryInboxChanged", new { }, timeout.Token);
            }
            catch (Exception) { /* La bandeja se recupera al reanudar la app. */ }
        }
        return await GetById(id, cancellationToken);
    }

    private bool TryResolveBranch(int? requestedBranchId, out int? branchId)
    {
        branchId = _branchContext.RequireBranch(requestedBranchId);
        return true;
    }

    private bool CanAccessBranch(int branchId)
    {
        _branchContext.EnsureAccess(branchId);
        return true;
    }

    private static bool TryParseIncidentType(
        string? value,
        out DeliveryTrackingIncidentType? type)
    {
        type = value?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "stay" => DeliveryTrackingIncidentType.Stay,
            "route_deviation" => DeliveryTrackingIncidentType.RouteDeviation,
            "location_disabled" => DeliveryTrackingIncidentType.LocationDisabled,
            "tracking_interruption" => DeliveryTrackingIncidentType.TrackingInterruption,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(value) || type.HasValue;
    }

    private static bool TryParseReviewStatus(
        string? value,
        out DeliveryIncidentReviewStatus? status)
    {
        status = value?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "pending" => DeliveryIncidentReviewStatus.Pending,
            "justified" => DeliveryIncidentReviewStatus.Justified,
            "not_justified" => DeliveryIncidentReviewStatus.NotJustified,
            "gps_error" => DeliveryIncidentReviewStatus.GpsError,
            "technical_failure" => DeliveryIncidentReviewStatus.TechnicalFailure,
            "closed_without_action" => DeliveryIncidentReviewStatus.ClosedWithoutAction,
            "referred_to_disciplinary_process" => DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(value) || status.HasValue;
    }

    private async Task<Dictionary<int, string>> LoadNamesAsync(
        IEnumerable<int> ids,
        CancellationToken cancellationToken)
    {
        var values = ids.Distinct().ToList();
        return await _db.Users.AsNoTracking().Where(x => values.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
    }

    private async Task<Dictionary<int, string>> LoadBranchNamesAsync(
        IEnumerable<int> ids,
        CancellationToken cancellationToken)
    {
        var values = ids.Distinct().ToList();
        return await _db.Branches.AsNoTracking().Where(x => values.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
    }

    private async Task<bool> IsActiveStayAsync(
        int workSessionId,
        long? deliveryStayId,
        CancellationToken cancellationToken)
    {
        if (!deliveryStayId.HasValue)
            return false;
        var now = _clock.UtcNow;
        var state = await (
            from stay in _db.DeliveryStays.AsNoTracking()
            join session in _db.DeliveryWorkSessions on stay.WorkSessionId equals session.Id
            join branch in _db.Branches on session.BranchId equals branch.Id
            join location in _db.DeliverymanLocations on stay.LastLocationId equals location.Id
            where stay.Id == deliveryStayId.Value && session.Id == workSessionId
                && stay.ClassificationReason != DeliveryTrackingEvidencePolicy.RetractedStay
                && session.Status == DeliveryWorkSessionStatus.Active && session.AutoCloseAt > now
                && location.WorkSessionId == session.Id
            select new
            {
                stay.EndedAt,
                stay.LastLocationId,
                LatestId = _db.DeliverymanLocations.Where(x => x.WorkSessionId == workSessionId)
                    .OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id)
                    .Select(x => (long?)x.Id).FirstOrDefault(),
                Cadence = location.TrackingMode == DeliveryTrackingMode.ActiveDelivery
                    ? branch.DeliveryTrackingActiveIntervalSeconds : branch.DeliveryTrackingLightIntervalSeconds
            }).FirstOrDefaultAsync(cancellationToken);
        return state != null && state.LatestId == state.LastLocationId
            && (now - state.EndedAt).TotalSeconds <= Math.Max(1, state.Cadence) * 1.5;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record IncidentLastState(long IncidentId, bool? GpsEnabled, bool? InternetAvailable);
    private sealed record IncidentStateRow(
        long IncidentId,
        long Id,
        DateTime RecordedAt,
        bool? GpsEnabled,
        bool? InternetAvailable);
}

public record DeliveryTrackingIncidentDeliverymanOptionDto(int Id, string Name);

public record DeliveryTrackingIncidentTypeOptionDto(
    int DeliverymanId,
    DeliveryTrackingIncidentType IncidentType);

public record DeliveryTrackingIncidentFilterOptionsDto(
    IReadOnlyList<DeliveryTrackingIncidentDeliverymanOptionDto> Deliverymen,
    IReadOnlyList<DeliveryTrackingIncidentTypeOptionDto> TypesByDeliveryman);

public record DeliveryTrackingIncidentListItemDto(
    long Id,
    DeliveryTrackingIncidentType IncidentType,
    int BranchId,
    string BranchName,
    int DeliverymanId,
    string DeliverymanName,
    int WorkSessionId,
    DateTime StartedAt,
    DateTime EndedAt,
    int DurationSeconds,
    DeliveryInterruptionCause? InterruptionCause,
    DeliveryInterruptionCertainty? InterruptionCertainty,
    DeliveryStayClassification? AutomaticClassification,
    DeliveryStayClassification? FinalClassification,
    DeliveryIncidentReviewStatus ReviewStatus,
    int? OrderId,
    string? OrderAddress,
    double? DistanceToOrderMeters,
    double AverageAccuracyMeters,
    bool? GpsEnabled,
    bool? InternetAvailable,
    bool EvidenceComplete)
{
    public Guid? DisciplinaryCaseId { get; init; }
    public string? DisciplinaryState { get; init; }
}

public record DeliveryTrackingIncidentDetailDto(
    long Id,
    DeliveryTrackingIncidentType IncidentType,
    int BranchId,
    string BranchName,
    int DeliverymanId,
    string DeliverymanName,
    int WorkSessionId,
    int? DeliveryRouteId,
    int? OrderId,
    DeliveryStayClassification? AutomaticClassification,
    string? ClassificationReason,
    DeliveryInterruptionCause? InterruptionCause,
    DeliveryInterruptionCertainty? InterruptionCertainty,
    DeliveryStayClassification? FinalClassification,
    DeliveryIncidentReviewStatus ReviewStatus,
    DateTime StartedAt,
    DateTime? EndedAt,
    bool IsActive,
    int PointCount,
    int DurationSeconds,
    decimal? CenterLatitude,
    decimal? CenterLongitude,
    double RadiusMeters,
    double AverageAccuracyMeters,
    double? DistanceToBranchMeters,
    double? DistanceToOrderMeters,
    string? OrderAddress,
    decimal? OrderLatitude,
    decimal? OrderLongitude,
    string? OrderStatus,
    string? AdminNotes,
    string? DeliverymanExplanation,
    int? ReviewedByUserId,
    string? ReviewedByUserName,
    DateTime? ReviewedAt,
    bool EvidenceComplete,
    IReadOnlyList<DeliveryIncidentLocationEvidenceDto> Locations,
    IReadOnlyList<DeliveryIncidentDeviceEventEvidenceDto> DeviceEvents)
{
    public Guid? DisciplinaryCaseId { get; init; }
    public string? DisciplinaryState { get; init; }
    public DeliveryStayReview? StayContext { get; init; }
    public DateTime EvidenceThrough => IncidentType == DeliveryTrackingIncidentType.Stay
        ? StartedAt.AddSeconds(DurationSeconds) : EndedAt ?? StartedAt;
    public bool EvidenceRetracted => ClassificationReason == DeliveryTrackingEvidencePolicy.RetractedStay;
    public double? SampleAgreementPercent
    {
        get
        {
            if (IncidentType != DeliveryTrackingIncidentType.Stay || CenterLatitude == null || CenterLongitude == null)
                return null;
            var valid = Locations.Where(x => x.IsCorePoint && x.GpsEnabled != false
                && x.AccuracyMeters is >= 0 and <= DeliveryTrackingEvidencePolicy.StayRadiusMeters).ToList();
            if (valid.Count == 0) return null;
            return Math.Round(100d * valid.Count(x => GeoHelper.HaversineDistanceMeters(
                (double)CenterLatitude.Value, (double)CenterLongitude.Value,
                (double)x.Latitude, (double)x.Longitude) <= DeliveryTrackingEvidencePolicy.StayRadiusMeters)
                / valid.Count, 1);
        }
    }
}

public record DeliveryIncidentLocationEvidenceDto(
    long SourceLocationId,
    bool IsCorePoint,
    decimal Latitude,
    decimal Longitude,
    double? AccuracyMeters,
    double? HeadingDegrees,
    int? BatteryLevelPercent,
    bool? InternetAvailable,
    bool? GpsEnabled,
    DeliveryTrackingMode? TrackingMode,
    DateTime RecordedAt,
    DateTime? SyncedAt);

public record DeliveryIncidentDeviceEventEvidenceDto(
    long SourceDeviceEventId,
    DeliveryDeviceEventType EventType,
    int? BatteryLevelPercent,
    bool? InternetAvailable,
    bool? GpsEnabled,
    bool? LocationPermissionGranted,
    string? Details,
    int? OfflineLocationCount,
    DateTime? OfflineStartedAt,
    DateTime? OfflineEndedAt,
    DateTime RecordedAt,
    DateTime SyncedAt);

public class ReviewDeliveryTrackingIncidentRequest
{
    public DeliveryIncidentReviewStatus ReviewStatus { get; set; }
    public DeliveryStayClassification? FinalClassification { get; set; }

    [StringLength(2000)]
    public string? AdminNotes { get; set; }

    [StringLength(2000)]
    public string? DeliverymanExplanation { get; set; }
}

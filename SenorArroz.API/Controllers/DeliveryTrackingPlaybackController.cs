using SenorArroz.Domain.Entities;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Enums;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

[ApiController]
[Authorize(Roles = "Superadmin, Admin")]
[Route("api/delivery-tracking/playback")]
public class DeliveryTrackingPlaybackController : ControllerBase
{
    private const int MaxPoints = 20_000;
    private static readonly TimeSpan MaxRange = TimeSpan.FromHours(24);
    private readonly IApplicationDbContext _db;
    private readonly IBranchContext _branchContext;
    private readonly IClock _clock;

    public DeliveryTrackingPlaybackController(
        IApplicationDbContext db,
        IBranchContext branchContext,
        IClock clock)
    {
        _db = db;
        _branchContext = branchContext;
        _clock = clock;
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<DeliveryTrackingPlaybackDto>>> Get(
        [FromQuery] int[] deliverymanIds,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int? branchId = null,
        CancellationToken cancellationToken = default)
    {
        var ids = deliverymanIds.Where(x => x > 0).Distinct().ToArray();
        if (ids.Length == 0)
            return BadRequest(ApiResponse.Error("Debes seleccionar al menos un domiciliario."));
        if (!from.HasValue || !to.HasValue)
            return BadRequest(ApiResponse.Error("La fecha y hora inicial y final son obligatorias."));

        var fromUtc = ColombiaTimeHelper.EnsureUtc(from.Value);
        var toUtc = ColombiaTimeHelper.EnsureUtc(to.Value);
        if (fromUtc >= toUtc)
            return BadRequest(ApiResponse.Error("La fecha inicial debe ser anterior a la fecha final."));
        if (toUtc - fromUtc > MaxRange)
            return BadRequest(ApiResponse.Error("El rango máximo permitido es de 24 horas."));

        var resolvedBranchId = _branchContext.RequireBranch(branchId);
        var deliverymen = await _db.Users.AsNoTracking()
            .Where(x => ids.Contains(x.Id)
                && x.BranchId == resolvedBranchId
                && ((x.Role == UserRole.Deliveryman || (x.DeliveryAppEnabled && (x.Role == UserRole.Admin || x.Role == UserRole.Cashier))) || _db.DeliverymanLocations.Any(loc => loc.DeliverymanId == x.Id)))
            .Select(x => new DeliverymanHeader(x.Id, x.Name, x.BranchId))
            .ToListAsync(cancellationToken);
        if (deliverymen.Count != ids.Length)
            return Forbid();

        var settings = await _db.Branches.AsNoTracking()
            .Where(x => x.Id == resolvedBranchId)
            .Select(x => new { x.Name, x.DeliveryTrackingActiveIntervalSeconds, x.DeliveryTrackingLightIntervalSeconds })
            .FirstOrDefaultAsync(cancellationToken);
        int activeSeconds = settings?.DeliveryTrackingActiveIntervalSeconds ?? 30;
        int lightSeconds = settings?.DeliveryTrackingLightIntervalSeconds ?? 300;
        var branchName = settings?.Name ?? $"Sucursal #{resolvedBranchId}";

        var locationQuery = _db.DeliverymanLocations.AsNoTracking()
            .Where(x => ids.Contains(x.DeliverymanId)
                && x.RecordedAt >= fromUtc
                && x.RecordedAt <= toUtc);
        var points = await locationQuery
            .OrderBy(x => x.DeliverymanId).ThenBy(x => x.RecordedAt).ThenBy(x => x.Id)
            .Take(MaxPoints + 1)
            .Select(x => new DeliveryTrackingPlaybackPointDto(
                x.Id, x.DeliverymanId, x.Latitude, x.Longitude, x.RecordedAt, x.SyncedAt,
                x.AccuracyMeters, x.HeadingDegrees, x.BatteryLevelPercent, x.InternetAvailable,
                x.GpsEnabled, x.TrackingMode, x.DeliveryRouteId, x.WorkSessionId))
            .ToListAsync(cancellationToken);
        if (points.Count > MaxPoints)
            return BadRequest(ApiResponse.Error(
                $"La consulta supera el máximo de {MaxPoints:N0} puntos. Reduce el rango o la cantidad de domiciliarios."));

        var events = await _db.DeliveryDeviceEvents.AsNoTracking()
            .Where(x => ids.Contains(x.DeliverymanId)
                && x.RecordedAt >= fromUtc
                && x.RecordedAt <= toUtc)
            .OrderBy(x => x.DeliverymanId).ThenBy(x => x.RecordedAt).ThenBy(x => x.Id)
            .Select(x => new DeliveryTrackingPlaybackEventDto(
                x.Id, x.DeliverymanId, x.EventType, x.RecordedAt, x.SyncedAt,
                x.BatteryLevelPercent, x.InternetAvailable, x.GpsEnabled,
                x.LocationPermissionGranted, x.Details, x.WorkSessionId))
            .ToListAsync(cancellationToken);

        var stayRows = await _db.DeliveryStays.AsNoTracking()
            .Where(x => ids.Contains(x.DeliverymanId)
                && x.StartedAt <= toUtc
                && x.ClassificationReason != DeliveryTrackingEvidencePolicy.RetractedStay
                && (x.EndedAt >= fromUtc || x.WorkSession.Status == DeliveryWorkSessionStatus.Active))
            .OrderBy(x => x.DeliverymanId).ThenBy(x => x.StartedAt).ThenBy(x => x.Id)
            .Select(x => new PlaybackStayRow(
                x.Id,
                x.DeliverymanId,
                x.WorkSessionId,
                x.DeliveryRouteId,
                x.NearestOrderId,
                x.FirstLocationId,
                x.LastLocationId,
                x.StartedAt,
                x.EndedAt,
                x.DurationSeconds,
                x.CenterLatitude,
                x.CenterLongitude,
                x.RadiusMeters,
                x.AverageAccuracyMeters,
                x.DistanceToBranchMeters,
                x.DistanceToNearestOrderMeters,
                x.PointCount,
                x.Classification))
            .ToListAsync(cancellationToken);

        var sessionIds = stayRows.Select(x => x.WorkSessionId).Distinct().ToList();
        var activeSessionIds = sessionIds.Count == 0
            ? []
            : await _db.DeliveryWorkSessions.AsNoTracking()
                .Where(x => sessionIds.Contains(x.Id) && x.Status == DeliveryWorkSessionStatus.Active
                    && x.AutoCloseAt > _clock.UtcNow)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken);
        var activeSessionSet = activeSessionIds.ToHashSet();
        var latest = activeSessionIds.Count == 0 ? new Dictionary<int, DeliverymanLocation>() :
            await _db.DeliverymanLocations.AsNoTracking()
                .Where(x => x.WorkSessionId.HasValue && activeSessionIds.Contains(x.WorkSessionId.Value))
                .GroupBy(x => x.WorkSessionId!.Value)
                .Select(g => g.OrderByDescending(p => p.RecordedAt).ThenByDescending(p => p.Id).First())
                .ToDictionaryAsync(x => x.WorkSessionId!.Value, cancellationToken);

        var routeHeaders = await _db.DeliveryRoutes.AsNoTracking()
            .Where(x => ids.Contains(x.DeliverymanId)
                && x.BranchId == resolvedBranchId
                && x.LastAssignmentAtUtc <= toUtc
                && (x.CompletedAtUtc == null || x.CompletedAtUtc >= fromUtc ||
                    x.Id == _db.DeliveryRoutes.Where(prev => prev.DeliverymanId == x.DeliverymanId
                        && prev.BranchId == resolvedBranchId && prev.CompletedAtUtc < fromUtc)
                    .OrderByDescending(prev => prev.CompletedAtUtc).ThenByDescending(prev => prev.Id)
                    .Select(prev => prev.Id).FirstOrDefault()))
            .Select(x => new PlaybackRouteRow(
                x.Id,
                x.DeliverymanId,
                x.LastAssignmentAtUtc,
                x.CompletedAtUtc, x.DepartedAtUtc, x.MetaDurationSeconds))
            .ToListAsync(cancellationToken);
        var routesByDeliveryman = routeHeaders
            .GroupBy(x => x.DeliverymanId)
            .ToDictionary(
                x => x.Key,
                x => x.OrderBy(route => route.LastAssignmentAtUtc).ThenBy(route => route.Id).ToList());
        var contextRoutesByStay = stayRows.ToDictionary(
            x => x.Id,
            x => ResolveContextRoutes(x, routesByDeliveryman));
        var contextRouteIds = contextRoutesByStay.Values
            .SelectMany(x => new int?[] { x.CurrentRouteId, x.PreviousRouteId })
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Concat(routeHeaders.Where(r => r.CompletedAtUtc == null || r.CompletedAtUtc >= fromUtc).Select(r => r.Id))
            .Distinct()
            .ToList();
        var routeOrders = contextRouteIds.Count == 0
            ? []
            : await _db.DeliveryRouteStops.AsNoTracking()
                .Where(x => contextRouteIds.Contains(x.DeliveryRouteId))
                .Select(x => new PlaybackOrderRow(
                    x.DeliveryRouteId,
                    x.OrderId,
                    x.StopSequence,
                    x.AddressSnapshotText ?? (x.Order.Address == null ? null : x.Order.Address.AddressText),
                    x.Order.Address == null ? null : x.Order.Address.Latitude,
                    x.Order.Address == null ? null : x.Order.Address.Longitude,
                    x.Order.StatusTimes,
                    null))
                .ToListAsync(cancellationToken);
        var ordersByRoute = routeOrders
            .Select(x => x with { DeliveredAt = DeliveredAt(x.StatusTimes) })
            .GroupBy(x => x.DeliveryRouteId)
            .ToDictionary(x => x.Key, x => x.ToList());
        var nowUtc = ColombiaTimeHelper.EnsureUtc(_clock.UtcNow);
        var stays = stayRows.Where(stay =>
                stay.EndedAt >= fromUtc
                || (activeSessionSet.Contains(stay.WorkSessionId)
                    && latest.GetValueOrDefault(stay.WorkSessionId)?.Id == stay.LastLocationId))
            .Select(stay =>
        {
            var isActive = activeSessionSet.Contains(stay.WorkSessionId)
                && latest.GetValueOrDefault(stay.WorkSessionId)?.Id == stay.LastLocationId
                && (nowUtc - stay.EndedAt).TotalSeconds <= Math.Max(1,
                    latest[stay.WorkSessionId].TrackingMode == DeliveryTrackingMode.ActiveDelivery
                        ? activeSeconds : lightSeconds) * 1.5;
            var contextOrders = BuildContextOrders(
                stay,
                contextRoutesByStay[stay.Id],
                ordersByRoute);
            return (stay.DeliverymanId, Stay: new DeliveryTrackingPlaybackStayDto(
                stay.Id,
                stay.WorkSessionId,
                stay.DeliveryRouteId,
                stay.StartedAt,
                stay.EndedAt,
                isActive,
                stay.DurationSeconds,
                stay.CenterLatitude,
                stay.CenterLongitude,
                stay.RadiusMeters,
                stay.AverageAccuracyMeters,
                stay.PointCount,
                stay.FirstLocationId,
                stay.LastLocationId,
                stay.DistanceToBranchMeters,
                stay.DistanceToNearestOrderMeters,
                stay.Classification,
                contextOrders));
        }).ToList();

        var byDriver = points.ToLookup(x => x.DeliverymanId);
        var byRoute = points.Where(x => x.DeliveryRouteId.HasValue).ToLookup(x => x.DeliveryRouteId!.Value);
        var metrics = routeHeaders.Where(r => r.CompletedAtUtc == null || r.CompletedAtUtc >= fromUtc)
            .Select(r =>
            {
                var stops = ordersByRoute.GetValueOrDefault(r.Id);
                DateTime? delivered = stops is { Count: > 0 } && stops.All(x => x.DeliveredAt.HasValue)
                    ? stops.Max(x => x.DeliveredAt) : null;
                int? Seconds(DateTime? a, DateTime? b) => a.HasValue && b >= a ? (int)(b.Value - a.Value).TotalSeconds : null;
                var start = new[] { fromUtc, r.DepartedAtUtc ?? r.LastAssignmentAtUtc }.Max();
                var end = new[] { toUtc, r.CompletedAtUtc ?? nowUtc }.Min();
                var duration = Seconds(r.DepartedAtUtc, r.CompletedAtUtc);
                return new PlaybackRouteMetric(r.Id, r.DeliverymanId, Seconds(r.DepartedAtUtc, delivered),
                    Seconds(delivered, r.CompletedAtUtc), duration, r.MetaDurationSeconds,
                    TrackingCoverage.Calculate(start, end, byRoute[r.Id].Select(p => (p.RecordedAt, p.TrackingMode)), activeSeconds, lightSeconds));
            }).ToLookup(x => x.DeliverymanId);
        var result = new DeliveryTrackingPlaybackDto(
            fromUtc,
            toUtc,
            "America/Bogota",
            deliverymen.OrderBy(x => x.Name).Select(deliveryman =>
                new DeliveryTrackingPlaybackDeliverymanDto(
                    deliveryman.Id,
                    deliveryman.Name,
                    deliveryman.BranchId,
                    branchName,
                    byDriver[deliveryman.Id].ToList(),
                    events.Where(x => x.DeliverymanId == deliveryman.Id).ToList(),
                    stays.Where(x => x.DeliverymanId == deliveryman.Id).Select(x => x.Stay).ToList(),
                    TrackingCoverage.Calculate(fromUtc, toUtc, byDriver[deliveryman.Id].Select(p => (p.RecordedAt, p.TrackingMode)), activeSeconds, lightSeconds),
                    metrics[deliveryman.Id].ToList()))
                .ToList());
        return Ok(ApiResponse<DeliveryTrackingPlaybackDto>.SuccessResponse(result));
    }

    private sealed record DeliverymanHeader(int Id, string Name, int BranchId);

    private static IReadOnlyList<DeliveryTrackingPlaybackOrderDto> BuildContextOrders(
        PlaybackStayRow stay,
        PlaybackStayRouteContext routes,
        IReadOnlyDictionary<int, List<PlaybackOrderRow>> ordersByRoute)
    {
        var routeId = routes.CurrentRouteId;
        var role = "current_route";
        if (!routeId.HasValue
            || !ordersByRoute.TryGetValue(routeId.Value, out var routeOrders)
            || routeOrders.Count == 0)
        {
            routeId = routes.PreviousRouteId;
            role = "previous_route";
        }
        if (!routeId.HasValue
            || !ordersByRoute.TryGetValue(routeId.Value, out routeOrders)
            || routeOrders.Count == 0)
            return [];

        return routeOrders
            .OrderBy(order => order.StopSequence)
            .ThenBy(order => order.OrderId)
            .Select(order => new DeliveryTrackingPlaybackOrderDto(
                order.OrderId,
                order.DeliveredAt,
                order.Address,
                order.Latitude,
                order.Longitude,
                order.OrderId == stay.NearestOrderId ? [role, "related"] : [role]))
            .ToList();
    }

    private static PlaybackStayRouteContext ResolveContextRoutes(
        PlaybackStayRow stay,
        IReadOnlyDictionary<int, List<PlaybackRouteRow>> routesByDeliveryman)
    {
        if (!routesByDeliveryman.TryGetValue(stay.DeliverymanId, out var routes))
            return new PlaybackStayRouteContext(null, null);

        var current = stay.DeliveryRouteId.HasValue
            ? routes.FirstOrDefault(x => x.Id == stay.DeliveryRouteId.Value)
            : routes.LastOrDefault(x =>
                x.LastAssignmentAtUtc <= stay.EndedAt
                && (!x.CompletedAtUtc.HasValue || x.CompletedAtUtc >= stay.StartedAt));
        var previous = current is null
            ? routes.LastOrDefault(x => x.LastAssignmentAtUtc <= stay.StartedAt)
            : routes.LastOrDefault(x =>
                x.LastAssignmentAtUtc < current.LastAssignmentAtUtc
                || (x.LastAssignmentAtUtc == current.LastAssignmentAtUtc && x.Id < current.Id));
        return new PlaybackStayRouteContext(current?.Id, previous?.Id);
    }

    private static DateTime? DeliveredAt(string statusTimes)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(statusTimes);
            return values is not null && values.TryGetValue("delivered", out var deliveredAt)
                ? ColombiaTimeHelper.EnsureUtc(deliveredAt)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record PlaybackRouteRow(
        int Id,
        int DeliverymanId,
        DateTime LastAssignmentAtUtc,
        DateTime? CompletedAtUtc, DateTime? DepartedAtUtc, int? MetaDurationSeconds);
    private sealed record PlaybackStayRouteContext(int? CurrentRouteId, int? PreviousRouteId);
    private sealed record PlaybackStayRow(
        long Id,
        int DeliverymanId,
        int WorkSessionId,
        int? DeliveryRouteId,
        int? NearestOrderId,
        long FirstLocationId,
        long LastLocationId,
        DateTime StartedAt,
        DateTime EndedAt,
        int DurationSeconds,
        decimal CenterLatitude,
        decimal CenterLongitude,
        double RadiusMeters,
        double AverageAccuracyMeters,
        double? DistanceToBranchMeters,
        double? DistanceToNearestOrderMeters,
        int PointCount,
        DeliveryStayClassification Classification);
    private sealed record PlaybackOrderRow(
        int DeliveryRouteId,
        int OrderId,
        int StopSequence,
        string? Address,
        decimal? Latitude,
        decimal? Longitude,
        string StatusTimes,
        DateTime? DeliveredAt = null);
}

public record DeliveryTrackingPlaybackDto(
    DateTime From,
    DateTime To,
    string ServerTimezone,
    IReadOnlyList<DeliveryTrackingPlaybackDeliverymanDto> Deliverymen);

public record DeliveryTrackingPlaybackDeliverymanDto(
    int DeliverymanId,
    string DeliverymanName,
    int BranchId,
    string BranchName,
    IReadOnlyList<DeliveryTrackingPlaybackPointDto> Points,
    IReadOnlyList<DeliveryTrackingPlaybackEventDto> Events,
    IReadOnlyList<DeliveryTrackingPlaybackStayDto> Stays,
    TrackingCoverage? Coverage = null, IReadOnlyList<PlaybackRouteMetric>? Routes = null);

public record PlaybackRouteMetric(int Id, int DeliverymanId, int? DeliverySeconds, int? ReturnSeconds,
    int? DurationSeconds, int? TargetSeconds, TrackingCoverage Coverage);

public record DeliveryTrackingPlaybackStayDto(
    long Id,
    int WorkSessionId,
    int? DeliveryRouteId,
    DateTime StartedAt,
    DateTime? EndedAt,
    bool IsActive,
    int DurationSeconds,
    decimal CenterLatitude,
    decimal CenterLongitude,
    double RadiusMeters,
    double AverageAccuracyMeters,
    int PointCount,
    long FirstLocationId,
    long LastLocationId,
    double? DistanceToBranchMeters,
    double? DistanceToOrderMeters,
    DeliveryStayClassification Classification,
    IReadOnlyList<DeliveryTrackingPlaybackOrderDto> Orders);

public record DeliveryTrackingPlaybackOrderDto(
    int OrderId,
    DateTime? DeliveredAt,
    string? Address,
    decimal? Latitude,
    decimal? Longitude,
    IReadOnlyList<string> Roles);

public record DeliveryTrackingPlaybackPointDto(
    long Id,
    int DeliverymanId,
    decimal Latitude,
    decimal Longitude,
    DateTime RecordedAt,
    DateTime? SyncedAt,
    double? AccuracyMeters,
    double? HeadingDegrees,
    int? BatteryLevelPercent,
    bool? InternetAvailable,
    bool? GpsEnabled,
    DeliveryTrackingMode? TrackingMode,
    int? DeliveryRouteId,
    int? WorkSessionId);

public record DeliveryTrackingPlaybackEventDto(
    long Id,
    int DeliverymanId,
    DeliveryDeviceEventType EventType,
    DateTime RecordedAt,
    DateTime SyncedAt,
    int? BatteryLevelPercent,
    bool? InternetAvailable,
    bool? GpsEnabled,
    bool? LocationPermissionGranted,
    string? Details,
    int WorkSessionId);

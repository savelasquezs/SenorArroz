using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using static SenorArroz.Application.Common.Helpers.ColombiaTimeHelper;

namespace SenorArroz.Application.Common.Helpers;

public static class DeliveryStayContext
{
    public static DateTime Through(DeliveryTrackingIncident stay) => stay.StartedAt.AddSeconds(stay.DurationSeconds);

    public static async Task<DeliveryStayReview> LoadAsync(IApplicationDbContext db, DeliveryTrackingIncident stay, CancellationToken ct) =>
        (await EvaluateAsync(db, stay, ct)).Review;

    public static async Task<(DeliveryStayReview Review, string? Issue)> EvaluateAsync(
        IApplicationDbContext db, DeliveryTrackingIncident stay, CancellationToken ct)
    {
        var start = stay.StartedAt;
        var end = Through(stay);
        var from = GetTodayStartInUtcFromUtc(start);
        var until = GetColombiaStartOfTomorrowUtcFromUtc(end > start ? end.AddTicks(-1) : start);
        var lunches = db.EmployeeLunches.AsNoTracking()
            .Where(x => x.TenantId == stay.TenantId && x.BranchId == stay.BranchId && x.UserId == stay.DeliverymanId &&
                x.StartedAt < until && (x.EndedAt == null || x.EndedAt > from))
            .Select(x => new { Start = x.StartedAt, End = x.EndedAt, Status = "lunch", AllDay = false, Return = (DateTime?)null });
        var leaves = db.EmployeeLeaveRequests.AsNoTracking()
            .Where(x => x.TenantId == stay.TenantId && x.BranchId == stay.BranchId && x.UserId == stay.DeliverymanId &&
                x.StartsAt < until && x.EndsAt > from && (x.Kind != "lactation" || x.PolicyVersion < 2) &&
                (x.Status == "approved" || x.Status == "pending" || x.Status == "postponed"))
            .Select(x => new { Start = x.StartsAt, End = (DateTime?)x.EndsAt, x.Status, AllDay = x.IsAllDay, Return = x.ReturnedAt });
        var periods = await lunches.Concat(leaves).OrderBy(x => x.Start).ToListAsync(ct);

        string Time(DateTime utc) => GetNowInColombiaFromUtc(utc)
            .ToString(utc >= from && utc < from.AddDays(1) ? "HH:mm:ss" : "dd/MM/yyyy HH:mm:ss");
        var lunch = new List<string>();
        var leave = new List<string>();
        var coveredUntil = start;
        var overlaps = false;
        var openLunch = false;
        var pendingLeave = false;
        var earlyReturn = false;
        foreach (var period in periods)
        {
            var range = period.End is DateTime finish
                ? $"{Time(period.Start)} a {Time(finish)}"
                : $"desde las {Time(period.Start)}, sin regreso registrado";
            if (period.Status == "lunch")
                lunch.Add(range);
            else
            {
                if (period.AllDay && period.End is DateTime exclusiveEnd)
                {
                    var first = GetNowInColombiaFromUtc(period.Start);
                    var last = GetNowInColombiaFromUtc(exclusiveEnd.AddTicks(-1));
                    range = first.Date == last.Date ? $"día completo ({first:dd/MM/yyyy})" : $"del {first:dd/MM/yyyy} al {last:dd/MM/yyyy}";
                }
                var status = period.Status switch { "approved" => "Aprobado", "pending" => "Solicitud pendiente", _ => "Solicitud por ajustar" };
                leave.Add($"{status} · {range}" + (period.Return is DateTime returned ? $", regreso registrado a las {Time(returned)}" : ""));
            }

            if (period.Start >= end || period.End <= start) continue;
            if (period.End is not DateTime effectiveEnd || period.Status is "pending" or "postponed")
            {
                if (period.Status == "lunch") openLunch = true;
                else pendingLeave = true;
                continue;
            }
            if (period.Return is DateTime back && back < effectiveEnd)
            {
                earlyReturn |= back < end;
                effectiveEnd = back;
            }
            if (effectiveEnd <= start || effectiveEnd <= period.Start) continue;
            overlaps = true;
            if (period.Start <= coveredUntil && effectiveEnd > coveredUntil) coveredUntil = effectiveEnd;
        }

        var conflict = end <= start ? "El GPS no permite comparar la duración de la permanencia."
            : coveredUntil >= end ? "Toda la permanencia coincide con horarios de almuerzo o permiso aprobado."
            : openLunch ? "Falta la hora de regreso del almuerzo. No se puede determinar el cruce completo."
            : pendingLeave ? "Hay una solicitud sin aprobar que coincide con la permanencia. Su estado debe confirmarse."
            : overlaps ? "Solo una parte de la permanencia coincide con el almuerzo o un permiso aprobado."
            : periods.All(p => p.Status is not ("approved" or "lunch")) ? "Sin registro de almuerzo ni permiso aprobado para comparar."
            : null;
        var assessment = conflict ?? (earlyReturn
            ? "El permiso coincide con parte del intervalo, pero el regreso se registró antes de la permanencia."
            : "La permanencia queda fuera de los horarios registrados de almuerzo y permisos aprobados.");
        var review = new DeliveryStayReview(start, end, stay.CenterLatitude, stay.CenterLongitude, stay.RadiusMeters,
            await OrdersAsync(db, stay, Time, ct), lunch.Count == 0 ? "Sin registro" : string.Join(" · ", lunch),
            leave.Count == 0 ? "Sin registro" : string.Join(" · ", leave), assessment);
        return (review, conflict ?? ReviewIssue(stay, review));
    }

    private static string? ReviewIssue(DeliveryTrackingIncident source, DeliveryStayReview stay)
    {
        var classification = source.FinalClassification ?? source.StayClassification;
        if (source.ClassificationReason == DeliveryTrackingEvidencePolicy.RetractedStay)
            return "El tramo GPS fue retirado y ya no respalda esta permanencia.";
        if (!source.EvidenceComplete || classification == DeliveryStayClassification.GpsUnreliable ||
            source.AverageAccuracyMeters > DeliveryStayDetectionService.MaximumAcceptedAccuracyMeters ||
            source.ReviewStatus is DeliveryIncidentReviewStatus.GpsError or DeliveryIncidentReviewStatus.TechnicalFailure)
            return "El registro GPS es incompleto o impreciso. No permite determinar un desvío.";
        if (source.ReviewStatus is DeliveryIncidentReviewStatus.Justified or DeliveryIncidentReviewStatus.ClosedWithoutAction ||
            classification is DeliveryStayClassification.AuthorizedPlace or DeliveryStayClassification.Branch or DeliveryStayClassification.TrafficOrRoute)
            return "La revisión de seguimiento ya registra una explicación para esta parada.";
        if (stay.Orders.Any(o => o.Role == "during") || classification == DeliveryStayClassification.OrderDestination ||
            source.ClassificationReason == DeliveryTrackingEvidencePolicy.CustomerStay)
            return "La parada coincide con una entrega o su destino. ¿Qué parte de la permanencia correspondió a la atención del pedido?";
        if (source.DeliveryRouteId == null) return "No hay una ruta asignada en este registro para contrastar la parada.";
        return null;
    }

    private static async Task<DeliveryStayOrder[]> OrdersAsync(IApplicationDbContext db, DeliveryTrackingIncident stay,
        Func<DateTime, string> time, CancellationToken ct)
    {
        if (stay.DeliveryRouteId == null && stay.OrderId == null) return [];
        var orders = db.Orders.AsNoTracking().Where(x => x.TenantId == stay.TenantId && x.BranchId == stay.BranchId &&
            x.DeliveryManId == stay.DeliverymanId && x.Status != OrderStatus.Cancelled);
        orders = stay.DeliveryRouteId is int route
            ? orders.Where(x => x.DeliveryRouteId == route)
            : orders.Where(x => x.Id == stay.OrderId);
        var rows = await orders.Select(x => new
        {
            x.Id, x.StatusTimes,
            Address = x.Address == null ? null : x.Address.AddressText,
            RouteAddress = x.Address != null && !string.IsNullOrWhiteSpace(x.Address.AddressText) && x.DeliveryRouteStop != null &&
                x.DeliveryRouteStop.DeliveryRouteId == x.DeliveryRouteId && x.DeliveryRouteStop.AddressSnapshotText != x.Notes
                ? x.DeliveryRouteStop.AddressSnapshotText : null,
            Latitude = x.Address == null ? null : x.Address.Latitude,
            Longitude = x.Address == null ? null : x.Address.Longitude
        }).ToListAsync(ct);
        var end = Through(stay);
        var candidates = rows.Select(row =>
        {
            var times = Order.ParseStatusTimes(row.StatusTimes);
            DateTime? delivered = times.TryGetValue("delivered", out var at) ? at : null;
            DateTime? assigned = times.TryGetValue(Order.DeliveryManAssignedStatusTimeKey, out var since) ? since : null;
            var address = row.Id == stay.OrderId ? stay.OrderAddressSnapshot : null;
            if (string.IsNullOrWhiteSpace(address)) address = row.RouteAddress?.Split(" — ", 2)[0];
            if (string.IsNullOrWhiteSpace(address)) address = row.Address;
            address = string.IsNullOrWhiteSpace(address) ? null : address.ReplaceLineEndings(" ").Trim();
            return new { row.Id, row.Latitude, row.Longitude, Address = address, Delivered = delivered, Assigned = assigned };
        }).Where(x => x.Assigned == null || (x.Delivered ?? end) >= x.Assigned)
          .OrderBy(x => x.Delivered ?? DateTime.MaxValue).ThenBy(x => x.Id).ToList();
        var before = candidates.LastOrDefault(x => x.Delivered < stay.StartedAt)?.Delivered;
        var after = candidates.FirstOrDefault(x => x.Delivered > end)?.Delivered;
        var result = new List<DeliveryStayOrder>();
        foreach (var row in candidates)
        {
            var (role, title) = row.Delivered switch
            {
                null => ("untimed", "Sin hora de entrega"),
                var at when at == before => ("before", "Entrega anterior"),
                var at when at == after => ("after", "Entrega posterior"),
                var at when at >= stay.StartedAt && at <= end => ("during", "Entrega durante la permanencia"),
                _ => ("reference", "Entrega de referencia")
            };
            if (role == "reference" && row.Id != stay.OrderId) continue;
            var label = $"{title} · Pedido #{row.Id}" + (row.Delivered is DateTime delivered ? $" · {time(delivered)}" : "");
            if (row.Assigned is DateTime assigned) label += $" · Asignación {time(assigned)}";
            var snapshot = row.Id == stay.OrderId && stay.OrderLatitudeSnapshot != null && stay.OrderLongitudeSnapshot != null;
            result.Add(new(row.Id, role, label, snapshot ? stay.OrderLatitudeSnapshot : row.Latitude,
                snapshot ? stay.OrderLongitudeSnapshot : row.Longitude, row.Address));
        }
        return result.ToArray();
    }
}

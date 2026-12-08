using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Common.Helpers;

public static class OrderScheduleRules
{
    public static BusinessException? GetPastTimeError(DateTime? reservedFor, DateTime? prepareAt, DateTime utcNow)
    {
        // El POS permite elegir la hora con precisión de minutos.
        var currentMinute = utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerMinute));
        if (IsBefore(reservedFor, currentMinute))
            return new BusinessException("La hora de entrega ya pasó.") { Code = "order_schedule_in_past" };
        if (IsBefore(prepareAt, currentMinute))
            return new BusinessException("La hora de preparación ya pasó.") { Code = "order_schedule_in_past" };
        return null;
    }

    private static bool IsBefore(DateTime? scheduled, DateTime currentMinute)
    {
        if (scheduled is not { } value) return false;
        // Los valores sin zona en el contrato de pedidos representan UTC.
        return (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value) < currentMinute;
    }
}

using SenorArroz.Domain.Entities;
using static SenorArroz.Application.Common.Helpers.ColombiaTimeHelper;

namespace SenorArroz.Application.Features.OperationalChecklist;

public static class ReminderSchedule
{
    public static bool Applies(OperationalReminder reminder, DateOnly day)
    {
        if (!reminder.IsActive || day.DayOfWeek == DayOfWeek.Wednesday) return false;
        if (reminder.ShiftMondayHoliday)
            return day.DayOfWeek == DayOfWeek.Monday && !IsColombianHoliday(day)
                || day.DayOfWeek == DayOfWeek.Tuesday && IsColombianHoliday(day.AddDays(-1));
        return reminder.DaysOfWeek.Contains((int)day.DayOfWeek);
    }
}

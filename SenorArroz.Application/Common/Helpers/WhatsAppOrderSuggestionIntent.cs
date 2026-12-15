using System.Globalization;
using System.Text.RegularExpressions;

namespace SenorArroz.Application.Common.Helpers;

public static class WhatsAppOrderSuggestionIntent
{
    public sealed record Intent(WhatsAppProductSuggestions.Match Suggestion, DateOnly? ConfirmationDay = null, string ProductText = "",
        bool IsScheduleChange = false);

    private static readonly CultureInfo Colombian = CultureInfo.GetCultureInfo("es-CO");
    private static readonly Regex Reconfirmation = new(
        @"\b(?:reconfirm\w*|confirm(?:ar(?:te|les?)?|as?|ame|o|amos))\s+(?:nuevamente\s+|de nuevo\s+)?(?:el|la|mi|nuestro)\s+(?:pedido|reserva)\b");
    private static readonly Regex ReservationRequest = new(
        @"\b(?:encarg(?:ar\w*|o|amos)|reserv(?:ar\w*|a)|(?:(?:van\s+a\s+)?trabajar|trabajan|atienden|abren)\s+(?:el\s+)?[0-9]{1,2}|(?:pedido|arroz)\b[^.!?\n]{0,65}\bpara\s+el\s+[0-9]{1,2})\b");
    private static readonly Regex OrderCue = new(@"\b(?:arroz|pedido|cajas?|encarg\w*|reserv\w*)\b");
    private static readonly Regex Cancellation = new(
        @"\b(?:cancel\w*|anul\w*|no\s+(?:quiero|voy\s+a|necesito)\s+(?:confirm\w*|reserv\w*|encarg\w*|pedir))\b");
    private static readonly Regex Addition = new(@"\b(?:agreg\w*|adicion\w*|anad\w*)\b");
    private static readonly Regex ScheduleChange = new(
        @"\b(?:reprogram\w*|cambi(?:ar\w*|o|amos|ame|emos)\s+(?:de\s+)?(?:la\s+)?hora|mover\s+(?:el|la|mi)\s+(?:pedido|reserva)|ya\s+no\b[^.!?]{0,120}\bsino\s+(?=(?:a|para)\s+las\b))");
    private static readonly Regex ReplacementTime = new(@"\bsino\s+(?=(?:a|para)\s+las\b)");
    private static readonly Regex Capacity = new(
        @"\b(?<people>\d{1,2}|un[oa]?|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez)\s+(?:personas?|porciones?)\b");
    private static readonly Regex DateReference = new(
        @"\b(?:(?<day>\d{1,2})\s+de\s+(?<month>enero|febrero|marzo|abril|mayo|junio|julio|agosto|septiembre|octubre|noviembre|diciembre)(?:\s+de\s+(?<year>20\d{2}))?|(?:(?:para|trabajar|trabajan|atienden|abren)\s+el|(?:pedido|reserva)\s+del|(?:el\s+)?dia)\s+(?<day>\d{1,2}))(?![\d:/.,]\d)\b");
    private static readonly Regex DeliveryCue = new(
        @"\b(?:traer\w*|entreg\w*|lleg\w*|domicilio|despach\w*)\b");
    private static readonly Regex Deadline = new(
        @"\b(?:antes\s+de\s+las|a\s+mas\s+tardar\s+(?:a\s+)?las)\s+(?<hour>\d{1,2}|una|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|once|doce)(?::(?<minutes>[0-5]\d)|\s+y\s+(?<fraction>media|cuarto)|\s+en\s+punto)?(?:\s*(?<period>[ap])\.?\s*m\.?)?\b(?!:\d)");
    private const string ClockHour = @"(?:[01]?\d|2[0-3]|una|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|once|doce)";
    private const string ClockPart = $@"\b(?<hour>{ClockHour})(?::(?<minutes>[0-5]\d)|\s+y\s+(?<fraction>media|cuarto))?(?:\s*(?<period>[ap]\.?\s*m\.?|de\s+la\s+(?:manana|tarde|noche)))?(?![\p{{L}}\d]|:\d)";
    private const string TimeList = $@"(?<times>(?:{ClockPart}|mediodia)(?:\s+(?:o|y|a|hasta)\s+(?:a\s+)?(?:las\s+)?(?:{ClockPart}|mediodia))*)";
    private static readonly Regex ScheduledTime = new($@"\b(?:a|para|entre|desde)\s+las\s+{TimeList}");
    private static readonly Regex DeliveryRange = new($@"\bde\s+(?<times>(?:{ClockPart}|mediodia)\s+(?:a|hasta)\s+(?:las\s+)?(?:{ClockPart}|mediodia))");
    private static readonly Regex TimeOnlyReply = new($@"^\s*(?:a\s+las\s+)?{TimeList}(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!?\s]*$");
    private static readonly Regex DeliveryQuestion = new(@"\b(?:a\s+que\s+hora|para\s+que\s+hora|me\s+confirmas\s+la\s+hora)\b[^.!?]{0,80}(?:\b(?:entreg\w*|recog\w*|necesit\w*|pedido)\b|[?]|$)");
    private static readonly Regex Clock = new($@"{ClockPart}|\bmediodia\b");
    private static readonly Regex RelativeDay = new(@"(?<!la )\b(?:(?:para\s+(?:el\s+)?)?(?<relative>pasado\s+manana|manana|hoy))\b");
    private static readonly Regex NumericDate = new(@"\b(?<day>\d{1,2})/(?<monthNumber>\d{1,2})(?:/(?<year>20\d{2}))?\b(?!/)");
    private static readonly Regex Weekday = new(@"\b(?:(?:para\s+(?:el\s+)?|el\s+)|^)(?<weekday>domingo|lunes|martes|miercoles|jueves|viernes|sabado)\b");
    private static readonly string[] Weekdays = ["domingo", "lunes", "martes", "miercoles", "jueves", "viernes", "sabado"];
    private static readonly Regex UnrelatedTime = new(
        @"\b(?:sal(?:go|imos|ir)|viaj\w*|me\s+voy|nos\s+vamos|trabaj\w*|servir\w*)\b[^,.;!?]*$");

    public static Intent? Find(string message, DateTime timestamp, string? previous, string? earlier = null, string? question = null)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 4096) return null;
        var text = WhatsAppProductSuggestions.Normalize(message);
        var context = previous is { Length: <= 4096 } ? WhatsAppProductSuggestions.Normalize(previous) : "";
        if (Cancellation.IsMatch(text)) return null;
        var today = ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc));
        var date = RequestedDate(text, today);
        var reconfirming = Reconfirmation.IsMatch(text) || date.HasValue && Reconfirmation.IsMatch(context) && !Addition.IsMatch(text);
        if (reconfirming && ((date ?? RequestedDate(context, today)).HasValue || Regex.IsMatch(text, @"\breserva\b")))
            return new(new(null, 0, "¿Me compartes el número del pedido para revisar tu reserva?", true,
                Label: "Revisar reserva"), date ?? RequestedDate(context, today));

        var previousDay = RequestedDate(context, today);
        var askedDeliveryTime = question is { Length: <= 4096 } && question.Contains("hora", StringComparison.OrdinalIgnoreCase)
            && DeliveryQuestion.IsMatch(WhatsAppProductSuggestions.Normalize(question));
        var earlierContext = (previousDay.HasValue || askedDeliveryTime) && earlier is { Length: <= 4096 }
            ? WhatsAppProductSuggestions.Normalize(earlier) : "";
        var reservationDay = date ?? previousDay ?? (askedDeliveryTime ? RequestedDate(earlierContext, today) ?? today : null);
        var hasOrder = OrderCue.IsMatch(text) || OrderCue.IsMatch(context) || DeliveryCue.IsMatch(text) || DeliveryCue.IsMatch(context)
            || askedDeliveryTime || previousDay.HasValue && OrderCue.IsMatch(earlierContext);
        if (hasOrder && (ScheduleChange.IsMatch(text)
            || ScheduleChange.IsMatch(context) && (ScheduledTime.IsMatch(text) || TimeOnlyReply.IsMatch(text))))
        {
            var replacement = ReplacementTime.Match(text);
            var requestedTime = replacement.Success ? text[(replacement.Index + replacement.Length)..] : text;
            var proposal = reservationDay is { } changeDay && changeDay >= today
                ? ScheduleFrom(requestedTime, context, today, changeDay, date.HasValue)?.Suggestion.Schedule
                : null;
            var when = proposal is not null
                ? " para el " + ColombiaTimeHelper.GetNowInColombiaFromUtc(proposal.ReservedFor)
                    .ToString("d 'de' MMMM 'a las' h:mm tt", Colombian).TrimEnd('.')
                : "";
            return new(new(null, 0, $"Voy a revisar si podemos cambiar el horario de tu reserva{when}.",
                Label: "Revisar cambio de horario"), IsScheduleChange: true);
        }
        if (hasOrder && reservationDay >= today && !Deadline.IsMatch(text)
            && ScheduleFrom(text, context, today, reservationDay.Value, date.HasValue) is { } scheduled)
            return scheduled;

        var counts = Capacity.Matches(text).Select(m => WhatsAppProductSuggestions.Number(m.Groups["people"].Value)).Distinct().ToArray();
        var reservation = ReservationRequest.IsMatch(text)
            || counts.Length > 0 && ReservationRequest.IsMatch(context)
            || date.HasValue && OrderCue.IsMatch(text) && !UnrelatedTime.IsMatch(text);
        if (reservation && hasOrder && reservationDay is null && ScheduledTime.Match(text) is { Success: true } timeWithoutDate
            && !UnrelatedTime.IsMatch(text[..timeWithoutDate.Index]))
            return new(new(null, 0, "¿Para qué fecha necesitas el pedido?", true, Label: "Aclarar fecha de reserva"),
                ProductText: text.Remove(timeWithoutDate.Index, timeWithoutDate.Length));
        if (reservation && hasOrder && reservationDay is { } requested && requested > today)
        {
            var dateLabel = requested.ToString("d 'de' MMMM", Colombian);
            var guests = counts.Length == 1 ? counts[0] : null;
            var group = guests is > 0 ? $" para {guests} personas" : "";
            return new(new(null, 0, $"Para revisar la reserva del {dateLabel}{group}, ¿a qué hora necesitas el pedido y prefieres recogerlo o pedir domicilio?",
                true, Label: $"Preparar reserva · {dateLabel}{group}"));
        }

        if (DeliveryCue.IsMatch(text) && Deadline.Match(text) is { Success: true } deadline
            && !Regex.IsMatch(text[..deadline.Index], @"\bno\s+(?:quiero|necesito|puedo\s+recibir|me\s+sirve)\b[^.!?]*$"))
        {
            var hourText = deadline.Groups["hour"].Value;
            var hour = hourText switch { "once" => 11, "doce" => 12, _ => WhatsAppProductSuggestions.Number(hourText) };
            if (hour is not (>= 1 and <= 23)) return null;
            var minutes = deadline.Groups["fraction"].Value switch
            {
                "media" => 30, "cuarto" => 15,
                _ => WhatsAppProductSuggestions.Number(deadline.Groups["minutes"].Value) ?? 0
            };
            var period = deadline.Groups["period"].Value;
            if (period.Length > 0 && hour > 12) return null;
            var time = $"{hour}:{minutes:00}" + (period.Length > 0 ? $" {period}. m." : "");
            return new(new(null, 0, $"Voy a revisar si podemos entregarte el pedido antes de las {time}.",
                Label: $"Revisar entrega antes de las {time}"));
        }

        return null;
    }

    private static Intent? ScheduleFrom(string text, string context, DateOnly today, DateOnly day, bool hasLocalDate)
    {
        var date = DateMatch(text);
        var time = ScheduledTime.Match(text);
        if (!time.Success) time = DeliveryRange.Match(text);
        var fromPrior = false;
        if (!time.Success)
        {
            time = TimeOnlyReply.Match(text);
            if (!time.Success && date.Success)
            {
                var suffix = date.Index + date.Length;
                time = TimeOnlyReply.Match(text[suffix..]);
                if (time.Success) return BuildSchedule(day, time, text[..date.Index].TrimEnd(' ', ','));
            }
            if (!time.Success && hasLocalDate && RequestedDate(context, today) is null)
            {
                time = ScheduledTime.Match(context);
                fromPrior = time.Success;
            }
        }
        if (!time.Success || UnrelatedTime.IsMatch((fromPrior ? context : text)[..time.Index])) return null;

        var productText = fromPrior ? text : text.Remove(time.Index, time.Length).Insert(time.Index, " ");
        var dateInProduct = DateMatch(productText);
        if (dateInProduct.Success)
        {
            var end = dateInProduct.Index + dateInProduct.Length;
            var prefix = Regex.Replace(productText[..dateInProduct.Index], @"\b(?:para|el|del)\s*$", "");
            productText = prefix + " " + productText[end..];
        }
        return BuildSchedule(day, time,
            WhatsAppProductSuggestions.HasPickupRequest(text) ? text : productText.Trim(' ', ',', '.', '?', '¿'));
    }

    private static Intent BuildSchedule(DateOnly day, Match time, string productText)
    {
        var dateLabel = day.ToString("d 'de' MMMM", Colombian);
        var candidates = Clock.Matches(time.Groups["times"].Value).Select(clock => (
            Hour: clock.Value == "mediodia" ? 12 : ReadHour(clock.Groups["hour"].Value) ?? -1,
            Minute: ReadMinutes(clock),
            Period: clock.Groups["period"].Value)).ToArray();
        var sharedPeriod = candidates.Select(c => PeriodOf(c.Period)).Where(p => p != 0).Distinct().ToArray();
        var hours = candidates.Select(c =>
        {
            var period = PeriodOf(c.Period);
            if (period == 0 && sharedPeriod.Length == 1 && c.Hour is >= 1 and <= 11) period = sharedPeriod[0];
            if (c.Hour is < 0 or > 23 || period != 0 && c.Hour is < 1 or > 12 || period == 0 && c.Hour is >= 1 and <= 7)
                return -1;
            var hour = period == 0 ? c.Hour : c.Hour % 12 + (period > 0 ? 12 : 0);
            return hour * 60 + c.Minute;
        }).ToArray();
        if (hours.Length == 0 || hours.Any(h => h < 0))
            return new(new(null, 0, $"Para programar el {dateLabel}, ¿me confirmas la hora de entrega con a. m. o p. m.?",
                true, Label: $"Aclarar hora de reserva · {dateLabel}"), ProductText: productText);
        var earliest = hours.Min();
        if (earliest < 60)
            return new(new(null, 0, $"Para el {dateLabel}, ¿puedes elegir una hora de entrega que permita preparar el pedido ese mismo día?",
                true, Label: $"Revisar hora de reserva · {dateLabel}"), ProductText: productText);
        var local = day.ToDateTime(new TimeOnly(earliest / 60, earliest % 60));
        var delivery = ColombiaTimeHelper.ConvertColombiaToUtc(local);
        return new(new(null, 0, null, Label: $"Reserva · {dateLabel}",
            Schedule: new(delivery, delivery.AddHours(-1))), ProductText: productText);
    }

    private static int PeriodOf(string text) => text.Length == 0 ? 0
        : text[0] == 'p' || text.EndsWith("tarde", StringComparison.Ordinal) || text.EndsWith("noche", StringComparison.Ordinal) ? 1 : -1;

    private static int? ReadHour(string value) => value switch
    {
        "once" => 11, "doce" => 12, _ => WhatsAppProductSuggestions.Number(value)
    };

    private static int ReadMinutes(Match match) => match.Groups["fraction"].Value switch
    {
        "media" => 30, "cuarto" => 15, _ => WhatsAppProductSuggestions.Number(match.Groups["minutes"].Value) ?? 0
    };

    private static Match DateMatch(string text)
    {
        var date = DateReference.Match(text);
        if (date.Success) return date;
        var numeric = NumericDate.Match(text);
        if (numeric.Success) return numeric;
        var relative = RelativeDay.Match(text);
        return relative.Success ? relative : Weekday.Match(text);
    }

    private static DateOnly? RequestedDate(string text, DateOnly today)
    {
        var date = DateMatch(text);
        var relative = date.Groups["relative"].Value;
        if (relative.Length > 0) return today.AddDays(relative == "hoy" ? 0 : relative == "manana" ? 1 : 2);
        var weekday = Array.IndexOf(Weekdays, date.Groups["weekday"].Value);
        if (weekday >= 0)
        {
            var interval = (weekday - (int)today.DayOfWeek + 7) % 7;
            return today.AddDays(interval == 0 ? 7 : interval);
        }
        if (!int.TryParse(date.Groups["day"].Value, out var day)) return null;
        var monthName = date.Groups["month"].Value;
        var month = int.TryParse(date.Groups["monthNumber"].Value, out var monthNumber) ? monthNumber
            : monthName.Length == 0 ? today.Month : Array.IndexOf(Colombian.DateTimeFormat.MonthNames, monthName) + 1;
        var year = int.TryParse(date.Groups["year"].Value, out var explicitYear) ? explicitYear : today.Year;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        return new DateOnly(year, month, day);
    }
}

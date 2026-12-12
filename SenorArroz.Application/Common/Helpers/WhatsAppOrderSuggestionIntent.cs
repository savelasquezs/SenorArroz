using System.Globalization;
using System.Text.RegularExpressions;

namespace SenorArroz.Application.Common.Helpers;

public static class WhatsAppOrderSuggestionIntent
{
    public sealed record Intent(WhatsAppProductSuggestions.Match Suggestion, DateOnly? ConfirmationDay = null);

    private static readonly CultureInfo Colombian = CultureInfo.GetCultureInfo("es-CO");
    private static readonly Regex Reconfirmation = new(
        @"\b(?:reconfirm\w*|confirm(?:ar(?:te|les?)?|as?|ame|o|amos))\s+(?:nuevamente\s+|de nuevo\s+)?(?:el|la|mi|nuestro)\s+(?:pedido|reserva)\b");
    private static readonly Regex ReservationRequest = new(
        @"\b(?:encarg(?:ar\w*|o|amos)|reserv(?:ar\w*|a)|(?:(?:van\s+a\s+)?trabajar|trabajan|atienden|abren)\s+(?:el\s+)?[0-9]{1,2}|(?:pedido|arroz)\b[^.!?\n]{0,65}\bpara\s+el\s+[0-9]{1,2})\b");
    private static readonly Regex OrderCue = new(@"\b(?:arroz|pedido|cajas?|encarg\w*|reserv\w*)\b");
    private static readonly Regex Cancellation = new(
        @"\b(?:cancel\w*|anul\w*|no\s+(?:quiero|voy\s+a|necesito)\s+(?:confirm\w*|reserv\w*|encarg\w*|pedir))\b");
    private static readonly Regex Addition = new(@"\b(?:agreg\w*|adicion\w*|anad\w*)\b");
    private static readonly Regex Capacity = new(
        @"\b(?<people>\d{1,2}|un[oa]?|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez)\s+(?:personas?|porciones?)\b");
    private static readonly Regex DateReference = new(
        @"\b(?:(?<day>\d{1,2})\s+de\s+(?<month>enero|febrero|marzo|abril|mayo|junio|julio|agosto|septiembre|octubre|noviembre|diciembre)(?:\s+de\s+(?<year>20\d{2}))?|(?:(?:para|trabajar|trabajan|atienden|abren)\s+el|(?:pedido|reserva)\s+del|(?:el\s+)?dia)\s+(?<day>\d{1,2}))(?![\d:/.,]\d)\b");
    private static readonly Regex DeliveryCue = new(
        @"\b(?:traer\w*|entreg\w*|lleg\w*|domicilio|despach\w*)\b");
    private static readonly Regex Deadline = new(
        @"\b(?:antes\s+de\s+las|a\s+mas\s+tardar\s+(?:a\s+)?las)\s+(?<hour>\d{1,2}|una|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|once|doce)(?::(?<minutes>[0-5]\d)|\s+y\s+(?<fraction>media|cuarto)|\s+en\s+punto)?(?:\s*(?<period>[ap])\.?\s*m\.?)?\b(?!:\d)");

    public static Intent? Find(string message, DateTime timestamp, string? previous)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 4096) return null;
        var text = WhatsAppProductSuggestions.Normalize(message);
        var context = previous is null ? "" : WhatsAppProductSuggestions.Normalize(previous);
        if (Cancellation.IsMatch(text)) return null;
        var today = ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc));
        var date = RequestedDate(text, today);
        var reconfirming = Reconfirmation.IsMatch(text) || date.HasValue && Reconfirmation.IsMatch(context) && !Addition.IsMatch(text);
        if (reconfirming && ((date ?? RequestedDate(context, today)).HasValue || Regex.IsMatch(text, @"\breserva\b")))
            return new(new(null, 0, "¿Me compartes el número del pedido para revisar tu reserva?", true,
                Label: "Revisar reserva"), date ?? RequestedDate(context, today));

        var counts = Capacity.Matches(text).Select(m => WhatsAppProductSuggestions.Number(m.Groups["people"].Value)).Distinct().ToArray();
        var reservation = ReservationRequest.IsMatch(text)
            || counts.Length > 0 && ReservationRequest.IsMatch(context);
        if (reservation && (OrderCue.IsMatch(text) || OrderCue.IsMatch(context))
            && (date ?? RequestedDate(context, today)) is { } requested && requested > today)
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

    private static DateOnly? RequestedDate(string text, DateOnly today)
    {
        if (Regex.IsMatch(text, @"\b(?:pedido|reserva|para|dia\s+de)\s+(?:de\s+)?manana\b"))
            return today.AddDays(1);
        var date = DateReference.Match(text);
        if (!int.TryParse(date.Groups["day"].Value, out var day)) return null;
        var monthName = date.Groups["month"].Value;
        var month = monthName.Length == 0 ? today.Month : Array.IndexOf(Colombian.DateTimeFormat.MonthNames, monthName) + 1;
        var year = int.TryParse(date.Groups["year"].Value, out var explicitYear) ? explicitYear : today.Year;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        return new DateOnly(year, month, day);
    }
}

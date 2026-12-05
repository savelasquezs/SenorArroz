using System.Globalization;
using System.Text.RegularExpressions;

namespace SenorArroz.Application.Features.BankPayments;

public sealed record ReceiptReading(decimal? Amount, string? Date, string? Time, string? Reference,
    string? DestinationLastFour, string? Payer, string Status, string? DestinationKey = null, int DestinationKeyReadVersion = 0)
{
    public DateOnly? OperationDate => DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var value) ? value : null;

    public short? Minute => TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var value) ? (short)(value.Hour * 60 + value.Minute) : null;
}

public sealed record TransferAlertReading(string Format, decimal Amount, DateOnly Date, short Minute,
    string Account, string Payer, string? Reference);

public static partial class BankReconciliationRules
{
    public static string? Match(ReceiptReading receipt, decimal amount, string account, TransferAlertReading alert,
        string? allowedKey = null)
    {
        if (receipt.Status != "completed" || receipt.Amount != amount || alert.Amount != amount ||
            account != alert.Account || receipt.OperationDate != alert.Date ||
            (receipt.DestinationLastFour is not null && receipt.DestinationLastFour != account))
            return null;

        var receiptReference = NormalizeReference(receipt.Reference);
        var alertReference = NormalizeReference(alert.Reference);
        var destinationMatches = DestinationMatches(receipt, account, alert.Format, allowedKey);
        if (alert.Format == "key" && !destinationMatches) return null;
        if (alertReference is not null)
            return receiptReference == alertReference && (receipt.Minute is null || receipt.Minute == alert.Minute)
                ? "reference" : null;

        return destinationMatches && receipt.Minute == alert.Minute ? "amountMinute" : null;
    }

    public static bool DestinationMatches(ReceiptReading receipt, string account, string format, string? allowedKey)
    {
        if (receipt.DestinationLastFour is { } digits && digits != account) return false;
        return format == "key"
            ? NormalizeKey(allowedKey) is { } key && key == NormalizeKey(receipt.DestinationKey)
            : receipt.DestinationLastFour == account;
    }

    public static string? NormalizeKey(string? value)
    {
        var key = value?.Trim();
        if (key?.StartsWith('@') == true) key = key[1..];
        return key is { Length: > 0 and <= 40 } &&
            key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')
            ? key.ToLowerInvariant() : null;
    }

    public static string? NormalizeReference(string? value)
    {
        var reference = value?.Trim().ToUpperInvariant();
        return reference is { Length: > 0 and <= 80 } ? reference : null;
    }

    public static bool NameMatches(string? receiptPayer, string alertPayer)
    {
        var names = NameWords(receiptPayer);
        return NameWords(alertPayer).Count(names.Contains) >= 2;
    }

    private static HashSet<string> NameWords(string? value) => (value ?? "").Normalize(System.Text.NormalizationForm.FormD)
        .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
        .Aggregate(new System.Text.StringBuilder(), (text, character) => text.Append(char.IsLetter(character)
            ? char.ToUpperInvariant(character) : ' '))
        .ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => word.Length >= 3).ToHashSet();

    public static TransferAlertReading? ParseAlert(string body)
    {
        var text = Whitespace().Replace(body.Normalize(), " ");
        foreach (var (format, pattern) in new[] { ("direct", Direct()), ("key", Key()), ("qr", Qr()) })
        {
            var match = pattern.Match(text);
            if (!match.Success) continue;
            var groups = match.Groups;
            var dateParts = groups["date"].Value.Split('/');
            if (dateParts[2].Length == 2) dateParts[2] = "20" + dateParts[2];
            if (!DateOnly.TryParseExact(string.Join('/', dateParts), "d/M/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) ||
                !decimal.TryParse(groups["amount"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ||
                !TimeOnly.TryParseExact(groups["time"].Value, "H:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var time) || amount <= 0)
                continue;

            var period = groups["period"].Value;
            if (period.Length > 0 && (time.Hour is 0 or > 12)) continue;
            var hour = period.Length == 0 ? time.Hour : time.Hour % 12 + (char.ToUpperInvariant(period[0]) == 'P' ? 12 : 0);
            var referenceMatch = Reference().Match(text, match.Index + match.Length);
            return new(format, amount, date, (short)(hour * 60 + time.Minute), groups["account"].Value,
                groups["payer"].Value.Trim(), NormalizeReference(referenceMatch.Groups["reference"].Value));
        }
        return null;
    }

    private const string Amount = @"\$\s*(?<amount>\d{1,3}(?:,\d{3})+(?:\.\d{2})?|\d+(?:\.\d{2})?)(?![\d,])";
    private const string Account = @"en tu cuenta\s+\*{1,4}(?<account>\d{4})(?!\d)";
    private const string OperationTime = @"(?:,\s*|\s+)el\s+(?<date>\d{1,2}/\d{1,2}/(?:\d{4}|\d{2}))\s+a las\s+(?<time>\d{1,2}:\d{2})(?:\s*(?<period>[ap]\.?\s*m\.?))?(?!\d)";
    private const string Payer = @"(?<payer>[\p{L}\p{M} .'\-]{2,140})";
    private const RegexOptions AlertOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"Bancolombia:\s*recibiste una transferencia por\s*" + Amount + @"\s+de\s+" + Payer + @"\s+" + Account + OperationTime, AlertOptions)]
    private static partial Regex Direct();

    [GeneratedRegex(@"Bancolombia:\s*(?:[^:,$]{1,100},\s*)?recibiste una transferencia de\s+" + Payer + @"\s+por\s+" + Amount + @"\s+" + Account + @"\s+conectad[ao]\s+a la llave\s+\S+" + OperationTime, AlertOptions)]
    private static partial Regex Key();

    [GeneratedRegex(@"Bancolombia:\s*(?:[^:,$]{1,100},\s*)?recibiste un pago de\s+" + Payer + @"\s+por\s+" + Amount + @"\s+" + Account + @"\s+conectad[ao]\s+a la llave\s+\S+" + OperationTime, AlertOptions)]
    private static partial Regex Qr();

    [GeneratedRegex(@"\G[\s.,]*(?:n[uú]mero de transacci[oó]n|referencia de la transferencia|referencia de la transacci[oó]n)\s*[:#]?\s*(?<reference>[A-Z0-9-]{4,80})\b", AlertOptions)]
    private static partial Regex Reference();
}

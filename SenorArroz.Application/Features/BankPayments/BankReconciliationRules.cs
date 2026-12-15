using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SenorArroz.Application.Features.BankPayments;

public sealed record ReceiptReading(decimal? Amount, string? Date, string? Time, string? Reference,
    string? DestinationLastFour, string? Payer, string Status, string? DestinationKey = null,
    int DestinationKeyReadVersion = 0, string? SourceAccountHash = null)
{
    public DateOnly? OperationDate => DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var value) ? value : null;

    public short? Minute => TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var value) ? (short)(value.Hour * 60 + value.Minute) : null;
}

public sealed record TransferAlertReading(string Format, decimal Amount, DateOnly Date, short Minute,
    string Account, string Payer, string? Reference, string? SourceAccountHash = null, string? DestinationCode = null);

public enum TransferMatchStage
{
    Reference = 1,
    ExactMinute,
    OneMinute,
    Payer,
    SourceAccount
}

public sealed record TransferMatchReceipt(int PaymentId, decimal Amount, ReceiptReading Reading, string? AllowedKey,
    string? QrMerchantCode = null);
public sealed record TransferMatchAlert(int Id, TransferAlertReading Reading);
public sealed record TransferMatch(int PaymentId, int AlertId, TransferMatchStage Stage)
{
    public string Rule => Stage switch
    {
        TransferMatchStage.Reference => "reference",
        TransferMatchStage.ExactMinute => "amountMinute",
        TransferMatchStage.OneMinute => "amountOneMinute",
        TransferMatchStage.Payer => "amountPayerMinutes",
        TransferMatchStage.SourceAccount => "amountSourceMinutes",
        _ => throw new ArgumentOutOfRangeException(nameof(Stage))
    };
}

public static partial class BankReconciliationRules
{
    public static string? Match(ReceiptReading receipt, decimal amount, string account, TransferAlertReading alert,
        string? allowedKey = null, string? qrMerchantCode = null)
    {
        if (receipt.Status != "completed" || receipt.Amount != amount || alert.Amount != amount ||
            account != alert.Account || receipt.OperationDate != alert.Date ||
            (receipt.DestinationLastFour is not null && receipt.DestinationLastFour != account))
            return null;

        var receiptReference = NormalizeReference(receipt.Reference);
        var alertReference = NormalizeReference(alert.Reference);
        var destinationMatches = DestinationMatches(receipt, account, alert, allowedKey, qrMerchantCode);
        if ((alert.Format == "key" || alert.Format == "qr" && qrMerchantCode is not null) && !destinationMatches) return null;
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

    public static bool DestinationMatches(ReceiptReading receipt, string account, TransferAlertReading alert,
        string? allowedKey, string? qrMerchantCode) =>
        alert.Format == "qr" && qrMerchantCode is not null
            ? (receipt.DestinationLastFour is null || receipt.DestinationLastFour == account) &&
                NormalizeMerchantCode(qrMerchantCode) is { } code && code == NormalizeMerchantCode(receipt.DestinationKey) &&
                code == NormalizeMerchantCode(alert.DestinationCode)
            : DestinationMatches(receipt, account, alert.Format, allowedKey);

    public static TransferMatchStage? Stage(ReceiptReading receipt, decimal amount, string account,
        TransferAlertReading alert, string? allowedKey, string? qrMerchantCode = null, bool allowUnreadableDirect = false)
    {
        if ((receipt.Status != "completed" &&
                !(allowUnreadableDirect && receipt.Status == "unreadable" && alert.Format == "direct")) ||
            receipt.Amount != amount || alert.Amount != amount ||
            receipt.OperationDate != alert.Date || alert.Account != account ||
            !DestinationMatches(receipt, account, alert, allowedKey, qrMerchantCode)) return null;

        var difference = receipt.Minute is short minute ? Math.Abs(minute - alert.Minute) : (int?)null;
        if (NormalizeReference(alert.Reference) is { } bankReference)
            return bankReference == NormalizeReference(receipt.Reference) && (difference is null or <= 5)
                ? TransferMatchStage.Reference : null;

        return difference switch
        {
            0 => TransferMatchStage.ExactMinute,
            1 => TransferMatchStage.OneMinute,
            2 or 3 when SamePayer(receipt.Payer, alert.Payer) => TransferMatchStage.Payer,
            4 or 5 when receipt.SourceAccountHash is { Length: 64 } source && source == alert.SourceAccountHash =>
                TransferMatchStage.SourceAccount,
            _ => null
        };
    }

    public static IReadOnlyList<TransferMatch> MatchInStages(string account, IEnumerable<TransferMatchReceipt> receipts,
        IEnumerable<TransferMatchAlert> alerts, TransferMatchStage lastStage = TransferMatchStage.SourceAccount)
    {
        var alertGroups = alerts.ToLookup(x => (x.Reading.Date, x.Reading.Amount));
        var edges = (from receipt in receipts
                     where receipt.Reading.OperationDate.HasValue
                     from alert in alertGroups[(receipt.Reading.OperationDate.Value, receipt.Amount)]
                     let stage = Stage(receipt.Reading, receipt.Amount, account, alert.Reading, receipt.AllowedKey, receipt.QrMerchantCode)
                     where stage.HasValue && stage.Value <= lastStage
                     select new TransferMatch(receipt.PaymentId, alert.Id, stage.Value)).ToLookup(x => x.Stage);
        var matched = new List<TransferMatch>();
        var reservedPayments = new HashSet<int>();
        var reservedAlerts = new HashSet<int>();
        foreach (var stage in Enum.GetValues<TransferMatchStage>())
        {
            var available = edges[stage].Where(edge => !reservedPayments.Contains(edge.PaymentId) &&
                !reservedAlerts.Contains(edge.AlertId)).ToArray();
            var byPayment = available.ToLookup(x => x.PaymentId);
            var byAlert = available.ToLookup(x => x.AlertId);
            matched.AddRange(available.Where(edge => byPayment[edge.PaymentId].Count() == 1 && byAlert[edge.AlertId].Count() == 1));
            reservedPayments.UnionWith(byPayment.Select(x => x.Key));
            reservedAlerts.UnionWith(byAlert.Select(x => x.Key));
        }
        return matched;
    }

    public static string? HashSourceAccount(string? account)
    {
        if (account is null || account.Any(character => !char.IsAsciiDigit(character) && character is not (' ' or '.' or '-')))
            return null;
        var digits = string.Concat(account.Where(char.IsAsciiDigit));
        return digits.Length is >= 8 and <= 20 ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(digits))) : null;
    }

    public static string? NormalizeKey(string? value)
    {
        var key = value?.Trim();
        if (key?.StartsWith('@') == true) key = key[1..];
        return key is { Length: > 0 and <= 40 } &&
            key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')
            ? key.ToLowerInvariant() : null;
    }

    public static string? NormalizeMerchantCode(string? value)
    {
        var code = value?.Trim();
        return code is { Length: >= 6 and <= 24 } && code.All(char.IsAsciiDigit) ? code : null;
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

    private static bool SamePayer(string? receiptPayer, string alertPayer)
    {
        var receiptWords = NameWords(receiptPayer);
        return receiptWords.Count >= 2 && receiptWords.SetEquals(NameWords(alertPayer));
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
                groups["payer"].Value.Trim(), NormalizeReference(referenceMatch.Groups["reference"].Value),
                HashSourceAccount(SourceAccount().Match(text, match.Index + match.Length).Groups["account"].Value),
                NormalizeMerchantCode(groups["destinationCode"].Value));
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

    [GeneratedRegex(@"Bancolombia:\s*(?:[^:,$]{1,100},\s*)?recibiste un pago de\s+" + Payer + @"\s+por\s+" + Amount + @"\s+" + Account + @"\s+conectad[ao]\s+a la llave\s+(?<destinationCode>\S+?)" + OperationTime, AlertOptions)]
    private static partial Regex Qr();

    [GeneratedRegex(@"\G[\s.,]*(?:n[uú]mero de transacci[oó]n|referencia de la transferencia|referencia de la transacci[oó]n)\s*[:#]?\s*(?<reference>[A-Z0-9-]{4,80})\b", AlertOptions)]
    private static partial Regex Reference();

    [GeneratedRegex(@"\bcuenta (?:de )?origen\s*[:#]?\s*(?<account>[0-9][0-9 .-]{6,32}[0-9])(?![\d*])", AlertOptions)]
    private static partial Regex SourceAccount();
}

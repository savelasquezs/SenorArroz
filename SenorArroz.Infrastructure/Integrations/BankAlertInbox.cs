using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.BankPayments;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Infrastructure.Integrations;

public sealed record RedirectedBankMail(string? MessageId, string? Sender, string? Text, string? Html);

public sealed partial class BankAlertInbox(ApplicationDbContext db, ICurrentTenant tenant,
    IOptions<BankReconciliationOptions> options, IClock clock)
{
    public async Task ReceiveAsync(RedirectedBankMail mail, CancellationToken ct)
    {
        var settings = options.Value.Tenants.GetValueOrDefault(tenant.TenantId);
        if (settings is not { Enabled: true, UsesCloudflare: true } ||
            mail.MessageId?.Trim() is not { Length: > 2 and <= 512 } messageId ||
            messageId[0] != '<' || messageId[^1] != '>' || messageId.Any(char.IsWhiteSpace) ||
            !AllowedSender(mail.Sender?.Trim().ToLowerInvariant()))
            return;

        var alert = Read(mail.Text, settings);
        if (alert is null && mail.Html is { Length: <= 200_000 })
            alert = Read(mail.Html, settings, html: true);
        if (alert is null) return;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        await RecordAsync(MessageKey(messageId), alert, ct);
        await transaction.CommitAsync(ct);
    }

    internal static bool AllowedSender(string? address) =>
        address?.Split('@') is [{ Length: > 0 }, "an.notificacionesbancolombia.com" or "ayn.notificacionesbancolombia.com"];

    internal static string MessageKey(string messageId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(messageId.Trim())));

    internal static TransferAlertReading? Read(string? content, BankReconciliationTenantOptions settings, bool html = false)
    {
        if (content is not { Length: > 0 and <= 200_000 }) return null;
        if (html) content = WebUtility.HtmlDecode(Tags().Replace(content, " "));
        var alert = BankReconciliationRules.ParseAlert(content);
        return alert is { Amount: < 10_000_000_000m } && settings.Banks.Values.Any(x => x.LastFour == alert.Account)
            ? alert : null;
    }

    internal Task LockAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({tenant.TenantId}, -34921)", ct);

    internal async Task RecordAsync(string messageKey, TransferAlertReading alert, CancellationToken ct)
    {
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO bank_transfer_alert(tenant_id, message_key, format, account, amount, operation_date, minute, payer, reference)
            VALUES ({tenant.TenantId}, {messageKey}, {alert.Format}, {alert.Account}, {alert.Amount}, {alert.Date}, {alert.Minute}, {alert.Payer}, {alert.Reference})
            ON CONFLICT DO NOTHING
            """, ct);
        if (inserted == 0) return;

        var day = alert.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var now = clock.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE bank_payment_receipt AS receipt SET next_check_at = {now}
            FROM bank_payment AS payment
            WHERE receipt.tenant_id = {tenant.TenantId} AND payment.tenant_id = receipt.tenant_id
              AND receipt.bank_payment_id = payment.id AND NOT receipt.auto_blocked
              AND receipt.next_check_at > {now}
              AND (payment.amount = {alert.Amount} OR receipt.reading_json::jsonb ->> 'Reference' = {alert.Reference})
              AND receipt.reading_json::jsonb ->> 'Date' = {day}
            """, ct);
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();
}

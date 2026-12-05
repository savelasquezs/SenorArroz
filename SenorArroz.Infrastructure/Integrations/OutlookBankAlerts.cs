using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.BankPayments;
using SenorArroz.Domain.Entities;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Helpers;

namespace SenorArroz.Infrastructure.Integrations;

public sealed partial class OutlookBankAlerts(HttpClient http, ApplicationDbContext db, ICurrentTenant tenant,
    IIntegrationSecretProtector secrets, IOptions<BankReconciliationOptions> options, IClock clock)
{
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string Authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    private const string Scope = "offline_access Mail.Read User.Read";
    private readonly BankReconciliationOptions configuration = options.Value;
    private BankReconciliationTenantOptions? Settings => configuration.Tenants.GetValueOrDefault(tenant.TenantId);
    private DbSet<BankReconciliationMailbox> Mailboxes => db.Set<BankReconciliationMailbox>();

    public static int OAuthTenant(string? state) =>
        int.TryParse(state?.Split('.', 2)[0], out var tenantId) ? tenantId : 0;

    public async Task<bool?> IsConnectedAsync(CancellationToken ct)
    {
        if (!Ready()) return null;
        var source = SourceKey();
        return await Mailboxes.AnyAsync(x => x.ProtectedRefreshToken != null && x.SourceKey == source, ct);
    }

    public async Task<string?> BeginAsync(CancellationToken ct)
    {
        if (!Ready()) return null;
        await using var gate = await PostgreSqlSessionLock.AcquireAsync(db.Database, -34922, tenant.TenantId.ToString(CultureInfo.InvariantCulture), ct);
        var mailbox = await Mailboxes.SingleOrDefaultAsync(ct);
        if (mailbox is null)
        {
            mailbox = new BankReconciliationMailbox { TenantId = tenant.TenantId, NextSyncAt = clock.UtcNow };
            Mailboxes.Add(mailbox);
        }
        var state = $"{tenant.TenantId}.{RandomToken()}";
        var verifier = RandomToken();
        mailbox.OAuthStateHash = Hash(state);
        mailbox.ProtectedVerifier = secrets.Protect(verifier);
        mailbox.OAuthExpiresAt = clock.UtcNow.AddMinutes(10);
        await db.SaveChangesAsync(ct);
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = configuration.ClientId, ["response_type"] = "code", ["response_mode"] = "query",
            ["redirect_uri"] = Callback(), ["scope"] = Scope, ["state"] = state,
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256", ["login_hint"] = Settings!.MailboxAddress
        };
        return $"{Authority}/authorize?{string.Join('&', parameters.Select(x => $"{x.Key}={Uri.EscapeDataString(x.Value)}"))}";
    }

    public async Task<bool> CompleteAsync(string state, string code, CancellationToken ct)
    {
        if (!Ready() || state.Length > 150 || code.Length > 8192) return false;
        await using var gate = await PostgreSqlSessionLock.AcquireAsync(db.Database, -34922, tenant.TenantId.ToString(CultureInfo.InvariantCulture), ct);
        var mailbox = await Mailboxes.SingleOrDefaultAsync(ct);
        if (mailbox?.OAuthStateHash is null || mailbox.ProtectedVerifier is null || mailbox.OAuthExpiresAt < clock.UtcNow ||
            !EqualsSecret(mailbox.OAuthStateHash, Hash(state)))
            return false;

        var verifier = secrets.Unprotect(mailbox.ProtectedVerifier);
        mailbox.OAuthStateHash = mailbox.ProtectedVerifier = null;
        mailbox.OAuthExpiresAt = null;
        await db.SaveChangesAsync(ct);
        var tokens = await ExchangeAsync(new Dictionary<string, string>
        {
            ["code"] = code, ["code_verifier"] = verifier, ["grant_type"] = "authorization_code",
            ["redirect_uri"] = Callback()
        }, ct);
        var profile = await GetAsync($"{Graph}/me?$select=id,mail,userPrincipalName", tokens.Access, ct);
        if (!(Read(profile, "mail")?.Equals(Settings!.MailboxAddress, StringComparison.OrdinalIgnoreCase) == true ||
              Read(profile, "userPrincipalName")?.Equals(Settings!.MailboxAddress, StringComparison.OrdinalIgnoreCase) == true))
            return false;

        await GetAsync($"{Graph}/me/mailFolders/{Uri.EscapeDataString(Settings!.FolderId)}?$select=id", tokens.Access, ct);
        if (Read(profile, "id") is not string mailboxObjectId) return false;
        if (mailbox.SourceKey != SourceKey() || mailbox.MailboxObjectId != mailboxObjectId)
        {
            mailbox.SubscriptionId = null;
            mailbox.SubscriptionExpiresAt = null;
            mailbox.DeltaLink = null;
        }
        mailbox.ProtectedRefreshToken = secrets.Protect(tokens.Refresh ?? throw new InvalidOperationException());
        mailbox.SourceKey = SourceKey();
        mailbox.MailboxObjectId = mailboxObjectId;
        mailbox.IsCaughtUp = false;
        mailbox.NextSyncAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> SignalAsync(JsonElement body, CancellationToken ct)
    {
        if (!Ready() || !body.TryGetProperty("value", out var notifications) || notifications.ValueKind != JsonValueKind.Array)
            return false;
        var mailbox = await Mailboxes.AsNoTracking().SingleOrDefaultAsync(ct);
        if (mailbox?.SubscriptionId is null || mailbox.SourceKey != SourceKey()) return false;
        var accepted = notifications.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
            Read(item, "subscriptionId") == mailbox.SubscriptionId &&
            EqualsSecret(Settings!.ClientState, Read(item, "clientState") ?? ""));
        if (!accepted) return false;
        var removed = notifications.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
            Read(item, "subscriptionId") == mailbox.SubscriptionId && Read(item, "lifecycleEvent") == "subscriptionRemoved" &&
            EqualsSecret(Settings!.ClientState, Read(item, "clientState") ?? ""));
        var update = Mailboxes.Where(x => x.Id == mailbox.Id && x.SubscriptionId == mailbox.SubscriptionId);
        if (removed)
            await update.ExecuteUpdateAsync(set => set.SetProperty(x => x.NextSyncAt, clock.UtcNow)
                .SetProperty(x => x.SubscriptionExpiresAt, (DateTime?)null)
                .SetProperty(x => x.IsCaughtUp, false), ct);
        else
            await update.ExecuteUpdateAsync(set => set.SetProperty(x => x.NextSyncAt, clock.UtcNow)
                .SetProperty(x => x.IsCaughtUp, false), ct);
        return true;
    }

    public async Task SynchronizeAsync(CancellationToken ct)
    {
        if (!Ready()) return;
        var source = SourceKey();
        if (!await Mailboxes.AnyAsync(x => x.ProtectedRefreshToken != null && x.SourceKey == source &&
            x.NextSyncAt <= clock.UtcNow, ct)) return;
        await using var gate = await PostgreSqlSessionLock.AcquireAsync(db.Database, -34922, tenant.TenantId.ToString(CultureInfo.InvariantCulture), ct);
        var mailbox = await Mailboxes.SingleOrDefaultAsync(x => x.ProtectedRefreshToken != null && x.SourceKey == source &&
            x.NextSyncAt <= clock.UtcNow, ct);
        if (mailbox is null) return;
        var due = clock.UtcNow.AddMinutes(2);
        mailbox.NextSyncAt = due;
        mailbox.IsCaughtUp = false;
        await db.SaveChangesAsync(ct);
        var tokens = await ExchangeAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = secrets.Unprotect(mailbox.ProtectedRefreshToken!)
        }, ct);
        if (tokens.Refresh is not null)
        {
            mailbox.ProtectedRefreshToken = secrets.Protect(tokens.Refresh);
            await db.SaveChangesAsync(ct);
        }

        await EnsureSubscriptionAsync(mailbox, tokens.Access, ct);
        var complete = false;
        for (var pageNumber = 0; pageNumber < 12; pageNumber++)
        {
            JsonElement page;
            try
            {
                page = await GetAsync(mailbox.DeltaLink ?? InitialDelta(), tokens.Access, ct);
            }
            catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Gone && mailbox.DeltaLink is not null)
            {
                mailbox.DeltaLink = null;
                await db.SaveChangesAsync(ct);
                continue;
            }

            var batch = new List<(string MessageKey, TransferAlertReading Alert)>();
            foreach (var row in page.GetProperty("value").EnumerateArray())
            {
                var item = await ReadAlertAsync(row, tokens.Access, ct);
                if (item is not null) batch.Add(item.Value);
            }
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({tenant.TenantId}, -34921)", ct);
            foreach (var item in batch)
                await RecordAsync(item.MessageKey, item.Alert, ct);
            mailbox.DeltaLink = Read(page, "@odata.nextLink") ?? Read(page, "@odata.deltaLink") ?? throw new JsonException();
            complete = !page.TryGetProperty("@odata.nextLink", out _);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            if (complete) break;
        }
        var settled = await Mailboxes.Where(x => x.Id == mailbox.Id && x.NextSyncAt == due)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.NextSyncAt, complete ? clock.UtcNow.AddMinutes(30) : clock.UtcNow)
                .SetProperty(x => x.IsCaughtUp, complete), ct);
        if (settled > 0 && complete)
        {
            await db.Set<BankPaymentReceipt>().Where(x => x.Status == "proposed" && x.NextCheckAt > clock.UtcNow)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.NextCheckAt, clock.UtcNow), ct);
            await EnrichQrAlertsAsync(tokens.Access, ct);
        }
    }

    private async Task EnrichQrAlertsAsync(string token, CancellationToken ct)
    {
        var accounts = Settings!.Banks.Values.Where(x => BankReconciliationRules.NormalizeMerchantCode(x.QrMerchantCode) != null)
            .Select(x => x.LastFour).ToArray();
        if (accounts.Length == 0) return;
        var oldestDay = DateOnly.FromDateTime(ColombiaTimeHelper.ConvertUtcToColombiaCalendarDate(clock.UtcNow).AddDays(-14));
        var pending = await db.Set<BankTransferAlert>().AsNoTracking()
            .Where(x => x.Format == "qr" && x.DestinationCode == null && x.OperationDate >= oldestDay && accounts.Contains(x.Account))
            .OrderByDescending(x => x.OperationDate).ThenByDescending(x => x.Minute).Take(150)
            .Select(x => new { x.MessageKey, x.OperationDate }).ToListAsync(ct);
        if (pending.Count == 0) return;

        var keys = pending.Select(x => x.MessageKey).ToHashSet(StringComparer.Ordinal);
        var from = ColombiaTimeHelper.ConvertColombiaToUtc(pending.Min(x => x.OperationDate).ToDateTime(TimeOnly.MinValue));
        string? url = $"{Graph}/me/mailFolders/{Uri.EscapeDataString(Settings.FolderId)}/messages" +
            $"?$select=id,internetMessageId,from,receivedDateTime&$orderby=receivedDateTime%20desc&$top=75" +
            $"&$filter={Uri.EscapeDataString($"receivedDateTime ge {from:yyyy-MM-ddTHH:mm:ssZ}")}";
        for (var page = 0; page < 6 && url != null && keys.Count > 0; page++)
        {
            var result = await GetAsync(url, token, ct);
            var evidence = new List<(string MessageKey, TransferAlertReading Alert)>();
            foreach (var row in result.GetProperty("value").EnumerateArray())
            {
                if (Read(row, "id") is not string id || !keys.Remove(MessageKey(row, id))) continue;
                var item = await ReadAlertAsync(row, token, ct);
                if (item is { Alert: { Format: "qr", DestinationCode: not null } }) evidence.Add(item.Value);
            }
            if (evidence.Count > 0)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({tenant.TenantId}, -34921)", ct);
                foreach (var item in evidence) await RecordAsync(item.MessageKey, item.Alert, ct);
                await transaction.CommitAsync(ct);
            }
            url = Read(result, "@odata.nextLink");
        }
    }

    private async Task EnsureSubscriptionAsync(BankReconciliationMailbox mailbox, string token, CancellationToken ct)
    {
        if (mailbox.SubscriptionExpiresAt > clock.UtcNow.AddHours(12)) return;
        var expires = clock.UtcNow.AddDays(3);
        var endpoint = $"{configuration.PublicBaseUrl.TrimEnd('/')}/api/bankpayments/reconciliation/outlook/notify/{tenant.TenantId}";
        JsonElement reply = default;
        if (mailbox.SubscriptionId is not null)
        {
            try
            {
                reply = await SendAsync(HttpMethod.Patch, $"{Graph}/subscriptions/{Uri.EscapeDataString(mailbox.SubscriptionId)}",
                    token, new { expirationDateTime = expires }, ct);
            }
            catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                mailbox.SubscriptionId = null;
            }
        }
        if (mailbox.SubscriptionId is null)
        {
            var mailboxId = Uri.EscapeDataString(mailbox.MailboxObjectId ?? throw new InvalidOperationException());
            var resource = $"users/{mailboxId}/mailFolders/{Uri.EscapeDataString(Settings!.FolderId)}/messages";
            try
            {
                reply = await SendAsync(HttpMethod.Post, $"{Graph}/subscriptions", token, new
                {
                    changeType = "created,updated", notificationUrl = endpoint, lifecycleNotificationUrl = endpoint,
                    resource, expirationDateTime = expires, clientState = Settings.ClientState
                }, ct);
            }
            catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
            {
                var subscriptions = await GetAsync($"{Graph}/subscriptions", token, ct);
                var existing = subscriptions.GetProperty("value").EnumerateArray().FirstOrDefault(item =>
                    Read(item, "resource") == resource && Read(item, "notificationUrl") == endpoint &&
                    Read(item, "clientState") == Settings.ClientState);
                if (existing.ValueKind == JsonValueKind.Undefined) throw;
                reply = await SendAsync(HttpMethod.Patch, $"{Graph}/subscriptions/{Uri.EscapeDataString(Read(existing, "id")!)}",
                    token, new { expirationDateTime = expires }, ct);
            }
        }
        mailbox.SubscriptionId = Read(reply, "id") ?? throw new JsonException();
        mailbox.SubscriptionExpiresAt = reply.GetProperty("expirationDateTime").GetDateTimeOffset().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    private async Task<(string MessageKey, TransferAlertReading Alert)?> ReadAlertAsync(JsonElement row, string token,
        CancellationToken ct)
    {
        if (row.TryGetProperty("@removed", out _) || Read(row, "id") is not string id) return null;
        var sender = Sender(row);
        if (sender?.Split('@') is not [{ Length: > 0 }, "an.notificacionesbancolombia.com" or "ayn.notificacionesbancolombia.com"])
            return null;
        var messageKey = MessageKey(row, id);
        if (await db.Set<BankTransferAlert>().AnyAsync(x => x.MessageKey == messageKey &&
            (x.Format != "qr" || x.DestinationCode != null), ct)) return null;
        JsonElement message;
        try
        {
            message = await GetAsync($"{Graph}/me/messages/{Uri.EscapeDataString(id)}?$select=from,body,internetMessageHeaders", token, ct);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!Authentic(message, sender) || !message.TryGetProperty("body", out var body)) return null;
        var content = Read(body, "content");
        if (content is not { Length: > 0 and <= 200_000 }) return null;
        if (string.Equals(Read(body, "contentType"), "html", StringComparison.OrdinalIgnoreCase))
            content = WebUtility.HtmlDecode(Tags().Replace(content, " "));
        var alert = BankReconciliationRules.ParseAlert(content);
        return alert is { Amount: < 10_000_000_000m } && Settings!.Banks.Values.Any(x => x.LastFour == alert.Account)
            ? (messageKey, alert) : null;
    }

    private async Task RecordAsync(string messageKey, TransferAlertReading alert, CancellationToken ct)
    {
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO bank_transfer_alert(tenant_id, message_key, format, account, amount, operation_date, minute, payer, reference, source_account_hash, destination_code)
            VALUES ({tenant.TenantId}, {messageKey}, {alert.Format}, {alert.Account}, {alert.Amount}, {alert.Date}, {alert.Minute}, {alert.Payer}, {alert.Reference}, {alert.SourceAccountHash}, {alert.DestinationCode})
            ON CONFLICT DO NOTHING
            """, ct);
        if (inserted == 0 && alert is { Format: "qr", DestinationCode: { } code })
            inserted = await db.Set<BankTransferAlert>().Where(x => x.MessageKey == messageKey && x.Format == "qr" &&
                    x.DestinationCode == null && x.Account == alert.Account && x.Amount == alert.Amount &&
                    x.OperationDate == alert.Date && x.Minute == alert.Minute)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DestinationCode, code), ct);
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

    internal static bool Authentic(JsonElement message, string sender)
    {
        if (Sender(message) != sender || !message.TryGetProperty("internetMessageHeaders", out var headers) ||
            headers.ValueKind != JsonValueKind.Array) return false;
        var auth = headers.EnumerateArray().FirstOrDefault(header =>
            string.Equals(Read(header, "name"), "Authentication-Results", StringComparison.OrdinalIgnoreCase));
        var value = Read(auth, "value") ?? "";
        var domain = sender.Split('@')[^1];
        var match = Dmarc().Match(value);
        return match.Success && string.Equals(match.Groups["domain"].Value, domain, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(string Access, string? Refresh)> ExchangeAsync(Dictionary<string, string> data, CancellationToken ct)
    {
        data["client_id"] = configuration.ClientId;
        data["client_secret"] = configuration.ClientSecret;
        data["scope"] = Scope;
        using var response = await http.PostAsync($"{Authority}/token", new FormUrlEncodedContent(data), ct);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var access = Read(payload, "access_token") ?? throw new JsonException();
        return (access, Read(payload, "refresh_token"));
    }

    private Task<JsonElement> GetAsync(string url, string access, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, url, access, null, ct);

    private async Task<JsonElement> SendAsync(HttpMethod method, string url, string access, object? payload, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != "graph.microsoft.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new InvalidOperationException();
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\", outlook.body-content-type=\"text\", odata.maxpagesize=75");
        if (payload is not null) request.Content = JsonContent.Create(payload);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private string InitialDelta()
    {
        var from = Settings!.SyncFromUtc ?? clock.UtcNow.AddDays(-7);
        if (from.Kind == DateTimeKind.Unspecified) from = DateTime.SpecifyKind(from, DateTimeKind.Utc);
        return $"{Graph}/me/mailFolders/{Uri.EscapeDataString(Settings.FolderId)}/messages/delta" +
            $"?$select=id,internetMessageId,from,receivedDateTime&$filter={Uri.EscapeDataString($"receivedDateTime ge {from.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}")}";
    }

    private string SourceKey() => Hash($"{configuration.ClientId}|{configuration.PublicBaseUrl}|{Settings!.MailboxAddress}|{Settings.FolderId}|{Settings.ClientState}");

    private bool Ready() => Settings is { CanSyncOutlook: true, ClientState.Length: >= 32, FolderId.Length: > 0, MailboxAddress.Length: > 0 }
        && configuration.ClientId.Length > 0 && configuration.ClientSecret.Length > 0
        && Uri.TryCreate(configuration.PublicBaseUrl, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "https";

    private string Callback() => $"{configuration.PublicBaseUrl.TrimEnd('/')}/api/bankpayments/reconciliation/outlook/callback";

    private static bool EqualsSecret(string expected, string received) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(received));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string MessageKey(JsonElement row, string id) => Hash((Read(row, "internetMessageId") ?? id).Trim());
    private static string RandomToken() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string? Read(JsonElement item, string property) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static string? Sender(JsonElement row) => row.TryGetProperty("from", out var from) &&
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty("emailAddress", out var email)
            ? Read(email, "address")?.Trim().ToLowerInvariant() : null;

    [GeneratedRegex(@"(?:^|;)\s*dmarc=pass\b[^;]*?\bheader\.from=(?<domain>[a-z0-9.-]+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Dmarc();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

}

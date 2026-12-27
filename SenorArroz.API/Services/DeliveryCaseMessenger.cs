using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Services;

public sealed class DeliveryCaseMessenger(IApplicationDbContext db, IConfiguration config, IWhatsAppCloudClient cloud)
{
    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    static string? Normalize(string? phone)
    {
        var digits = new string((phone ?? "").Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 10) digits = "57" + digits;
        return digits.Length is >= 8 and <= 15 && digits[0] != '0' ? digits : null;
    }

    public static string? PhoneTag(string? phone) => Normalize(phone) is { } normalized ? Hash(normalized) : null;

    public async Task<(string? Phone, bool Verified)> ContactAsync(int tenant, int owner, int branch, CancellationToken ct)
    {
        if (!config.GetValue("DeliveryCases:LinksEnabled", true)) return (null, false);
        var current = await db.Users.AsNoTracking()
            .Where(u => u.TenantId == tenant && u.Id == owner && u.BranchId == branch && u.Active
                && db.Tenants.Any(t => t.Id == tenant && t.IsActive && t.Status == TenantStatus.Active))
            .Select(u => new {
                u.Phone,
                Shared = db.Users.Any(o => o.TenantId == tenant && o.Active && o.Id != owner && o.Phone == u.Phone),
                Verified = db.DeliveryCaseContacts.Where(c => c.TenantId == tenant && c.UserId == owner && c.VerifiedAt != null)
                    .Select(c => c.PhoneTag).FirstOrDefault()
            }).SingleOrDefaultAsync(ct);
        if (current == null || current.Shared || Normalize(current.Phone) is not { Length: 12 } phone ||
            !phone.StartsWith("573", StringComparison.Ordinal)) return (null, false);
        var configured = Normalize(config[$"DeliveryCases:VerifiedPhones:{tenant}:{owner}"] ?? config[$"StaffMfa:Accounts:{tenant}:{owner}"]);
        return (phone, configured == phone || current.Verified == PhoneTag(phone));
    }

    public async Task<(string? Phone, bool Verified)> DisciplineContactAsync(int tenant, int owner, int branch, CancellationToken ct)
    {
        var (phone, verified) = await ContactAsync(tenant, owner, branch, ct);
        if (phone == null) return (null, false);
        var local = phone[2..];
        var invalid = await db.Users.AsNoTracking().AnyAsync(o => o.TenantId == tenant && o.Active &&
            (o.Id == owner ? o.AccountType != EmployeeAccountType.Personal :
                (o.Phone ?? "").Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").EndsWith(local)), ct);
        return invalid ? (null, false) : (phone, verified);
    }

    private async Task<string?> RecipientAsync(DeliveryCaseAccess entry, CancellationToken ct)
    {
        if (entry.PhoneTag == null) return null;
        var (phone, verified) = await ContactAsync(entry.TenantId, entry.DeliverymanId, entry.BranchId, ct);
        return verified && PhoneTag(phone) == entry.PhoneTag ? phone : null;
    }

    public async Task<bool> ValidRecipientAsync(DeliveryCaseAccess entry, CancellationToken ct) =>
        await RecipientAsync(entry, ct) != null;

    public async Task<WhatsAppCloudSendResult> SendAsync(DeliveryCaseAccess entry, string? code, CancellationToken ct)
    {
        var phone = await RecipientAsync(entry, ct);
        return phone == null ? new(false, null, "unverified")
            : await SendTemplateAsync(entry.TenantId, phone, code, code == null ? entry.Id : null, ct);
    }

    public Task<WhatsAppCloudSendResult> SendEnrollmentAsync(int tenant, string phone, string code, CancellationToken ct) =>
        SendTemplateAsync(tenant, phone, code, null, ct);

    public Task<WhatsAppCloudSendResult> SendNoticeAsync(int tenant,string phone,Guid link,CancellationToken ct) =>
        SendTemplateAsync(tenant,phone,null,link,ct,true);

    private async Task<WhatsAppCloudSendResult> SendTemplateAsync(int tenant, string phone, string? code, Guid? link, CancellationToken ct, bool discipline=false)
    {
        var template = config[discipline ? $"Discipline:{tenant}:Template" : link.HasValue ? "DeliveryCases:LinkTemplate" : "StaffMfa:WhatsAppTemplate"];
        var branch = config.GetValue<int>("StaffMfa:SenderBranchId");
        var number = config["StaffMfa:SenderNumberId"];
        if (string.IsNullOrWhiteSpace(template) ||
            await WhatsAppBranchLineQuery.IsOperationalRecipientAsync(db, tenant, phone, ct))
            return new(false, null, "unverified");
        var line = await db.WhatsAppBranchSettings.AsNoTracking().SingleOrDefaultAsync(x =>
            x.TenantId == tenant && x.BranchId == branch && x.PhoneNumberId == number &&
            x.IsActive && x.IsVerified && !x.CoexistenceEnabled, ct);
        if (line == null || !string.Equals(Hash(line.AccessToken), config["StaffMfa:SenderTokenSha256"], StringComparison.OrdinalIgnoreCase))
            return new(false, null, "unverified");
        return link.HasValue
            ? await cloud.SendPrivateLinkAsync(line.PhoneNumberId, line.AccessToken, phone, template,
                config["DeliveryCases:Language"] ?? "es_CO", (discipline ? "d-" : "") + link.Value.ToString("D"), ct)
            : await cloud.SendAuthenticationTemplateMessageAsync(line.PhoneNumberId, line.AccessToken, phone, template,
                config["StaffMfa:WhatsAppLanguage"] ?? "es_CO", code!, ct);
    }
}

public sealed class DeliveryCaseWorker(IServiceScopeFactory scopes, ILogger<DeliveryCaseWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (await DispatchOneAsync(stoppingToken)) continue; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogWarning("Case dispatch cycle failed ({Type})", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }

    public async Task<bool> DispatchOneAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IApplicationDbContext>();
        var execution = services.GetRequiredService<ITenantExecutionContext>();
        var clock = services.GetRequiredService<IClock>();
        var now = clock.UtcNow;
        Guid id;
        int tenant;
        using (execution.BeginSystemScope())
        {
            var next = await db.DeliveryCaseAccesses.IgnoreQueryFilters().AsNoTracking()
                .Where(x => (x.State == "pending" || x.State == "sending") && x.NextAttempt <= now &&
                    x.ExpiresAt > now && x.RevokedAt == null)
                .OrderBy(x => x.NextAttempt).Select(x => new { x.Id, x.TenantId }).FirstOrDefaultAsync(ct);
            if (next == null) return false;
            (id, tenant) = (next.Id, next.TenantId);
        }
        using var tenantScope = execution.BeginTenantScope(tenant);
        var row = await db.DeliveryCaseAccesses.Include(x => x.Incident)
            .SingleOrDefaultAsync(x => x.Id == id && x.TenantId == tenant && x.NextAttempt <= now &&
                x.RevokedAt == null && (x.State == "pending" || x.State == "sending"), ct);
        if (row == null) return false;
        row.Revision = Guid.NewGuid();
        if (row.State == "sending" || !CanSend(row, now))
        {
            row.State = row.State == "sending" ? "uncertain" : "revoked";
            await db.SaveChangesAsync(ct);
            return true;
        }
        row.State = "sending";
        row.NextAttempt = now.AddMinutes(3);
        row.Retries++;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return false; }
        var result = await services.GetRequiredService<DeliveryCaseMessenger>().SendAsync(row, null, ct);
        row.MessageId = result.WhatsAppMessageId;
        row.State = result.OutcomeUncertain ? "uncertain" : result.Success ? "accepted" : "failed";
        if (result.ErrorMessage == "unverified") row.State = "unverified";
        if (result.ErrorMessage?.StartsWith("Meta WhatsApp HTTP 429:", StringComparison.Ordinal) == true && row.Retries < 4)
        {
            row.State = "pending";
            row.NextAttempt = clock.UtcNow.AddSeconds(30 * (1 << row.Retries));
        }
        await db.DeliveryCaseAccesses.Where(x => x.Id == id && x.State == "sending" && x.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, row.State)
                .SetProperty(x => x.MessageId, row.MessageId).SetProperty(x => x.NextAttempt, row.NextAttempt), ct);
        return true;
    }

    internal static bool CanSend(DeliveryCaseAccess row, DateTime now) =>
        row.Available(now) && row.Incident.TenantId == row.TenantId && row.Incident.BranchId == row.BranchId &&
        row.Incident.DeliverymanId == row.DeliverymanId &&
        row.Incident.ReviewStatus == DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess &&
        row.Incident.ClassificationReason != DeliveryTrackingEvidencePolicy.RetractedStay;
}

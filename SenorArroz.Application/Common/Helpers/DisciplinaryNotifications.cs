using System.Net.Mail;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Application.Common.Helpers;

public static class DisciplinaryNotifications
{
    public const string MessageType="disciplinary_notice";
    public static string Key(Guid id)=>"discipline-"+id.ToString("N");

    public static async Task<string?> Address(IApplicationDbContext db,DisciplinaryCase row,CancellationToken ct)
    {
        var email=await db.Users.AsNoTracking().Where(u=>u.TenantId==row.TenantId && u.BranchId==row.BranchId &&
            u.Id==row.UserId && u.AccountType==EmployeeAccountType.Personal && u.Active && db.Tenants.Any(t=>t.Id==row.TenantId && t.IsActive && t.Status==TenantStatus.Active))
            .Select(u=>u.Email).SingleOrDefaultAsync(ct);
        email=email?.Trim();
        if(!MailAddress.TryCreate(email,out var address) || address.Address!=email || !address.Host.Contains('.'))return null;
        var normalized=email.ToLowerInvariant();
        return await db.Users.AsNoTracking().AnyAsync(u=>u.TenantId==row.TenantId && u.Active && u.Id!=row.UserId &&
            u.Email.Trim().ToLower()==normalized,ct) ? null : email;
    }

    public static IQueryable<EmailOutboxMessage> For(IApplicationDbContext db,DisciplinaryNotice entry)
    {
        var key=Key(entry.Id);
        return db.EmailOutboxMessages.AsNoTracking().Where(m=>m.TenantId==entry.TenantId && m.MessageType==MessageType &&
            m.RelatedEntityId==entry.UserId && m.DeduplicationKey==key);
    }

    public static bool Matches(string? recipients,string? email)=>email!=null && recipients!=null &&
        JsonSerializer.Deserialize<string[]>(recipients) is [var address] && string.Equals(address,email,StringComparison.OrdinalIgnoreCase);

    public static async Task<bool> CanDeliver(IApplicationDbContext db,EmailOutboxMessage message,DateTime now,CancellationToken ct)
    {
        if(message.DeduplicationKey is not { } key || !key.StartsWith("discipline-",StringComparison.Ordinal) ||
            !Guid.TryParseExact(key["discipline-".Length..],"N",out var id))return false;
        var row=await (from n in db.DisciplinaryNotices.AsNoTracking()
            join c in db.DisciplinaryCases.AsNoTracking() on n.CaseId equals c.Id
            where n.Id==id && n.TenantId==message.TenantId && c.TenantId==n.TenantId && c.UserId==n.UserId &&
                n.UserId==message.RelatedEntityId && n.RevokedAt==null && n.ExpiresAt>now && c.State!="amending"
            select c).SingleOrDefaultAsync(ct);
        return row!=null && Matches(message.ToEmailsJson,await Address(db,row,ct)) &&
            !await Retracted(db,row.Id,ct);
    }

    public static Task<bool> Retracted(IApplicationDbContext db,Guid id,CancellationToken ct)=>
        (from source in db.DisciplinarySources join incident in db.DeliveryTrackingIncidents on source.IncidentId equals incident.Id
         where source.CaseId==id && incident.ClassificationReason==DeliveryTrackingEvidencePolicy.RetractedStay
         select source.IncidentId).AnyAsync(ct);
}

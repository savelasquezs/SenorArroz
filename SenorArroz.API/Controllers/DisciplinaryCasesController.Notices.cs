using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SenorArroz.Application.Common.Helpers;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Domain.Entities;

namespace SenorArroz.API.Controllers;

public sealed partial class DisciplinaryCasesController
{
    public record SendRequest(long Version,Guid DocumentId,string Ending,bool Confirmed);
    private bool CanSend=>Signer && DisciplinaryDispatcher.Active(config,user.TenantId) && config.GetValue<bool>("Discipline:Dispatch")
        && config.GetValue<bool>($"{Policy}:Send") && !string.IsNullOrWhiteSpace(config[$"{Policy}:Template"]);

    private bool NotifyBoth=>Signer && DisciplinaryDispatcher.Active(config,user.TenantId) && config.GetValue<bool>("Discipline:Dispatch")
        && config.GetValue<bool>($"{Policy}:NotifyBoth") && !string.IsNullOrWhiteSpace(config[$"{Policy}:Template"]);

    private static string ContactKey(DisciplinaryCase row,string phone,string email)=>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{row.Id:N}|{row.Version}|{phone}|{email}")));

    private async Task<(string? Phone,string? Email)> Recipients(DisciplinaryCase row,string? phone,CancellationToken ct)
    {
        if(!NotifyBoth || phone==null || await WhatsAppBranchLineQuery.IsOperationalRecipientAsync(db,row.TenantId,phone,ct))
            return (null,null);
        return (phone,await DisciplinaryNotifications.Address(db,row,ct));
    }

    private async Task<DisciplinaryNotice?> QueueBoth(DisciplinaryCase row,Guid documentId,string contactKey,DateTime? deadline,CancellationToken ct)
    {
        var contact=await contacts.DisciplineContactAsync(row.TenantId,row.UserId,row.BranchId,ct);
        var (phone,email)=await Recipients(row,contact.Phone,ct);
        if(phone==null || email==null || ContactKey(row,phone,email)!=contactKey || await DisciplinaryNotifications.Retracted(db,row.Id,ct))
            return null;
        var expires=deadline>clock.UtcNow.AddDays(6)?deadline.Value.AddDays(1):clock.UtcNow.AddDays(7);
        var entry=AddAccess(row,documentId,phone,expires,"pending");
        db.EmailOutboxMessages.Add(new EmailOutboxMessage {
            TenantId=row.TenantId,MessageType=DisciplinaryNotifications.MessageType,RelatedEntityType="discipline",RelatedEntityId=row.UserId,
            DeduplicationKey=DisciplinaryNotifications.Key(entry.Id),ToEmailsJson=JsonSerializer.Serialize(new[]{email}),
            Subject="Tienes una comunicación privada de El Señor Arroz",
            Body=$"Hay una actualización para ti. Abre este enlace y solicita un código en tu correo registrado.\n\n{PortalOrigin}/mi-caso#d-{entry.Id:D}/correo\n\nNo compartas el enlace ni el código. Si tienes dificultades para ingresar, comunícate con tu sede.",
            NextAttemptAt=clock.UtcNow
        });
        return entry;
    }

    private string? PortalOrigin
    {
        get
        {
            var url=config[$"{Policy}:WebBaseUrl"] ?? config["Discipline:WebBaseUrl"] ?? "https://senorarroz.up.railway.app";
            return Uri.TryCreate(url,UriKind.Absolute,out var origin) &&
                (origin.Scheme==Uri.UriSchemeHttps || origin.IsLoopback && origin.Scheme==Uri.UriSchemeHttp)
                ? origin.GetLeftPart(UriPartial.Authority) : null;
        }
    }

    private bool CanCorrectTerm(DisciplinaryCase row,CaseContent data,IEnumerable<DisciplinaryNotice> notices)
    {
        if(row.State!="approved" || data.DefenseDays==ConfiguredDays || data.Publications.Count!=1 ||
            data.Publications[0] is not {Kind:"approve",DeliveredAt:null,Delivery:null} ||
            data.Deadline!=null || data.Responses.Count!=0)return false;
        var docId=data.Publications[0].Id;
        return notices.Where(n=>n.DocumentId==docId).All(n=>n.Status=="pdf" && n.SentAt==null &&
            n.AccessedAt==null && n.Sends==0 && n.MessageId==null);
    }

    [HttpGet("{id:guid}/notices")]
    public async Task<IActionResult> Notices(Guid id,[FromServices] DeliveryCaseMessenger sender,CancellationToken ct)
    {
        if(!Signer)return Forbid();
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        var document=data.Publications.LastOrDefault(p=>p.Kind is "approve" or "decide" or "resolve");
        var (phone,verified)=await sender.DisciplineContactAsync(row.TenantId,row.UserId,row.BranchId,ct);
        var entries=await db.DisciplinaryNotices.AsNoTracking().Where(x=>x.CaseId==id)
            .OrderByDescending(x=>x.CreatedAt).ToListAsync(ct);
        var recipients=await Recipients(row,phone,ct);
        var pair=recipients is (string mobile,string email) && PortalOrigin!=null
            ? new {key=ContactKey(row,mobile,email),ending=mobile[^4..],email=email[0]+"•••"+email[email.LastIndexOf('@')..]} : null;
        var keys=entries.Select(n=>DisciplinaryNotifications.Key(n.Id)).ToArray();
        var mail=keys.Length==0 ? new Dictionary<string,string>() : await db.EmailOutboxMessages.AsNoTracking()
            .Where(m=>m.TenantId==row.TenantId && m.MessageType==DisciplinaryNotifications.MessageType && keys.Contains(m.DeduplicationKey!))
            .ToDictionaryAsync(m=>m.DeduplicationKey!,m=>m.Status,ct);
        var notices=entries.Select(x=>new{x.Id,x.DocumentId,x.Status,x.ExpiresAt,x.CreatedAt,x.AccessedAt,x.RevokedAt,
            emailStatus=mail.GetValueOrDefault(DisciplinaryNotifications.Key(x.Id)),
            kind=data.Publications.FirstOrDefault(p=>p.Id==x.DocumentId)?.Kind ??
                (data.Publications.Any(p=>p.ClosureId==x.DocumentId || p.ClosedAt!=null && p.Delivery?.CopyId==x.DocumentId)?"close":"deliver")});
        var correctionDays=CanCorrectTerm(row,data,entries) ? ConfiguredDays : (int?)null;
        return Ok(new {enabled=CanSend && !NotifyBoth,notifyBoth=NotifyBoth,pair,documentId=document?.Id,ending=verified?phone?[^4..]:null,notices,correctionDays});
    }

    [HttpPost("{id:guid}/notices")]
    public async Task<IActionResult> Send(Guid id,SendRequest request,[FromServices] DeliveryCaseMessenger sender,CancellationToken ct)
    {
        if(!CanSend||NotifyBoth||!request.Confirmed)return Forbid();
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        var document=data.Publications.LastOrDefault(p=>p.Kind is "approve" or "decide" or "resolve");
        if(row.Version!=request.Version||document?.Id!=request.DocumentId||row.State is "closed" or "amending" or "draft"
            ||await DisciplinaryNotifications.Retracted(db,id,ct))return ConflictVersion();
        var previous=await db.DisciplinaryNotices.Where(x=>x.DocumentId==request.DocumentId)
            .OrderBy(x=>x.RevokedAt!=null).Select(x=>new{x.RevokedAt}).FirstOrDefaultAsync(ct);
        if(previous is {RevokedAt:null})return Conflict(new{message="Ya existe un aviso. Antes de renovar, revisa la entrega y retira el acceso anterior."});
        var (phone,verified)=await sender.DisciplineContactAsync(row.TenantId,row.UserId,row.BranchId,ct);
        if(!verified||phone==null||phone[^4..]!=request.Ending)return Conflict(new{message="El contacto cambió o requiere verificación."});
        foreach(var file in data.Files)await VerifiedBytes(file,ct);
        var deadline=row.State=="waiting"?data.Deadline:data.ReviewUntil;
        var expires=deadline>clock.UtcNow.AddDays(6)?deadline.Value.AddDays(1):clock.UtcNow.AddDays(7);
        AddAccess(row,document.Id,phone,expires,"pending",previous==null ? document.EvidenceNoticeId : null);
        return await Commit(row,data,"notice",ct);
    }

    private DisciplinaryNotice AddAccess(DisciplinaryCase row,Guid documentId,string phone,DateTime expires,string status,Guid? id=null)
    {
        var access=new DisciplinaryNotice{
            Id=id??Guid.NewGuid(),Status=status,CaseId=row.Id,DocumentId=documentId,UserId=row.UserId,TenantId=row.TenantId,
            PhoneTag=DeliveryCaseMessenger.PhoneTag(phone)!,CreatedAt=clock.UtcNow,NextAttempt=clock.UtcNow,ExpiresAt=expires};
        db.DisciplinaryNotices.Add(access);
        return access;
    }

    public record RevokeRequest(long Version,string Reason);
    [HttpPost("{id:guid}/notices/{noticeId:guid}/revoke")]
    public async Task<IActionResult> Revoke(Guid id,Guid noticeId,RevokeRequest request,CancellationToken ct)
    {
        if(!Signer)return Forbid();
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var entry=await db.DisciplinaryNotices.SingleOrDefaultAsync(x=>x.Id==noticeId && x.CaseId==id && x.RevokedAt==null,ct);
        if(entry==null || row.Version!=request.Version || entry.Status=="sending")return ConflictVersion();
        if(string.IsNullOrWhiteSpace(request.Reason)||request.Reason.Length>500)return BadRequest();
        entry.RevokedAt=clock.UtcNow;entry.Revision=Guid.NewGuid();entry.Challenge=null;
        return await Commit(row,Read(row),"revoke",ct,request.Reason.Trim());
    }
}

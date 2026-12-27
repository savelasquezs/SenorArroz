using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Domain.Entities;

namespace SenorArroz.API.Controllers;

public sealed partial class DisciplinaryCasesController
{
    public record SendRequest(long Version,Guid DocumentId,string Ending,bool Confirmed);
    private bool CanSend=>Signer && DisciplinaryDispatcher.Active(config,user.TenantId) && config.GetValue<bool>("Discipline:Dispatch")
        && config.GetValue<bool>($"{Policy}:Send") && !string.IsNullOrWhiteSpace(config[$"{Policy}:Template"]);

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
        var notices=entries.Select(x=>new{x.Id,x.DocumentId,x.Status,x.ExpiresAt,x.CreatedAt,x.AccessedAt,x.RevokedAt});
        var correctionDays=CanCorrectTerm(row,data,entries) ? ConfiguredDays : (int?)null;
        return Ok(new {enabled=CanSend,documentId=document?.Id,ending=verified?phone?[^4..]:null,notices,correctionDays});
    }

    [HttpPost("{id:guid}/notices")]
    public async Task<IActionResult> Send(Guid id,SendRequest request,[FromServices] DeliveryCaseMessenger sender,CancellationToken ct)
    {
        if(!CanSend||!request.Confirmed)return Forbid();
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        var document=data.Publications.LastOrDefault(p=>p.Kind is "approve" or "decide" or "resolve");
        if(row.Version!=request.Version||document?.Id!=request.DocumentId||row.State is "closed" or "amending" or "draft"
            ||await DisciplinaryDispatcher.Retracted(db,id,ct))return ConflictVersion();
        var previous=await db.DisciplinaryNotices.Where(x=>x.DocumentId==request.DocumentId)
            .OrderBy(x=>x.RevokedAt!=null).Select(x=>new{x.RevokedAt}).FirstOrDefaultAsync(ct);
        if(previous is {RevokedAt:null})return Conflict(new{message="Ya existe un aviso. Antes de renovar, revisa la entrega y retira el acceso anterior."});
        var (phone,verified)=await sender.DisciplineContactAsync(row.TenantId,row.UserId,row.BranchId,ct);
        if(!verified||phone==null||phone[^4..]!=request.Ending)return Conflict(new{message="El contacto cambió o requiere verificación."});
        foreach(var file in data.Files)await VerifiedBytes(file,ct);
        var deadline=row.State=="waiting"?data.Deadline:data.ReviewUntil;
        var expires=deadline>clock.UtcNow.AddDays(6)?deadline.Value.AddDays(1):clock.UtcNow.AddDays(7);
        AddAccess(row,document,phone,expires,"pending",previous==null ? document.EvidenceNoticeId : null);
        return await Commit(row,data,"notice",ct);
    }

    private DisciplinaryNotice AddAccess(DisciplinaryCase row,CasePublication document,string phone,DateTime expires,string status,Guid? id=null)
    {
        var access=new DisciplinaryNotice{
            Id=id??Guid.NewGuid(),Status=status,CaseId=row.Id,DocumentId=document.Id,UserId=row.UserId,TenantId=row.TenantId,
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

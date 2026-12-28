using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Helpers;

namespace SenorArroz.API.Controllers;

public sealed partial class DisciplinaryCasesController
{
    [HttpGet("{id:guid}/documents/{documentId:guid}")]
    public async Task<IActionResult> Document(Guid id,Guid documentId,CancellationToken ct,[FromQuery] bool original=false)
    {
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        var publication=data.Publications.Concat(data.ReplacedOpenings).SingleOrDefault(p=>p.Id==documentId);
        if(publication==null)return NotFound();
        return await StoredDocument(id,original?publication.Id:publication.PrintId(),ct);
    }

    private async Task<IActionResult> StoredDocument(Guid id,Guid documentId,CancellationToken ct)
    {
        var pdf=await db.DisciplinaryDocuments.AsNoTracking().Where(x=>x.CaseId==id&&x.Id==documentId)
            .Select(x=>x.Pdf).SingleOrDefaultAsync(ct);
        return pdf==null?NotFound():File(pdf,"application/pdf","actuacion.pdf");
    }

    private async Task<bool> CanOpen(DisciplinaryNotice notice,CancellationToken ct)=>
        notice.Available(clock.UtcNow) || notice.Available(clock.UtcNow,true) && await DisciplinaryNotifications.For(db,notice).AnyAsync(ct);

    [HttpPost("{id:guid}/actions")]
    public async Task<IActionResult> Advance(Guid id,CaseStep input,CancellationToken ct)
    {
        if(!Signer)return Forbid();
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        if(row.Version!=input.Version)return ConflictVersion();
        var data=Read(row);
        var signature=config[$"{Policy}:Signatures:{user.Id}"];
        if(string.IsNullOrWhiteSpace(signature))return BadRequest(new{message="Configura la persona autorizada para decidir."});
        var digital=input.Action=="deliverDigital";
        var current=data.Publications.LastOrDefault(p=>p.Kind is "warn" or "approve" or "decide" or "resolve");
        if(digital && current==null)return ConflictVersion();
        DisciplinaryNotice? notice=null;
        if(input.Action=="correctTerm")
        {
            if(current==null)return ConflictVersion();
            var entries=await db.DisciplinaryNotices.Where(n=>n.DocumentId==current.Id).ToListAsync(ct);
            if(!CanCorrectTerm(row,data,entries))
                return Conflict(new{message="No se puede corregir el plazo. Verifica la versión, los avisos y la entrega."});
            notice=entries.SingleOrDefault(n=>n.RevokedAt==null);
        }
        if(current!=null && input.Action is "deliverDigital" or "deliver" or "amend" or "close" or "decide" or "resolve" or "deadline")
        {
            notice=await db.DisciplinaryNotices.SingleOrDefaultAsync(n=>n.DocumentId==current.Id && n.RevokedAt==null,ct);
            if(input.Action!="deadline" && notice?.Status is "pending" or "sending")
                return Conflict(new{message="Hay un aviso en curso. Actualiza su estado antes de continuar."});
            if(input.Action=="deliverDigital")
            {
                if(notice?.AccessedAt is not DateTime read || input.At==null || input.At<read.AddSeconds(-59) || !await CanOpen(notice,ct) || string.IsNullOrWhiteSpace(input.Text))
                    return Conflict(new{message="Verifica la consulta autenticada y registra la constancia de recepción."});
                input=input with {Action="deliver", At=input.At<read?read:input.At,Text="Portal privado. "+input.Text};
            }
        }
        if(input.Action is "warn" or "approve" or "deliver" or "decide")
        {
            var sources=data.Facts.Where(x=>x.IncidentId.HasValue).Select(x=>x.IncidentId!.Value).ToArray();
            if(sources.Length>0)
            {
                var valid=await DisciplinaryEvidence.AvailableSources(db,row,sources).ToListAsync(ct);
                if(valid.Count!=sources.Length)return Conflict(new{message="Hay una prueba GPS incompleta, retirada o no disponible. Revisa el caso."});
                if(input.Action is ("warn" or "approve") && input.Confirmed && row.State=="draft")
                {
                    var changed=false;
                    foreach(var stay in valid.Where(x=>x.IncidentType==DeliveryTrackingIncidentType.Stay))
                    {
                        var index=data.Facts.FindIndex(x=>x.IncidentId==stay.Id);
                        var updated=await DeliveryStayContext.LoadAsync(db,stay,ct);
                        var previous=data.Facts[index].StayContext;
                        if(previous!=null && previous with {Orders=updated.Orders}==updated && previous.Orders.SequenceEqual(updated.Orders))continue;
                        data.Facts[index]=data.Facts[index] with {StayContext=updated};
                        changed=true;
                    }
                    if(changed)
                    {
                        var saved=await Commit(row,data,"edited",ct,"Se actualizaron los pedidos y horarios de la permanencia.");
                        if(saved is not OkObjectResult)return saved;
                        return Conflict(new{message="Cambiaron los pedidos o los horarios. Vuelve a abrir el borrador y revisa los datos actualizados antes de aprobar."});
                    }
                }
            }
            if(input.Action!="decide")
                foreach(var file in data.Files)await storage.VerifyAvailable(file,ct);
        }
        var publication=CaseProcedure.Apply(row,data,input,clock.UtcNow,signature,
            DateOnly.TryParseExact(config[$"{Policy}:EffectiveFrom"],"yyyy-MM-dd",out var effective)?effective:null,digital:digital,configuredDays:ConfiguredDays);
        if(notice!=null && input.Action=="correctTerm")
        {
            notice.RevokedAt=clock.UtcNow;
            notice.Challenge=null;
            notice.Revision=Guid.NewGuid();
        }
        if(notice!=null && input.Action is "deliver" or "deadline")
        {
            var until=row.State=="waiting"?data.Deadline:data.ReviewUntil;
            if(until.HasValue && notice.ExpiresAt<until.Value.AddDays(1) && await CanOpen(notice,ct))
            {
                notice.ExpiresAt=until.Value.AddDays(1);
                notice.Revision=Guid.NewGuid();
            }
        }
        var accessUntil=row.State=="approved" && publication?.VacationUntil is {} end
            ? CaseProcedure.DefenseDeadline(clock.UtcNow,data.DefenseDays,end)
            : row.State=="waiting"?data.Deadline:data.ReviewUntil;
        DisciplinaryNotice? queued=null;
        if(input.NotifyContact!=null)
        {
            if(!NotifyBoth || !input.Confirmed || PortalOrigin==null || publication==null ||
                !(input.Action is "warn" or "approve" or "deadline" or "decide" or "resolve" or "close" ||
                    input.Action=="deliver" && (input.Until!=null || row.State=="closed")))return BadRequest();
            queued=await QueueBoth(row,publication.PrintId(),input.NotifyContact,accessUntil,ct);
            if(queued==null)return Conflict(new{message="Revisa los datos de contacto y las pruebas. No se guardó la actuación ni se enviaron avisos."});
        }
        if(publication!=null)
        {
            string? evidenceUrl=null;
            if(publication.Kind is ("warn" or "approve") && data.Files.Count>0 && PortalOrigin is {} portal)
            {
                var access=queued ?? notice;
                if(access!=null && (queued!=null || await CanOpen(access,ct)))evidenceUrl=$"{portal}/mi-caso#d-{access.Id:D}";
            }
            if(publication.Kind is ("warn" or "approve") && data.Facts.Any(f=>f.StayContext!=null))
            {
                if(DisciplinaryDispatcher.Active(config,row.TenantId) && PortalOrigin is {} origin)
                {
                    if(input.Action is ("warn" or "approve") && queued==null)
                    {
                        if(CanSend && !NotifyBoth)
                        {
                            publication=publication with {EvidenceNoticeId=Guid.NewGuid()};
                            data.Publications[^1]=publication;
                        }
                        else
                        {
                            var contact=await contacts.DisciplineContactAsync(row.TenantId,row.UserId,row.BranchId,ct);
                            if(contact.Phone!=null)notice=AddAccess(row,publication.Id,contact.Phone,AccessExpiry(accessUntil),"pdf");
                        }
                    }
                    var noticeId=input.Action is ("warn" or "approve") ? queued?.Id ?? notice?.Id ?? publication.EvidenceNoticeId :
                        notice!=null && await CanOpen(notice,ct) ? notice.Id : queued?.Id;
                    if(noticeId.HasValue)evidenceUrl=$"{origin}/mi-caso#d-{noticeId:D}";
                }
            }
            db.DisciplinaryDocuments.Add(new DisciplinaryDocument{Id=publication.PrintId(),TenantId=row.TenantId,CaseId=id,
                Pdf=DisciplinaryPdf.Render(row,data,publication,evidenceUrl)});
        }
        var savedAction=await Commit(row,data,input.Action,ct,publication==null || input.Action is "deliver" or "close"?input.Text:null);
        if(queued!=null && savedAction is OkObjectResult)mailSignal?.Pulse();
        return savedAction;
    }

    [HttpPost("{id:guid}/responses/files"),RequestSizeLimit(6*1024*1024)]
    public async Task<IActionResult> Evidence(Guid id,[FromForm]long version,IFormFile file,CancellationToken ct)
    {
        if(!Signer)return Forbid();
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        if(row.Version!=version || row.State is not ("waiting" or "review" or "appealed") || data.Responses.Count>=20)
            return ConflictVersion();
        var item=await StoreFile(id,Guid.Empty,file,user.Id,ct);
        data.Responses.Add(item);
        var result=await Commit(row,data,"responseFile",ct,item.Name);
        if(result is ConflictObjectResult)await storage.DeleteAsync(item.Key,CancellationToken.None);
        return result;
    }
}

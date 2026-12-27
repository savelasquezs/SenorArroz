using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Helpers;

namespace SenorArroz.API.Controllers;

public sealed partial class DisciplinaryCasesController
{
    [HttpGet("{id:guid}/documents/{documentId:guid}")]
    public async Task<IActionResult> Document(Guid id,Guid documentId,CancellationToken ct)
    {
        if(await Find(id,ct)==null)return NotFound();
        var pdf=await db.DisciplinaryDocuments.AsNoTracking().Where(x=>x.CaseId==id&&x.Id==documentId)
            .Select(x=>x.Pdf).SingleOrDefaultAsync(ct);
        return pdf==null?NotFound():File(pdf,"application/pdf","actuacion.pdf");
    }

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
        if(input.Action is "approve" or "deliver" or "decide")
        {
            var sources=data.Facts.Where(x=>x.IncidentId.HasValue).Select(x=>x.IncidentId!.Value).ToArray();
            if(sources.Length>0)
            {
                var valid=await db.DeliveryTrackingIncidents.AsNoTracking().CountAsync(x=>sources.Contains(x.Id)
                    && x.BranchId==row.BranchId && x.DeliverymanId==row.UserId && x.EvidenceComplete &&
                    x.ClassificationReason!=DeliveryTrackingEvidencePolicy.RetractedStay,ct);
                if(valid!=sources.Length)return Conflict(new{message="Hay una prueba GPS incompleta, retirada o no disponible. Revisa el caso."});
            }
            if(input.Action!="decide")
                foreach(var file in data.Files)await VerifiedBytes(file,ct);
        }
        var publication=CaseProcedure.Apply(row,data,input,clock.UtcNow,signature,
            DateOnly.TryParseExact(config[$"{Policy}:EffectiveFrom"],"yyyy-MM-dd",out var effective)?effective:null);
        if(publication!=null)
            db.DisciplinaryDocuments.Add(new DisciplinaryDocument{Id=publication.Id,TenantId=row.TenantId,CaseId=id,
                Pdf=DisciplinaryPdf.Render(row,data,publication)});
        return await Commit(row,data,input.Action,ct,publication==null?input.Text:null);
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

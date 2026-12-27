using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.EmployeeLeaves;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Storage;

namespace SenorArroz.API.Services;

internal static class DisciplinaryEvidence
{
    public static async Task<byte[]> VerifiedBytes(this DisciplinaryStorage storage,CaseAttachment item,CancellationToken ct)
    {
        var bytes=await storage.DownloadAsync(item.Key,item.Size,ct);
        if(Convert.ToHexString(SHA256.HashData(bytes))!=item.Digest)throw new BusinessException("No se pudo verificar el soporte.");
        return bytes;
    }

    public static IQueryable<DeliveryTrackingIncident> AvailableSources(IApplicationDbContext db,DisciplinaryCase row,long[] sources) =>
        db.DeliveryTrackingIncidents.AsNoTracking().Where(x=>sources.Contains(x.Id)
            && x.BranchId==row.BranchId && x.DeliverymanId==row.UserId && x.EvidenceComplete &&
            x.ClassificationReason!=DeliveryTrackingEvidencePolicy.RetractedStay);

    public static async Task<CaseAttachment> Store(DisciplinaryStorage storage,Guid id,Guid factId,IFormFile file,int author,DateTime now,CancellationToken ct)
    {
        if(file.Length is <=0 or > EmployeeLeaveFiles.MaxBytes)throw new BusinessException("Usa PDF, JPEG o PNG de hasta 5 MiB.");
        using var stream=new MemoryStream();
        await file.CopyToAsync(stream,ct);
        var bytes=stream.ToArray();
        var (name,mime)=EmployeeLeaveFiles.Validate(file.FileName,file.ContentType,bytes);
        var key=Guid.NewGuid();
        var path=await storage.UploadAsync(id,key,bytes,mime,ct);
        return new(key,factId,name,mime,path,bytes.Length,Convert.ToHexString(SHA256.HashData(bytes)),author,now);
    }
}

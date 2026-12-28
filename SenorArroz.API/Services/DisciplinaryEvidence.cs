using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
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
    public static async Task VerifyAvailable(this DisciplinaryStorage storage,CaseAttachment item,CancellationToken ct)
    {
        if(item.Generation is long generation)
            await storage.VerifyVideo(item.Key,item.Size,item.Mime,generation,ct);
        else await storage.VerifiedBytes(item,ct);
    }

    public static async Task<FileResult> DownloadEvidence(this DisciplinaryStorage storage,CaseAttachment item,CancellationToken ct)
    {
        if(item.Generation is not long generation)
            return new FileContentResult(await storage.VerifiedBytes(item,ct),item.Mime){FileDownloadName=item.Name};
        var stream=new FileStream(Path.Combine(Path.GetTempPath(),Path.GetRandomFileName()),FileMode.CreateNew,
            FileAccess.ReadWrite,FileShare.None,81920,FileOptions.DeleteOnClose|FileOptions.Asynchronous|FileOptions.SequentialScan);
        try
        {
            await storage.DownloadVideo(item.Key,item.Size,item.Mime,generation,stream,ct);
            stream.Position=0;
            if(Convert.ToHexString(await SHA256.HashDataAsync(stream,ct))!=item.Digest)
                throw new BusinessException("No se pudo verificar la integridad del video.");
            stream.Position=0;
            return new FileStreamResult(stream,item.Mime){FileDownloadName=item.Name};
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    private static async Task<byte[]> VerifiedBytes(this DisciplinaryStorage storage,CaseAttachment item,CancellationToken ct)
    {
        var bytes=await storage.DownloadAsync(item.Key,item.Size,ct);
        if(Convert.ToHexString(SHA256.HashData(bytes))!=item.Digest)throw new BusinessException("No se pudo verificar el soporte.");
        return bytes;
    }

    public static IQueryable<DeliveryTrackingIncident> AvailableSources(IApplicationDbContext db,DisciplinaryCase row,long[] sources) =>
        db.DeliveryTrackingIncidents.AsNoTracking().Where(x=>sources.Contains(x.Id)
            && x.BranchId==row.BranchId && x.DeliverymanId==row.UserId && x.EvidenceComplete &&
            x.ClassificationReason!=DeliveryTrackingEvidencePolicy.RetractedStay);

    private static bool HasVideoTrack(Stream stream,bool mov)
    {
        var boxes=0;
        bool media=false,video=false,brand=false;
        bool ReadBoxes(long end,int depth)
        {
            Span<byte> header=stackalloc byte[16];
            while(stream.Position<end)
            {
                var start=stream.Position;
                if(end-start<8 || ++boxes>10000)return false;
                stream.ReadExactly(header[..8]);
                long size=BinaryPrimitives.ReadUInt32BigEndian(header);
                var type=header[4..8];
                if(size==1)
                {
                    if(end-start<16)return false;
                    stream.ReadExactly(header[8..]);
                    size=BinaryPrimitives.ReadInt64BigEndian(header[8..]);
                }
                else if(size==0)size=end-start;
                if(size<stream.Position-start || size>end-start)return false;
                var next=start+size;
                if(depth==0 && start==0)
                {
                    if(!type.SequenceEqual("ftyp"u8) || next-stream.Position<8)return false;
                    stream.ReadExactly(header[8..12]);
                    var major=System.Text.Encoding.ASCII.GetString(header[8..12]);
                    brand=mov ? major=="qt  " : major is "isom" or "mp41" or "mp42" or "avc1" or "M4V " or "dash" || major.StartsWith("iso");
                }
                else if(depth==0 && type.SequenceEqual("mdat"u8) && next>stream.Position)media=true;
                else if(depth==0 && type.SequenceEqual("moov"u8) || depth==1 && type.SequenceEqual("trak"u8) ||
                        depth==2 && type.SequenceEqual("mdia"u8))
                {
                    if(!ReadBoxes(next,depth+1))return false;
                }
                else if(depth==3 && type.SequenceEqual("hdlr"u8) && next-stream.Position>=12)
                {
                    stream.Position+=8;
                    stream.ReadExactly(header[..4]);
                    video|=header[..4].SequenceEqual("vide"u8);
                }
                stream.Position=next;
            }
            return true;
        }
        return ReadBoxes(stream.Length,0) && brand && media && video;
    }

    public static async Task<CaseAttachment> Store(DisciplinaryStorage storage,Guid id,Guid factId,IFormFile file,int author,DateTime now,CancellationToken ct)
    {
        var filename=Path.GetFileName(file.FileName.Replace('\\','/')).Trim();
        var extension=Path.GetExtension(filename).ToLowerInvariant();
        if(factId!=Guid.Empty && extension is ".mp4" or ".mov")
        {
            var type=extension==".mp4"?"video/mp4":"video/quicktime";
            if(file.Length is <=0 or > DisciplinaryStorage.MaxVideoBytes || filename.Length>150 || filename.Any(char.IsControl)
                || file.ContentType.ToLowerInvariant() is not ("" or "application/octet-stream") && !type.Equals(file.ContentType,StringComparison.OrdinalIgnoreCase))
                throw new BusinessException("Usa un MP4 o MOV válido de hasta 100 MiB.");
            await using var source=file.OpenReadStream();
            if(!HasVideoTrack(source,extension==".mov"))throw new BusinessException("El archivo no contiene un video MP4 o MOV válido.");
            source.Position=0;
            var digest=Convert.ToHexString(await SHA256.HashDataAsync(source,ct));
            source.Position=0;
            var upload=Guid.NewGuid();
            var saved=await storage.UploadVideo(id,upload,source,type,ct);
            return new(upload,factId,filename,type,saved.Key,(int)file.Length,digest,author,now,saved.Generation);
        }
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

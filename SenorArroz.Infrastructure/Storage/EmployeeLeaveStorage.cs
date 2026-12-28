using Google;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Configuration;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.EmployeeLeaves;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Infrastructure.Storage;

/// <summary>Almacenamiento privado: no emite URLs ni tokens de descarga Firebase.</summary>
public sealed class EmployeeLeaveStorage(IConfiguration configuration, ICurrentTenant tenant)
    : PrivateEvidenceStorage(configuration, tenant, "employee-leaves"), IEmployeeLeaveStorage { }

public sealed class DisciplinaryStorage(IConfiguration configuration, ICurrentTenant tenant, StorageClient? storageClient = null)
    : PrivateEvidenceStorage(configuration, tenant, "disciplinary-cases", storageClient)
{
    public const int MaxVideoBytes = 100 * 1024 * 1024;

    public async Task<(string Key, long Generation)> UploadVideo(Guid caseId, Guid id, Stream stream, string mime, CancellationToken ct)
    {
        if (stream.Length is <= 0 or > MaxVideoBytes || mime is not ("video/mp4" or "video/quicktime"))
            throw new BusinessException("Usa un video MP4 o MOV de hasta 100 MiB.");
        await EnsurePrivateAsync(ct);
        var key = $"{Prefix}{caseId:D}/{id:D}/{Guid.NewGuid():N}";
        var saved = await Client.UploadObjectAsync(Bucket, key, mime, stream, new UploadObjectOptions { IfGenerationMatch = 0 }, ct);
        if (saved.Generation == null || saved.Size != (ulong)stream.Length)
            throw new BusinessException("No se pudo confirmar la carga del video.");
        return (key, saved.Generation.Value);
    }

    public async Task VerifyVideo(string key, int size, string mime, long generation, CancellationToken ct)
    {
        ValidateKey(key);
        if (size is <= 0 or > MaxVideoBytes || generation <= 0) throw new BusinessException("Video no válido.");
        await EnsurePrivateAsync(ct);
        var info = await Client.GetObjectAsync(Bucket, key, cancellationToken: ct);
        if (info.Generation != generation || info.Size != (ulong)size || info.ContentType != mime ||
            info.Metadata?.ContainsKey("firebaseStorageDownloadTokens") == true)
            throw new BusinessException("El video no coincide con el soporte privado registrado.");
    }

    public async Task DownloadVideo(string key, int size, string mime, long generation, Stream destination, CancellationToken ct)
    {
        await VerifyVideo(key, size, mime, generation, ct);
        await Client.DownloadObjectAsync(Bucket, key, destination, new DownloadObjectOptions { IfGenerationMatch = generation }, ct);
        if (destination.Length != size) throw new BusinessException("Video incompleto.");
    }
}

public abstract class PrivateEvidenceStorage(IConfiguration configuration, ICurrentTenant tenant, string folder, StorageClient? storageClient = null)
{
    private StorageClient? client = storageClient;
    protected StorageClient Client => client ??= StorageClient.Create();
    protected string Bucket => configuration["EmployeeLeaves:PrivateBucket"]?.Trim()
        is { Length: > 0 } name ? name : throw new BusinessException("Los soportes privados aún no están configurados.");
    protected string Prefix => tenant.HasTenant ? $"tenants/{tenant.TenantId}/{folder}/"
        : throw new UnauthorizedAccessException();

    protected async Task EnsurePrivateAsync(CancellationToken ct)
    {
        var bucket = await Client.GetBucketAsync(Bucket, cancellationToken: ct);
        if (bucket.IamConfiguration?.PublicAccessPrevention != "enforced")
            throw new BusinessException("El almacenamiento de soportes debe tener prevención de acceso público obligatoria.");
    }

    public async Task<string> UploadAsync(Guid publicId, Guid uploadKey, byte[] content, string contentType, CancellationToken ct)
    {
        if (content.Length == 0 || content.Length > EmployeeLeaveFiles.MaxBytes)
            throw new BusinessException("El archivo supera el límite permitido.");
        await EnsurePrivateAsync(ct);
        // Clave física nueva por intento: limpiar un fallo nunca elimina el archivo de otro intento confirmado.
        var key = $"{Prefix}{publicId:D}/{uploadKey:D}/{Guid.NewGuid():N}";
        using var stream = new MemoryStream(content, writable: false);
        await Client.UploadObjectAsync(Bucket, key, contentType, stream,
            new UploadObjectOptions { IfGenerationMatch = 0 }, ct);
        return key;
    }

    public async Task<byte[]> DownloadAsync(string storageKey, int expectedSize, CancellationToken ct)
    {
        ValidateKey(storageKey);
        await EnsurePrivateAsync(ct);
        if (expectedSize <= 0 || expectedSize > EmployeeLeaveFiles.MaxBytes)
            throw new BusinessException("Tamaño de soporte no válido.");
        var metadata = await Client.GetObjectAsync(Bucket, storageKey, cancellationToken: ct);
        if (metadata.Size != (ulong)expectedSize || metadata.Metadata?.ContainsKey("firebaseStorageDownloadTokens") == true)
            throw new BusinessException("El soporte no coincide con el archivo privado registrado.");
        using var stream = new MemoryStream(expectedSize);
        await Client.DownloadObjectAsync(Bucket, storageKey, stream,
            new DownloadObjectOptions { IfGenerationMatch = metadata.Generation }, ct);
        if (stream.Length != expectedSize) throw new BusinessException("El archivo recibido está incompleto.");
        return stream.ToArray();
    }

    public async Task DeleteAsync(string storageKey, CancellationToken ct)
    {
        ValidateKey(storageKey);
        try { await Client.DeleteObjectAsync(Bucket, storageKey, cancellationToken: ct); }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound) { }
    }

    protected void ValidateKey(string key)
    {
        if (!key.StartsWith(Prefix, StringComparison.Ordinal) || key.Contains("..", StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
    }
}

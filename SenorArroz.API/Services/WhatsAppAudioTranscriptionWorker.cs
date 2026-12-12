using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.API.Services;

public sealed class WhatsAppAudioTranscriptionWorker(IServiceScopeFactory scopes, IAiApiKeyProvider keys,
    IClock clock, ILogger<WhatsAppAudioTranscriptionWorker> logger) : BackgroundService
{
    internal const string Pending = "pending";
    internal const string Processing = "processing";
    internal const string Completed = "completed";
    internal const string Failed = "failed";
    private const int MaxAttempts = 3;

    internal static bool CanTranscribe(WhatsAppMessage message) =>
        message.Type == WhatsAppMessageType.Audio && message.Direction == WhatsAppMessageDirection.Inbound
        && !message.IsHistorical && message.HiddenAt is null && !string.IsNullOrWhiteSpace(message.MediaUrl)
        && message.MediaFileSize is not > OpenAiProvider.MaxTranscriptionBytes;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (keys.GetApiKey("openai") is { } key && await ProcessOneAsync(key, stoppingToken)) continue;
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("WhatsApp audio queue cycle failed. Category={Category}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    internal async Task<bool> ProcessOneAsync(string apiKey, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IApplicationDbContext>();
        var execution = services.GetRequiredService<ITenantExecutionContext>();
        var now = clock.UtcNow;
        IQueryable<WhatsAppMessage> Due() => db.WhatsAppMessages.Where(message =>
            (message.AudioTranscriptionStatus == Pending || message.AudioTranscriptionStatus == Processing)
            && message.AudioTranscriptionNextAt != null && message.AudioTranscriptionNextAt <= now
            && message.HiddenAt == null);
        AudioWork? work;
        using (execution.BeginSystemScope())
            work = await Due().AsNoTracking().OrderBy(message => message.AudioTranscriptionNextAt).ThenBy(message => message.Id)
                .Select(message => new AudioWork(message.Id, message.TenantId, message.MediaUrl, message.MediaFileName,
                    message.MediaMimeType, message.AudioTranscriptionAttempts)).FirstOrDefaultAsync(ct);
        if (work is null) return false;

        using var tenant = execution.BeginTenantScope(work.TenantId);
        var claim = Due().Where(message => message.Id == work.Id && message.AudioTranscriptionAttempts == work.Attempts);
        var notify = services.GetRequiredService<WhatsAppWebhookProcessor>();
        if (work.Attempts >= MaxAttempts)
        {
            if (await claim.ExecuteUpdateAsync(setters => setters.SetProperty(message => message.AudioTranscriptionStatus, Failed)
                .SetProperty(message => message.AudioTranscriptionNextAt, (DateTime?)null), ct) == 1)
                await notify.NotifyWhatsAppMessageCreatedAsync(work.Id, ct, isUpdate: true);
            return true;
        }

        var lease = now.AddMinutes(3);
        if (await claim.ExecuteUpdateAsync(setters => setters.SetProperty(message => message.AudioTranscriptionStatus, Processing)
            .SetProperty(message => message.AudioTranscriptionNextAt, lease)
            .SetProperty(message => message.AudioTranscriptionAttempts, message => message.AudioTranscriptionAttempts + 1), ct) != 1)
            return true;

        var attempt = work.Attempts + 1;
        string? transcript = null;
        var retry = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(70));
        try
        {
            if (work.MediaUrl is not null)
            {
                var audio = await services.GetRequiredService<IFirebaseGcsStorage>()
                    .DownloadObjectFromUrlAsync(work.MediaUrl, OpenAiProvider.MaxTranscriptionBytes, timeout.Token);
                if (audio is { Length: > 0 })
                    transcript = await services.GetRequiredService<OpenAiProvider>()
                        .TranscribeAudioAsync(audio, work.FileName, work.MimeType, apiKey, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            retry = attempt < MaxAttempts && IsRetryable(ex);
            logger.LogWarning("WhatsApp audio transcription failed. MessageId={MessageId} Attempt={Attempt} Category={Category}",
                work.Id, attempt, ex is HttpRequestException { StatusCode: { } code } ? code.ToString() : ex.GetType().Name);
        }

        var status = !string.IsNullOrWhiteSpace(transcript) ? Completed : retry ? Pending : Failed;
        DateTime? retryAt = retry ? clock.UtcNow.AddSeconds(attempt == 1 ? 5 : 20) : null;
        var updated = await db.WhatsAppMessages.Where(message => message.Id == work.Id && message.HiddenAt == null
            && message.AudioTranscriptionStatus == Processing && message.AudioTranscriptionAttempts == attempt
            && message.AudioTranscriptionNextAt == lease)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.AudioTranscriptionStatus, status)
                .SetProperty(message => message.AudioTranscription, transcript)
                .SetProperty(message => message.AudioTranscriptionNextAt, retryAt), ct);
        if (updated == 1 && !retry)
            await notify.NotifyWhatsAppMessageCreatedAsync(work.Id, ct, isUpdate: true);
        return true;
    }

    private static bool IsRetryable(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => code == HttpStatusCode.TooManyRequests || (int)code >= 500,
        HttpRequestException or IOException or OperationCanceledException or JsonException => true,
        _ => false
    };

    private sealed record AudioWork(int Id, int TenantId, string? MediaUrl, string? FileName, string? MimeType, int Attempts);
}

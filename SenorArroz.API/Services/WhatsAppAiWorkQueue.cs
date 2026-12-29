using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.API.Services;

public record WhatsAppAiWorkItem(int ConversationId, int MessageId);

public class WhatsAppAiWorkQueue(ILogger<WhatsAppAiWorkQueue>? logger = null) : IWhatsAppAiWorkQueue
{
    private const int Capacity = 500;
    private static readonly Meter Meter = new("SenorArroz.WhatsApp.AiWork");
    private static readonly Counter<long> Saturated = Meter.CreateCounter<long>("whatsapp.ai.queue.saturated");
    private readonly ConcurrentDictionary<WhatsAppAiWorkItem, byte> _scheduled = new();
    private readonly Channel<WhatsAppAiWorkItem> _channel = Channel.CreateBounded<WhatsAppAiWorkItem>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });

    public bool TryEnqueue(int conversationId, int messageId)
    {
        var item = new WhatsAppAiWorkItem(conversationId, messageId);
        if (!_scheduled.TryAdd(item, 0))
        {
            return false;
        }

        if (_channel.Writer.TryWrite(item))
        {
            return true;
        }

        // A full queue must not leave a phantom reservation that prevents a later retry.
        _scheduled.TryRemove(item, out _);
        Saturated.Add(1);
        logger?.LogWarning("WhatsApp AI queue full. ConversationId={ConversationId} MessageId={MessageId}", conversationId, messageId);
        return false;
    }

    public IAsyncEnumerable<WhatsAppAiWorkItem> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    public void MarkCompleted(WhatsAppAiWorkItem item) => _scheduled.TryRemove(item, out _);
}

public class WhatsAppAiBackgroundService(
    WhatsAppAiWorkQueue queue,
    IServiceScopeFactory scopes,
    ILogger<WhatsAppAiBackgroundService> logger,
    IOptions<WhatsAppAiOrchestratorOptions>? options = null,
    IOptions<WhatsAppProcessingOptions>? processing = null) : BackgroundService
{
    private readonly int _maxAttempts = options?.Value.MaxPersistentAttempts ?? new WhatsAppAiOrchestratorOptions().MaxPersistentAttempts;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        Enumerable.Range(0, processing?.Value.External == true ? processing.Value.AiConcurrency : 1)
            .Select(_ => ConsumeAsync(stoppingToken)));

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var executionContext = scope.ServiceProvider.GetRequiredService<ITenantExecutionContext>();
                int tenantId;
                using (executionContext.BeginSystemScope())
                {
                    tenantId = await db.WhatsAppMessages.AsNoTracking()
                        .Where(x => x.Id == item.MessageId && x.ConversationId == item.ConversationId)
                        .Select(x => x.TenantId)
                        .SingleOrDefaultAsync(stoppingToken);
                }
                if (tenantId <= 0)
                {
                    logger.LogWarning(
                        "WhatsApp AI item ignored because tenant ownership could not be resolved ConversationId={ConversationId} MessageId={MessageId}",
                        item.ConversationId,
                        item.MessageId);
                    continue;
                }

                using var tenantScope = executionContext.BeginTenantScope(tenantId);
                await scope.ServiceProvider
                    .GetRequiredService<IWhatsAppAiOrchestrator>()
                    .ProcessIncomingMessageAsync(item.ConversationId, item.MessageId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "WhatsApp AI background item failed ConversationId={ConversationId} MessageId={MessageId} Category={Category}",
                    item.ConversationId,
                    item.MessageId, ex.GetType().Name);
            }
            finally
            {
                // Keep the reservation during execution so recovery cycles cannot enqueue the item twice.
                queue.MarkCompleted(item);
                if (!stoppingToken.IsCancellationRequested)
                {
                    try { await ScheduleNextAsync(item, stoppingToken); }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                    catch (Exception ex) { logger.LogWarning("WhatsApp AI continuation requires recovery. Category={Category}", ex.GetType().Name); }
                }
            }
        }
    }

    private async Task ScheduleNextAsync(WhatsAppAiWorkItem item, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var execution = scope.ServiceProvider.GetRequiredService<ITenantExecutionContext>();
        int tenantId;
        using (execution.BeginSystemScope())
            tenantId = await db.WhatsAppMessages.AsNoTracking().Where(x => x.Id == item.MessageId
                && x.ConversationId == item.ConversationId).Select(x => x.TenantId).SingleOrDefaultAsync(ct);
        if (tenantId <= 0) return;
        using var tenant = execution.BeginTenantScope(tenantId);
        var next = await db.WhatsAppMessages.AsNoTracking().Where(x => x.ConversationId == item.ConversationId
            && x.Direction == WhatsAppMessageDirection.Inbound
            && (x.AiProcessingStatus == WhatsAppAiProcessingStatus.Pending || x.AiProcessingStatus == WhatsAppAiProcessingStatus.Processing
                || x.AiProcessingStatus == WhatsAppAiProcessingStatus.ResponseGenerated || x.AiProcessingStatus == WhatsAppAiProcessingStatus.Sending))
            .OrderBy(x => x.Id).Select(x => new
            {
                x.Id, x.AiProcessingStatus, x.AiNextRetryAt, x.AiProcessingAttempts,
                Ready = !db.WhatsAppWebhookEvents.Any(e => e.WhatsAppMessageId == x.WhatsAppMessageId
                    && e.ProcessingState != "legacy" && e.ProcessingState != "completed")
            }).FirstOrDefaultAsync(ct);
        if (next is not null && next.AiProcessingStatus == WhatsAppAiProcessingStatus.Pending && next.Ready
            && next.AiProcessingAttempts < _maxAttempts
            && (next.AiNextRetryAt is null || next.AiNextRetryAt <= DateTime.UtcNow))
            queue.TryEnqueue(item.ConversationId, next.Id);
    }
}

public class WhatsAppAiRecoveryService(
    WhatsAppAiWorkQueue queue,
    IServiceScopeFactory scopes,
    IOptions<WhatsAppAiOrchestratorOptions> options,
    ILogger<WhatsAppAiRecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var recoveryInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.RecoveryIntervalSeconds));

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RecoverAllTenantsAsync(cancellationToken);
                await Task.Delay(recoveryInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "WhatsApp AI recovery cycle failed.");
                await Task.Delay(recoveryInterval, cancellationToken);
            }
        }
    }

    protected virtual async Task RecoverOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notifications = scope.ServiceProvider.GetService<IWhatsAppNotificationService>();
        await RecoverTenantAsync(db, notifications, cancellationToken);
    }

    private async Task RecoverTenantAsync(
        ApplicationDbContext db,
        IWhatsAppNotificationService? notifications,
        CancellationToken cancellationToken)
    {
        var configuration = options.Value;
        var now = DateTime.UtcNow;
        var staleBefore = now.AddSeconds(-Math.Max(1, configuration.ProcessingStaleAfterSeconds));

        var interrupted = await db.WhatsAppMessages
            .Where(message =>
                message.Direction == WhatsAppMessageDirection.Inbound &&
                (message.AiProcessingStatus == WhatsAppAiProcessingStatus.Processing ||
                 message.AiProcessingStatus == WhatsAppAiProcessingStatus.ResponseGenerated ||
                 message.AiProcessingStatus == WhatsAppAiProcessingStatus.Sending ||
                 message.AiProcessingStatus == WhatsAppAiProcessingStatus.Sent) &&
                (message.AiProcessingStartedAt == null || message.AiProcessingStartedAt < staleBefore) &&
                (message.AiNextRetryAt == null || message.AiNextRetryAt <= now))
            .OrderBy(message => message.Id)
            .Take(Math.Max(1, configuration.RecoveryBatchSize))
            .ToListAsync(cancellationToken);

        var potentiallySent = interrupted
            .Where(message =>
                message.AiProcessingStatus == WhatsAppAiProcessingStatus.Sending ||
                message.AiProcessingStatus == WhatsAppAiProcessingStatus.Sent)
            .ToList();
        var sentAttempts = await LoadSentAttemptsAsync(db, potentiallySent, cancellationToken);

        foreach (var message in interrupted)
        {
            switch (message.AiProcessingStatus)
            {
                case WhatsAppAiProcessingStatus.Processing:
                    if (message.AiProcessingAttempts >= configuration.MaxPersistentAttempts)
                    {
                        message.AiProcessingStatus = WhatsAppAiProcessingStatus.Failed;
                        message.AiProcessingStartedAt = null;
                        message.AiNextRetryAt = null;
                        message.AiProcessedAt = now;
                        message.AiProcessingError = "El procesamiento interrumpido agotó el máximo de intentos.";
                    }
                    else ResetForSafeRetry(message, now, "Se recuperó un procesamiento interrumpido.");
                    break;

                case WhatsAppAiProcessingStatus.ResponseGenerated:
                    // No external send started in this state. Re-enter through Pending so the atomic
                    // message claimer remains the cross-process idempotency boundary.
                    ResetForSafeRetry(message, now, "Se recuperó una respuesta generada antes del envío.");
                    break;

                case WhatsAppAiProcessingStatus.Sending:
                    ReconcileUncertainSend(message, sentAttempts, now);
                    break;

                case WhatsAppAiProcessingStatus.Sent:
                    ReconcileSent(message, sentAttempts, now);
                    break;
            }
        }

        if (interrupted.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            if (notifications is not null)
                await NotifyProcessingChangesAsync(
                    db,
                    notifications,
                    interrupted,
                    configuration.MaxPersistentAttempts,
                    cancellationToken);
        }

        var dueMessages = await db.WhatsAppMessages
            .Where(message =>
                message.Direction == WhatsAppMessageDirection.Inbound &&
                message.AiProcessingStatus == WhatsAppAiProcessingStatus.Pending &&
                !db.WhatsAppWebhookEvents.Any(e => e.WhatsAppMessageId == message.WhatsAppMessageId
                    && e.ProcessingState != "legacy" && e.ProcessingState != "completed") &&
                (message.AiNextRetryAt == null || message.AiNextRetryAt <= now))
            .OrderBy(message => message.Id)
            .Take(Math.Max(1, configuration.RecoveryBatchSize))
            .ToListAsync(cancellationToken);

        foreach (var exhausted in dueMessages.Where(message => message.AiProcessingAttempts >= configuration.MaxPersistentAttempts))
        {
            exhausted.AiProcessingStatus = WhatsAppAiProcessingStatus.Failed;
            exhausted.AiNextRetryAt = null;
            exhausted.AiProcessedAt = now;
            exhausted.AiProcessingError = "El mensaje agotó el máximo de intentos antes de ser reclamado.";
        }
        var exhaustedMessages = dueMessages
            .Where(message => message.AiProcessingAttempts >= configuration.MaxPersistentAttempts)
            .ToList();
        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(cancellationToken);
            if (notifications is not null)
                await NotifyProcessingChangesAsync(
                    db,
                    notifications,
                    exhaustedMessages,
                    configuration.MaxPersistentAttempts,
                    cancellationToken);
        }

        foreach (var message in dueMessages.Where(message => message.AiProcessingAttempts < configuration.MaxPersistentAttempts))
        {
            // False may mean either "already scheduled" or "currently full". In both cases it is
            // important to continue so one duplicate cannot hide later recoverable messages.
            queue.TryEnqueue(message.ConversationId, message.Id);
        }
    }

    private Task RecoverAllTenantsAsync(CancellationToken cancellationToken) =>
        TenantWorkerRunner.RunForEachActiveTenantAsync(
            scopes,
            async (services, _) =>
            {
                var db = services.GetRequiredService<ApplicationDbContext>();
                var notifications = services.GetService<IWhatsAppNotificationService>();
                await RecoverTenantAsync(db, notifications, cancellationToken);
            },
            cancellationToken);

    private static void ResetForSafeRetry(WhatsAppMessage message, DateTime now, string reason)
    {
        message.AiProcessingStatus = WhatsAppAiProcessingStatus.Pending;
        message.AiProcessingStartedAt = null;
        message.AiNextRetryAt = now;
        message.AiProcessingError = reason;
        message.AiProcessedAt = null;
    }

    private static void ReconcileUncertainSend(
        WhatsAppMessage message,
        IReadOnlyDictionary<string, string?> sentAttempts,
        DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(message.AiResponseWhatsAppMessageId))
        {
            CompleteAlreadySent(message, now);
            return;
        }

        if (!string.IsNullOrWhiteSpace(message.AiResponseAttemptId) &&
            sentAttempts.TryGetValue(message.AiResponseAttemptId, out var whatsAppMessageId) &&
            !string.IsNullOrWhiteSpace(whatsAppMessageId))
        {
            message.AiResponseWhatsAppMessageId = whatsAppMessageId;
            CompleteAlreadySent(message, now);
            return;
        }

        // Meta has no client idempotency key for /messages. Retrying an interrupted Sending state
        // could deliver the same answer twice, so the uncertainty is made explicit and terminal.
        message.AiProcessingStatus = WhatsAppAiProcessingStatus.Failed;
        message.AiProcessingStartedAt = null;
        message.AiNextRetryAt = null;
        message.AiProcessedAt = now;
        message.AiProcessingError =
            "Envío interrumpido sin confirmación de Meta; no se reintentó para evitar un mensaje duplicado.";
    }

    private static void ReconcileSent(
        WhatsAppMessage message,
        IReadOnlyDictionary<string, string?> sentAttempts,
        DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(message.AiResponseWhatsAppMessageId))
        {
            CompleteAlreadySent(message, now);
            return;
        }

        if (!string.IsNullOrWhiteSpace(message.AiResponseAttemptId) &&
            sentAttempts.TryGetValue(message.AiResponseAttemptId, out var whatsAppMessageId) &&
            !string.IsNullOrWhiteSpace(whatsAppMessageId))
        {
            message.AiResponseWhatsAppMessageId = whatsAppMessageId;
            CompleteAlreadySent(message, now);
            return;
        }

        message.AiProcessingStatus = WhatsAppAiProcessingStatus.Failed;
        message.AiProcessingStartedAt = null;
        message.AiNextRetryAt = null;
        message.AiProcessedAt = now;
        message.AiProcessingError =
            "Estado Sent sin identificador de WhatsApp; no se reintentó para evitar un mensaje duplicado.";
    }

    private static void CompleteAlreadySent(WhatsAppMessage message, DateTime now)
    {
        message.AiProcessingStatus = WhatsAppAiProcessingStatus.Completed;
        message.AiProcessingStartedAt = null;
        message.AiNextRetryAt = null;
        message.AiProcessedAt = now;
        message.AiProcessingError = null;
    }

    private static async Task<IReadOnlyDictionary<string, string?>> LoadSentAttemptsAsync(
        ApplicationDbContext db,
        IReadOnlyCollection<WhatsAppMessage> potentiallySent,
        CancellationToken cancellationToken)
    {
        var attemptIds = potentiallySent
            .Select(message => message.AiResponseAttemptId)
            .Where(attemptId => !string.IsNullOrWhiteSpace(attemptId))
            .ToHashSet(StringComparer.Ordinal);
        if (attemptIds.Count == 0)
        {
            return new Dictionary<string, string?>(StringComparer.Ordinal);
        }

        var conversationIds = potentiallySent.Select(message => message.ConversationId).Distinct().ToList();
        var candidates = await db.WhatsAppMessages
            .AsNoTracking()
            .Where(message =>
                conversationIds.Contains(message.ConversationId) &&
                message.Direction == WhatsAppMessageDirection.Outbound &&
                message.SentByAi &&
                (message.Status == WhatsAppMessageStatus.Sent
                 || message.Status == WhatsAppMessageStatus.Delivered
                 || message.Status == WhatsAppMessageStatus.Read) &&
                message.RawPayload != null)
            .Select(message => new { message.RawPayload, message.WhatsAppMessageId })
            .ToListAsync(cancellationToken);

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (TryReadAiAttemptId(candidate.RawPayload, out var attemptId) &&
                attemptIds.Contains(attemptId))
            {
                result.TryAdd(attemptId, candidate.WhatsAppMessageId);
            }
        }

        return result;
    }

    private static bool TryReadAiAttemptId(string? rawPayload, out string attemptId)
    {
        attemptId = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(rawPayload);
            var root = document.RootElement;
            if (!root.TryGetProperty("origin", out var origin) ||
                !string.Equals(origin.GetString(), "ai", StringComparison.Ordinal) ||
                !root.TryGetProperty("attemptId", out var attempt))
            {
                return false;
            }

            attemptId = attempt.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(attemptId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task NotifyProcessingChangesAsync(
        ApplicationDbContext db,
        IWhatsAppNotificationService notifications,
        IReadOnlyCollection<WhatsAppMessage> messages,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0)
            return;

        var conversationIds = messages.Select(x => x.ConversationId).Distinct().ToList();
        var branchByConversation = await db.WhatsAppConversations
            .AsNoTracking()
            .Where(x => conversationIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.BranchId, cancellationToken);

        foreach (var message in messages)
        {
            if (!branchByConversation.TryGetValue(message.ConversationId, out var branchId))
                continue;

            try
            {
                await notifications.NotifyAiProcessingChangedAsync(
                    branchId,
                    WhatsAppAiDiagnosticsMapper.ToDto(message, Math.Max(1, maxAttempts)),
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Could not emit recovered WhatsApp AI status BranchId={BranchId} IncomingMessageId={IncomingMessageId}",
                    branchId,
                    message.Id);
            }
        }
    }
}

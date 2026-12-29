using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Options;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Services;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Services;

public sealed class WhatsAppManualWorkQueue(ApplicationDbContext db, ICurrentUser user, IBranchContext branches,
    ICurrentTenant tenant, IIntegrationSecretProtector protector, IClock clock, WhatsAppManualOperations operations,
    IFirebaseGcsStorage storage, IHttpContextAccessor http,
    ILogger<WhatsAppManualWorkQueue> logger, WhatsAppProcessingStore processingStore, IOptions<WhatsAppProcessingOptions>? settings = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    internal const string ForwardOperation = "forward-message";
    internal const string ConversationTemplateOperation = "send-conversation-template";
    internal const string RecoveryItem = "WhatsAppRecoveryContext";
    internal const string ClientRequestItem = "WhatsAppManualRequestId";
    public sealed record Command(int ActorId, int AssignedBranchId, int WorkBranchId, string Operation,
        int? ConversationId, JsonElement Body, string Scheme, string Host, string PathBase, DateTime? AttentionVersion,
        string? ClientRequestId = null, Recovery? Recovery = null);
    public sealed record Recovery(int ConversationId, int LineId, long Revision, string Scope, DateTime StartedAt,
        string Kind, DateTime? AuthorizedAt = null)
    {
        public bool Current(DateTime now)
        {
            var start = AuthorizedAt ?? StartedAt;
            return StartedAt.Kind == DateTimeKind.Utc && start.Kind == DateTimeKind.Utc && start >= StartedAt
                && start <= now.AddSeconds(15) && start.AddMinutes(5) > now;
        }
    }
    private readonly WhatsAppProcessingOptions options = settings?.Value ?? new();
    private const string RecoveryHeader = "X-WhatsApp-Recovery";
    public string Scope => SessionScope(user.Id, user.SessionId, branches.EffectiveBranchId ?? user.BranchId);
    private string SessionScope(int actorId, Guid? session, int branchId) =>
        Hash($"recovery:{tenant.TenantId}:{actorId}:{session:N}:{branchId}");

    private static Recovery? ReadRecovery(HttpRequest request)
    {
        try { return JsonSerializer.Deserialize<Recovery>(request.Headers[RecoveryHeader].ToString(), JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static string MediaKind(string mime, bool sticker) => sticker ? "sticker" : mime.Split('/')[0].ToLowerInvariant() switch
    {
        "image" => "image", "audio" => "audio", "video" => "video", _ => "document"
    };

    private async Task<bool> CanRecoverAsync(Recovery recovery, CancellationToken ct)
    {
        if (!options.QueuedTextLineIds.Contains(recovery.LineId) || recovery.Kind != "text"
            && (!options.QueuedMediaLineIds.Contains(recovery.LineId) || !options.RecoveryMediaKinds.Contains(recovery.Kind)))
            return false;
        var chat = await db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == recovery.ConversationId, ct);
        return chat is not null && chat.ChannelSettingId is null && chat.BranchLineId == recovery.LineId
            && chat.AttentionRevision == recovery.Revision && WhatsAppAttentionService.CanWrite(chat, user.Id)
            && await operations.IsServiceWindowOpenAsync(chat, ct);
    }

    private static ConflictObjectResult Review() => new(new { code = "send_review",
        message = "No se puede confirmar el envío. Revisa el historial de la conversación." });

    public sealed record Result(int StatusCode, JsonElement Body);

    public async Task<ActionResult<ApiResponse<T>>> EnqueueAsync<T>(string operation, int? conversationId,
        JsonElement body, HttpRequest request, CancellationToken ct)
    {
        if (!await CanUseAsync(conversationId, ct, write: operation != ForwardOperation,
            allowTemplateAssignment: operation == ConversationTemplateOperation)) return new ForbidResult();
        if (Encoding.UTF8.GetByteCount(body.GetRawText()) > 32768)
            return new ObjectResult(ApiResponse<T>.ErrorResponse("La operación supera el tamaño permitido.")) { StatusCode = 413 };
        Recovery? recovery = null;
        if (request.Headers.ContainsKey(RecoveryHeader))
        {
            recovery = ReadRecovery(request);
            var kind = operation is "send-media" or "send-sticker"
                ? MediaKind(body.GetProperty("ContentType").GetString() ?? "", operation == "send-sticker") : "text";
            if (recovery is null || recovery.Kind != kind || recovery.Scope != Scope || recovery.ConversationId != conversationId
                || !Guid.TryParse(request.Headers["X-WhatsApp-Request-Id"], out _) || !recovery.Current(clock.UtcNow)
                || !await CanRecoverAsync(recovery, ct)) return Review();
        }
        var key = RequestKey(request);
        var command = new Command(user.Id, user.BranchId, branches.EffectiveBranchId ?? user.BranchId, operation, conversationId,
            body, request.Scheme, request.Host.Value ?? "localhost", request.PathBase.Value ?? "",
            conversationId.HasValue ? await db.WhatsAppConversations.Where(x => x.Id == conversationId).Select(x => (DateTime?)x.AttentionModeUpdatedAt).SingleAsync(ct) : null,
            key, recovery);
        var payload = JsonSerializer.Serialize(command, JsonOptions);
        var deduplication = Hash($"manual:{user.Id}:{key}");
        var fingerprintBody = (operation is "send-media" or "send-sticker") && body.TryGetProperty("mediaFingerprint", out var mediaHash)
            ? JsonSerializer.SerializeToElement(new { mediaFingerprint = mediaHash.GetString() }) : body;
        var fingerprint = Hash(JsonSerializer.Serialize(new { operation, conversationId, body = fingerprintBody }, JsonOptions));
        var protectedPayload = protector.Protect(payload);
        var metadata = JsonSerializer.Serialize(new { fingerprint, operation,
            mediaFingerprint = body.TryGetProperty("mediaFingerprint", out var media) ? media.GetString() : null });
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var identity = conversationId.HasValue ? await db.WhatsAppConversations.AsNoTracking()
            .Where(x => x.Id == conversationId).Select(x => new
            {
                x.PhoneNumber, x.WhatsAppUserId,
                PhoneNumberId = x.ChannelSettingId.HasValue
                    ? db.WhatsAppChannelSettings.Where(c => c.Id == x.ChannelSettingId).Select(c => c.PhoneNumberId).FirstOrDefault()
                    : db.WhatsAppBranchSettings.Where(c => c.BranchId == x.BranchId
                        && (x.BranchLineId == null ? !c.CoexistenceEnabled : c.Id == x.BranchLineId)).Select(c => c.PhoneNumberId).FirstOrDefault()
            }).SingleAsync(ct) : null;
        var aliases = identity?.PhoneNumberId is string phoneId
            ? WhatsAppWebhookEnvelope.AliasesFor(phoneId, identity.PhoneNumber, identity.WhatsAppUserId) : [];
        var resolved = await processingStore.ResolvePartitionAsync(tenant.TenantId, identity?.PhoneNumberId, aliases,
            conversationId, aliases.FirstOrDefault() ?? Hash($"manual:{conversationId?.ToString() ?? $"actor:{user.Id}"}"), ct);
        var partition = resolved.Key;
        aliases = resolved.Aliases;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO whatsapp_webhook_event
                (tenant_id, event_type, raw_payload, processed, processing_state, deduplication_key,
                 partition_key, partition_aliases, protected_payload, requested_by_user_id, conversation_id,
                 next_attempt_at, created_at, updated_at)
            VALUES ({tenant.TenantId}, 'manual_operation', {metadata}::jsonb, false, 'pending', {deduplication},
                {partition}, {aliases}, {protectedPayload}, {user.Id}, {conversationId}, {clock.UtcNow}, {clock.UtcNow}, {clock.UtcNow})
            ON CONFLICT (tenant_id, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING
            """, ct);
        var item = await db.WhatsAppWebhookEvents.AsNoTracking().SingleAsync(x => x.DeduplicationKey == deduplication, ct);
        using var raw = JsonDocument.Parse(item.RawPayload);
        if (!raw.RootElement.TryGetProperty("fingerprint", out var previous) || previous.GetString() != fingerprint)
            return new ConflictObjectResult(ApiResponse<T>.ErrorResponse("La clave de envío ya pertenece a otra solicitud o su resultado expiró."));
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
            await transaction.DisposeAsync();
            await WhatsAppDatabaseSignal.NotifyAsync(db.Database, logger, ct);
        }
        logger.LogInformation("WhatsApp accepted Request={RequestId} Operation={Id} Kind={Kind}", key, item.Id, operation);
        return new ObjectResult(Pending(item.Id)) { StatusCode = StatusCodes.Status202Accepted };
    }

    public async Task<ActionResult<ApiResponse<WhatsAppMessageDto>>> EnqueueMediaAsync(int conversationId,
        IFormFile? file, string? caption, HttpRequest request, CancellationToken ct, int? replyToMessageId = null, bool asSticker = false)
    {
        if (file is null || file.Length is <= 0 or > 69_000_000)
            return new BadRequestObjectResult(ApiResponse<WhatsAppMessageDto>.ErrorResponse("Seleccione un archivo de hasta 69 MB."));
        if (asSticker && (file.Length > WhatsAppManualOperations.MaxStickerBytes || !string.Equals(file.ContentType, "image/webp", StringComparison.OrdinalIgnoreCase)))
            return new BadRequestObjectResult(ApiResponse<WhatsAppMessageDto>.ErrorResponse(WhatsAppManualOperations.UnsupportedSticker));
        if (asSticker) caption = null;
        if (caption?.Trim().Length > 4096)
            return new BadRequestObjectResult(ApiResponse<WhatsAppMessageDto>.ErrorResponse("El texto no puede superar 4096 caracteres."));
        if (!await CanUseAsync(conversationId, ct, write: true)) return new ForbidResult();
        if (request.Headers.ContainsKey(RecoveryHeader)
            && (ReadRecovery(request) is not { } recovery || recovery.Scope != Scope || recovery.ConversationId != conversationId
                || !Guid.TryParse(request.Headers["X-WhatsApp-Request-Id"], out _) || !recovery.Current(clock.UtcNow)
                || recovery.Kind != MediaKind(file.ContentType, asSticker) || !await CanRecoverAsync(recovery, ct)))
            return Review();
        var key = RequestKey(request);
        request.Headers["X-WhatsApp-Request-Id"] = key;
        var deduplication = Hash($"manual:{user.Id}:{key}");
        var fileName = WhatsAppWebhookProcessor.SanitizeFileName(file.FileName);
        await using var content = new MemoryStream();
        await file.CopyToAsync(content, ct);
        var bytes = content.ToArray();
        if (asSticker && !WhatsAppManualOperations.IsSupportedSticker(bytes))
            return new BadRequestObjectResult(ApiResponse<WhatsAppMessageDto>.ErrorResponse(WhatsAppManualOperations.UnsupportedSticker));
        var mediaIdentity = new { conversationId, caption, fileName, file.ContentType, contentHash = Convert.ToHexString(SHA256.HashData(bytes)) };
        var mediaFingerprint = Hash(asSticker ? JsonSerializer.Serialize(new { mediaIdentity, replyToMessageId, asSticker }) : replyToMessageId.HasValue
            ? JsonSerializer.Serialize(new { mediaIdentity, replyToMessageId }) : JsonSerializer.Serialize(mediaIdentity));
        await using var staging = await db.Database.BeginTransactionAsync(ct);
        var lockKey = $"wa-media:{tenant.TenantId}:{deduplication}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
        var existing = await db.WhatsAppWebhookEvents.AsNoTracking().FirstOrDefaultAsync(x => x.DeduplicationKey == deduplication, ct);
        if (existing is not null)
        {
            using var metadata = JsonDocument.Parse(existing.RawPayload);
            if (existing.ConversationId != conversationId || !metadata.RootElement.TryGetProperty("mediaFingerprint", out var previous)
                || previous.GetString() != mediaFingerprint)
                return new ConflictObjectResult(ApiResponse<WhatsAppMessageDto>.ErrorResponse("La clave de envío ya pertenece a otro archivo o solicitud."));
            return new ObjectResult(Pending(existing.Id)) { StatusCode = StatusCodes.Status202Accepted };
        }
        var objectName = $"whatsapp/{tenant.TenantId}/manual/{conversationId}/{key}/{Guid.NewGuid():N}/{fileName}";
        var committing = false;
        try
        {
            string url;
            try { url = await storage.UploadPublicObjectAsync(bytes, objectName, file.ContentType, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning("WhatsApp media staging failed. Category={Category}", ex.GetType().Name);
                return new BadRequestObjectResult(ApiResponse<WhatsAppMessageDto>.ErrorResponse("No se pudo guardar el archivo en Firebase Storage."));
            }
            var result = await EnqueueAsync<WhatsAppMessageDto>(asSticker ? "send-sticker" : "send-media", conversationId,
                JsonSerializer.SerializeToElement(new { caption, fileName, file.ContentType, objectName, url, mediaFingerprint, replyToMessageId }), request, ct);
            if (result.Result is not ObjectResult { StatusCode: 202 }) return result;
            committing = true;
            await staging.CommitAsync(ct);
            await staging.DisposeAsync();
            await WhatsAppDatabaseSignal.NotifyAsync(db.Database, logger, ct);
            return result;
        }
        finally
        {
            if (!committing)
            {
                try { await storage.DeleteObjectAsync(objectName, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning("WhatsApp staging cleanup failed Request={RequestId} Category={Category}", key, ex.GetType().Name); }
            }
        }
    }

    public async Task<IActionResult> GetResultAsync(int id, CancellationToken ct)
    {
        var item = await db.WhatsAppWebhookEvents.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id && x.EventType == "manual_operation" && x.RequestedByUserId == user.Id, ct);
        if (item is null || !await CanUseAsync(item.ConversationId, ct)) return new NotFoundResult();
        if (item.ProcessingState == "review")
            return new ConflictObjectResult(new { code = "send_review", message = "El envío requiere revisión. Verifica el historial antes de enviarlo otra vez." });
        if (item.ProcessingState != "completed")
            return new ObjectResult(Pending(id)) { StatusCode = StatusCodes.Status202Accepted };
        if (item.ProtectedResult is null)
            return new ObjectResult(ApiResponse<object>.ErrorResponse("El resultado expiró. Consulta el historial del chat.")) { StatusCode = StatusCodes.Status410Gone };
        var result = JsonSerializer.Deserialize<Result>(protector.Unprotect(item.ProtectedResult), JsonOptions)!;
        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }

    public async Task<IActionResult> FindRequestAsync(Guid requestId, CancellationToken ct, HttpRequest? request = null)
    {
        var key = Hash($"manual:{user.Id}:{requestId:N}");
        var item = await db.WhatsAppWebhookEvents.AsNoTracking()
            .Where(x => x.EventType == "manual_operation" && x.RequestedByUserId == user.Id && x.DeduplicationKey == key)
            .Select(x => new { x.Id, x.ConversationId }).SingleOrDefaultAsync(ct);
        if (request?.Headers.ContainsKey(RecoveryHeader) != true)
            return item is null ? new NotFoundResult() : await GetResultAsync(item.Id, ct);
        var recovery = ReadRecovery(request);
        if (recovery is null || recovery.Scope != Scope || item is not null && item.ConversationId != recovery.ConversationId)
            return Review();
        if (item is not null) return await GetResultAsync(item.Id, ct);
        if (recovery.StartedAt.Kind != DateTimeKind.Utc || recovery.StartedAt <= clock.UtcNow.AddDays(-options.PayloadRetentionDays)
            || recovery.StartedAt > clock.UtcNow.AddSeconds(15)
            || !await CanUseAsync(recovery.ConversationId, ct, write: true) || !await CanRecoverAsync(recovery, ct))
            return Review();
        return new OkObjectResult(ApiResponse<object>.SuccessResponse(new { missing = true, requestId = requestId.ToString("N") }));
    }

    private async Task<bool> CanUseAsync(int? conversationId, CancellationToken ct, bool write = false, bool allowTemplateAssignment = false)
    {
        if (!tenant.HasTenant || user.Id <= 0 || !user.IsAuthenticated
            || !Roles.IsSuperadmin(user.Role) && !Roles.IsAdminOrCashier(user.Role)) return false;
        var actor = await db.Users.AsNoTracking().Where(x => x.Id == user.Id && x.Active && x.WebAccessEnabled)
            .Select(x => new { x.BranchId, x.Role }).FirstOrDefaultAsync(ct);
        if (actor is null || actor.BranchId != user.BranchId || actor.Role is not (UserRole.Superadmin or UserRole.Admin or UserRole.Cashier)
            || !string.Equals(actor.Role.Value.ToString(), user.Role, StringComparison.OrdinalIgnoreCase)) return false;
        if (!conversationId.HasValue) return true;
        var conversation = await db.WhatsAppConversations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == conversationId, ct);
        return conversation is not null && (!write || (allowTemplateAssignment
                ? WhatsAppAttentionService.CanSendTemplate(conversation, user.Id)
                : WhatsAppAttentionService.CanWrite(conversation, user.Id)))
            && await operations.CanAccessConversationAsync(conversation, ct);
    }

    public async Task ExecuteAsync(WhatsAppWebhookEvent job, string payload, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var command = JsonSerializer.Deserialize<Command>(payload, JsonOptions)!;
        if (command.ActorId != job.RequestedByUserId || command.ConversationId != job.ConversationId)
            throw new InvalidOperationException("Invalid persisted manual operation context.");
        var actor = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.ActorId, ct);
        Result result;
        if (actor is null || !actor.Active || !actor.WebAccessEnabled
            || actor.Role is not (UserRole.Superadmin or UserRole.Admin or UserRole.Cashier)
            || actor.BranchId != command.AssignedBranchId
            || actor.Role != UserRole.Superadmin && actor.BranchId != command.WorkBranchId
            || !await db.Branches.AnyAsync(x => x.Id == command.WorkBranchId, ct))
            result = Error(403, "El usuario ya no está autorizado para completar esta operación.");
        else
        {
            var previous = http.HttpContext;
            var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, actor.Id.ToString()), new Claim(ClaimTypes.Role, actor.Role.Value.ToString()),
                new Claim("branch_id", actor.BranchId.ToString()), new Claim("tenant_id", tenant.TenantId.ToString())
            }, "WhatsAppManualWorker")) };
            context.Request.Headers["X-Branch-Id"] = command.WorkBranchId.ToString();
            if (command.ClientRequestId is not null) context.Items[ClientRequestItem] = command.ClientRequestId;
            if (command.Recovery is not null) context.Items[RecoveryItem] = command.Recovery;
            context.Request.Scheme = command.Scheme;
            context.Request.Host = new HostString(command.Host);
            context.Request.PathBase = new PathString(command.PathBase);
            try
            {
                http.HttpContext = context;
                operations.ControllerContext = new ControllerContext { HttpContext = context };
                if (command.Recovery is { } recovery &&
                    (!recovery.Current(clock.UtcNow) || recovery.Scope != SessionScope(actor.Id, actor.ActiveSessionId, command.WorkBranchId)
                    || !await CanRecoverAsync(recovery, ct)))
                    result = Error(409, "El envío venció o la atención cambió. Revisa el historial.");
                else if (!await CanExecuteAsync(command, ct))
                    result = Error(409, "La atención cambió antes de ejecutar el envío. Revisa la conversación.");
                else result = command.Operation switch
                {
                    WhatsAppDailyReservations.Batch => await QueueReservationsAsync(command, ct),
                    WhatsAppDailyReservations.Send => Capture(await operations.SendReservationConfirmationAsync(
                        command.Body.GetProperty("orderId").GetInt32(),
                        new(command.Body.GetProperty("date").Deserialize<DateOnly>()), ct, command.WorkBranchId)),
                    "send-message" => Capture(await operations.SendMessage(command.ConversationId!.Value, command.Body.Deserialize<SendWhatsAppMessageDto>(JsonOptions)!, ct)),
                    ForwardOperation => Capture(await operations.ForwardMessageAsync(command.ConversationId!.Value,
                        command.Body.Deserialize<WhatsAppForwardMessageDto>(JsonOptions)!, ct)),
                    "send-reaction" => Capture(await operations.ReactToMessageAsync(command.ConversationId!.Value,
                        command.Body.GetProperty("messageId").GetInt32(),
                        command.Body.GetProperty("reaction").Deserialize<WhatsAppMessageReactionDto>(JsonOptions)!, ct)),
                    "send-address-choices" => Capture(await operations.SendCommercialAddressChoicesAsync(command.ConversationId!.Value, command.Body.Deserialize<WhatsAppDraftWriteDto>(JsonOptions)!, ct)),
                    "send-product-choices" => Capture(await operations.SendCommercialProductChoicesAsync(command.ConversationId!.Value,
                        command.Body.GetProperty("groupId").GetInt32(), command.Body.GetProperty("draft").Deserialize<WhatsAppDraftWriteDto>(JsonOptions)!, ct)),
                    ConversationTemplateOperation => Capture(await operations.SendConversationTemplate(command.ConversationId!.Value,
                        command.Body.Deserialize<SendConversationWhatsAppTemplateDto>(JsonOptions)!, ct, command.AttentionVersion)),
                    "start-conversation" => Capture(await operations.StartConversationAsync(command.Body.Deserialize<WhatsAppConversationStartRequest>(JsonOptions)!, ct)),
                    "send-product" => Capture(await operations.SendProductDetails(command.ConversationId!.Value, command.Body.GetProperty("productId").GetInt32(), ct)),
                    "send-menu" => Capture(await operations.SendMenu(command.ConversationId!.Value, ct)),
                    "send-quick-reply" => Capture(await operations.SendQuickReply(command.ConversationId!.Value, command.Body.Deserialize<SendWhatsAppQuickReplyDto>(JsonOptions)!, ct)),
                    "send-template" => Capture(await operations.SendTemplate(command.Body.Deserialize<SendWhatsAppTemplateDto>(JsonOptions)!, ct)),
                    WhatsAppManualOperations.ReservationConfirmationOperation => Capture(await operations.SendReservationConfirmationAsync(
                        command.Body.GetProperty("orderId").GetInt32(),
                        command.Body.Deserialize<WhatsAppManualOperations.ReservationConfirmationRequest>(JsonOptions)!, ct)),
                    "sync-templates" => Capture(await operations.SyncTemplates(command.Body.Deserialize<SyncWhatsAppTemplatesDto>(JsonOptions), ct)),
                    "send-media" => await SendMediaAsync(command, ct),
                    "send-sticker" => await SendMediaAsync(command, ct, asSticker: true),
                    _ => Error(400, "Operación desconocida.")
                };
            }
            finally { http.HttpContext = previous; }
        }
        logger.LogInformation("WhatsApp processed Request={RequestId} Operation={Id} Status={Status} DurationMs={Duration}", command.ClientRequestId, job.Id, result.StatusCode, started.ElapsedMilliseconds);
        var encrypted = protector.Protect(JsonSerializer.Serialize(result, JsonOptions));
        var changed = await db.WhatsAppWebhookEvents.Where(x => x.Id == job.Id && x.LeaseToken == job.LeaseToken
            && x.ProcessingState == "processing" && x.LeaseUntil > clock.UtcNow)
            .ExecuteUpdateAsync(x => x.SetProperty(e => e.ProtectedResult, encrypted).SetProperty(e => e.Processed, true), ct);
        if (changed != 1) throw new InvalidOperationException("Manual operation lease expired before result persistence.");
    }

    private async Task<Result> QueueReservationsAsync(Command batch, CancellationToken ct)
    {
        var date = batch.Body.GetProperty("date").Deserialize<DateOnly>();
        var orders = await operations.GetAutomaticReservationIdsAsync(date, batch.WorkBranchId, ct);
        foreach (var orderId in orders)
        {
            var command = batch with { Operation = WhatsAppDailyReservations.Send,
                Body = JsonSerializer.SerializeToElement(new { date, orderId }) };
            db.WhatsAppWebhookEvents.Add(new WhatsAppWebhookEvent
            {
                TenantId = tenant.TenantId, EventType = "manual_operation", ProcessingState = "pending",
                RawPayload = JsonSerializer.Serialize(new { operation = command.Operation }),
                DeduplicationKey = $"reservation:{batch.WorkBranchId}:{date:yyyy-MM-dd}:{orderId}",
                PartitionKey = WhatsAppDailyReservations.BatchKey(batch.WorkBranchId, date),
                RequestedByUserId = command.ActorId, NextAttemptAt = clock.UtcNow,
                ProtectedPayload = protector.Protect(JsonSerializer.Serialize(command, JsonOptions))
            });
        }
        if (orders.Length > 0) await db.SaveChangesAsync(ct);
        return new Result(200, JsonSerializer.SerializeToElement(new { queued = orders.Length }));
    }

    private async Task<Result> SendMediaAsync(Command command, CancellationToken ct, bool asSticker = false)
    {
        var body = command.Body;
        var name = body.GetProperty("objectName").GetString()!;
        if (!name.StartsWith($"whatsapp/{tenant.TenantId}/manual/{command.ConversationId}/", StringComparison.Ordinal))
            return Error(403, "Archivo fuera del contexto de la conversación.");
        var bytes = await storage.DownloadObjectAsync(name, asSticker ? WhatsAppManualOperations.MaxStickerBytes : 69_000_000, ct);
        if (command.Recovery is { } recovery && (!recovery.Current(clock.UtcNow) || !await CanRecoverAsync(recovery, ct)))
            return Error(409, "El envío del archivo requiere revisión.");
        await using var stream = new MemoryStream(bytes, writable: false);
        var file = new FormFile(stream, 0, stream.Length, "file", body.GetProperty("fileName").GetString()!)
        {
            Headers = new HeaderDictionary(), ContentType = body.GetProperty("ContentType").GetString() ?? "application/octet-stream"
        };
        var caption = body.TryGetProperty("caption", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int? replyTo = body.TryGetProperty("replyToMessageId", out var target) && target.ValueKind == JsonValueKind.Number
            && target.TryGetInt32(out var id) ? id : null;
        return Capture(await operations.SendMediaMessage(command.ConversationId!.Value, file, caption, ct, body.GetProperty("url").GetString(), replyTo, asSticker));
    }

    private static Result Capture<T>(ActionResult<ApiResponse<T>> action) => action.Result switch
    {
        ObjectResult result => new(result.StatusCode ?? 200, JsonSerializer.SerializeToElement(result.Value, JsonOptions)),
        ForbidResult => Error(403, "No tienes acceso a esta conversación."),
        StatusCodeResult result => Error(result.StatusCode, "No se pudo completar la operación."),
        _ => new(200, JsonSerializer.SerializeToElement(action.Value, JsonOptions))
    };

    private static Result Error(int status, string message) => new(status, JsonSerializer.SerializeToElement(ApiResponse<object>.ErrorResponse(message), JsonOptions));
    private static object Pending(int id) => ApiResponse<object>.SuccessResponse(new { operationId = id, pending = true }, "Operación aceptada para procesamiento.");
    private async Task<bool> CanExecuteAsync(Command command, CancellationToken ct)
    {
        if (command.Operation == ForwardOperation)
            return await CanUseAsync(command.ConversationId, ct);

        if (command.ConversationId is not int conversationId)
            return await CanUseAsync(null, ct, write: true);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await WhatsAppCommercialDraft.LockAsync(db, tenant.TenantId, conversationId, ct);
        var version = await db.WhatsAppConversations.AsNoTracking().Where(x => x.Id == conversationId)
            .Select(x => (DateTime?)x.AttentionModeUpdatedAt).FirstOrDefaultAsync(ct);
        return version == command.AttentionVersion && await CanUseAsync(conversationId, ct, write: true,
            allowTemplateAssignment: command.Operation == ConversationTemplateOperation);
    }

    private static string RequestKey(HttpRequest request)
    {
        var value = request.Headers["X-WhatsApp-Request-Id"].FirstOrDefault();
        return Guid.TryParse(value, out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N");
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

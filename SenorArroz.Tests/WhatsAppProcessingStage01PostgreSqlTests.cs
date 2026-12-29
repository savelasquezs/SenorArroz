using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SenorArroz.API.Controllers;
using SenorArroz.API.Hubs;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Models;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Services;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.Tests;

public sealed class PostgreSqlIntegrationTheoryAttribute : TheoryAttribute
{
    public PostgreSqlIntegrationTheoryAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_POSTGRES_INTEGRATION_TESTS"), "true", StringComparison.OrdinalIgnoreCase))
            Skip = "Requiere RUN_POSTGRES_INTEGRATION_TESTS=true y Docker.";
    }
}

public sealed partial class WhatsAppProcessingPostgreSqlTests
{
    private static async Task<WhatsAppConversation> EnableRecoveryAsync(ApplicationDbContext db)
    {
        var chat = await db.WhatsAppConversations.SingleAsync();
        chat.ChannelSettingId = null;
        chat.BranchLineId = 42;
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { Id = 42, BranchId = 1, PhoneNumberId = "test",
            AccessToken = "local", IsActive = true, IsVerified = true, CoexistenceEnabled = true });
        await db.SaveChangesAsync();
        return chat;
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Recovery_concurrent_tabs_stage_only_one_file_and_reject_changed_content()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var chat = await EnableRecoveryAsync(db);
        var requestId = Guid.NewGuid().ToString("N");
        var uploads = 0;
        async Task<IActionResult> Stage(byte value, string kind = "audio")
        {
            await using var session = Db();
            var (queue, _, storage, http) = ManualQueue(session);
            storage.Setup(x => x.UploadPublicObjectAsync(It.IsAny<byte[]>(), It.IsAny<string>(), "audio/ogg", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    Interlocked.Increment(ref uploads);
                    await Task.Delay(50);
                    return "https://example.invalid/audio.ogg";
                });
            var request = http.HttpContext!.Request;
            request.Headers["X-WhatsApp-Request-Id"] = requestId;
            request.Headers["X-WhatsApp-Recovery"] = JsonSerializer.Serialize(
                new WhatsAppManualWorkQueue.Recovery(11, 42, chat.AttentionRevision, queue.Scope, _clock.UtcNow, kind));
            using var stream = new MemoryStream([value]);
            var file = new FormFile(stream, 0, 1, "file", "audio.ogg") { Headers = new HeaderDictionary(), ContentType = kind + "/ogg" };
            return (await queue.EnqueueMediaAsync(11, file, null, request, default)).Result!;
        }

        Assert.IsType<ConflictObjectResult>(await Stage(1, "video"));
        var results = await Task.WhenAll(Stage(1), Stage(1));
        Assert.All(results, result => Assert.Equal(202, Assert.IsType<ObjectResult>(result).StatusCode));
        Assert.IsType<ConflictObjectResult>(await Stage(2));
        Assert.Equal(1, uploads);
        Assert.Single(await db.WhatsAppWebhookEvents.ToListAsync());
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData("expire")]
    [InlineData("changed")]
    [InlineData("active")]
    public async Task Recovery_validates_context_and_expiry_before_dispatch(string scenario)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var chat = await EnableRecoveryAsync(db);
        var (queue, cloud, _, http) = ManualQueue(db);
        var request = http.HttpContext!.Request;
        var key = Guid.Parse(request.Headers["X-WhatsApp-Request-Id"].ToString());
        var context = new WhatsAppManualWorkQueue.Recovery(11, 42, chat.AttentionRevision, queue.Scope, _clock.UtcNow.AddSeconds(-299), "text");
        request.Headers["X-WhatsApp-Recovery"] = JsonSerializer.Serialize(context with { Revision = 99 });
        Assert.IsType<ConflictObjectResult>(await queue.FindRequestAsync(key, default, request));
        request.Headers["X-WhatsApp-Recovery"] = JsonSerializer.Serialize(context);
        Assert.IsType<OkObjectResult>(await queue.FindRequestAsync(key, default, request));
        var body = JsonSerializer.SerializeToElement(new { text = "prueba" });
        for (var n = 0; n < 2; n++)
            Assert.Equal(202, Assert.IsType<ObjectResult>((await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11, body, request, default)).Result).StatusCode);
        Assert.Equal(202, Assert.IsType<ObjectResult>(await queue.FindRequestAsync(key, default, request)).StatusCode);
        var job = (await Store(db).ClaimAsync(default, manualOnly: true))!;
        if (scenario == "active")
        {
            await ExecuteManualWorkerAsync(queue, job, db);
            await Store(db).FinishAsync(job, true, default);
            Assert.Equal(200, Assert.IsType<ObjectResult>(await queue.FindRequestAsync(key, default, request)).StatusCode);
            Assert.Single(await db.WhatsAppMessages.ToListAsync());
            return;
        }
        if (scenario == "expire") _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
        else await db.WhatsAppConversations.ExecuteUpdateAsync(x => x.SetProperty(c => c.AttentionRevision, 1L));
        Assert.IsType<ConflictObjectResult>((await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11, body, request, default)).Result);
        await ExecuteManualWorkerAsync(queue, job, db);
        await Store(db).FinishAsync(job, true, default);
        Assert.Equal(409, Assert.IsType<ObjectResult>(await queue.GetResultAsync(job.Id, default)).StatusCode);
        Assert.Single(await db.WhatsAppWebhookEvents.ToListAsync());
        cloud.VerifyNoOtherCalls();
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_inbound_preserves_concurrent_assignment_and_deduplicates(bool queued)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var chat = await db.WhatsAppConversations.SingleAsync();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET TIME ZONE 'UTC'");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE whatsapp_conversation ALTER COLUMN last_message_at TYPE timestamp without time zone USING last_message_at AT TIME ZONE 'UTC'");
        var payload = WhatsAppProcessingTests.Payload("wamid.concurrent").Replace("channel-1", "central").Replace("Hola", "Prueba de entrega");
        await using var writer = Db();
        await writer.Database.OpenConnectionAsync();
        await writer.Database.ExecuteSqlRawAsync("SET TIME ZONE 'UTC'");
        var newer = DateTimeOffset.FromUnixTimeSeconds(1793400001).UtcDateTime;
        await writer.WhatsAppConversations.ExecuteUpdateAsync(x => x.SetProperty(c => c.AttentionRevision, 3L)
            .SetProperty(c => c.LastMessageAt, newer).SetProperty(c => c.LastMessagePreview, "Más reciente")
            .SetProperty(c => c.UnreadCount, 4).SetProperty(c => c.AssignedUserId, (int?)null)
            .SetProperty(c => c.AttentionMode, WhatsAppAttentionMode.WaitingForHuman));
        var processor = new WhatsAppWebhookProcessor(db, _clock, Mock.Of<IWhatsAppCloudClient>(), Mock.Of<IWhatsAppNotificationService>(),
            Mock.Of<IFirebaseGcsStorage>(), Options.Create(new FirebaseStorageOptions()), Options.Create(new WhatsAppAiOrchestratorOptions()),
            NullLogger<WhatsAppWebhookProcessor>.Instance, new WhatsAppAttentionService(), new WhatsAppAiWorkQueue(),
            Mock.Of<IWhatsAppAutomaticMessageSender>(), Mock.Of<IBranchBusinessHoursService>(), null!, null!, _tenant);
        for (var n = 0; n < 2; n++)
        {
            if (queued)
            {
                await Store(db).EnqueueAsync(1, payload, default);
                var job = await Store(db).ClaimAsync(default);
                if (n > 0) { Assert.Null(job); break; }
                var tracked = await db.WhatsAppWebhookEvents.SingleAsync(x => x.Id == job!.Id);
                await processor.ProcessAsync(tracked, Store(db).ReadPayload(job!), default);
                await Store(db).FinishAsync(job!, true, default);
            }
            else
            {
                var entry = new WhatsAppWebhookEvent { EventType = "webhook", RawPayload = payload };
                db.WhatsAppWebhookEvents.Add(entry);
                await processor.ProcessAsync(entry, payload, default);
            }
        }
        var saved = await writer.WhatsAppConversations.AsNoTracking().SingleAsync();
        Assert.Equal(chat.Id, saved.Id);
        Assert.Equal(3, saved.AttentionRevision);
        Assert.Null(saved.AssignedUserId);
        Assert.Equal(5, saved.UnreadCount);
        Assert.Equal(newer, saved.LastMessageAt);
        Assert.Equal("Más reciente", saved.LastMessagePreview);
        Assert.Single(await db.WhatsAppMessages.ToListAsync());
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData("Texto del piloto")]
    public async Task Embedded_consumer_reuses_the_request_and_claims_only_manual_jobs(string text)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, cloud, _, http) = ManualQueue(db);
        var request = http.HttpContext!.Request;
        var key = Guid.Parse(request.Headers["X-WhatsApp-Request-Id"].ToString());
        await Store(db).EnqueueAsync(1, WhatsAppProcessingTests.Payload("wamid.pending").Replace("channel-1", "central"), default);
        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal(202, Assert.IsType<ObjectResult>((await queue.EnqueueAsync<WhatsAppMessageDto>(
                "send-message", 11, JsonSerializer.SerializeToElement(new { text }), request, default)).Result).StatusCode);

        var job = Assert.IsType<WhatsAppWebhookEvent>(await Store(db).ClaimAsync(default, manualOnly: true));
        Assert.Equal("manual_operation", job.EventType);
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.True(await Store(db).FinishAsync(job, true, default));
        Assert.Null(await Store(db).ClaimAsync(default, manualOnly: true));
        Assert.Equal("webhook", (await Store(db).ClaimAsync(default))!.EventType);
        var result = Assert.IsType<ObjectResult>(await queue.FindRequestAsync(key, default));
        Assert.Equal(200, result.StatusCode);
        var message = Assert.IsType<JsonElement>(result.Value).GetProperty("data");
        Assert.Equal(key.ToString("N"), message.GetProperty("clientRequestId").GetString());
        cloud.Verify(x => x.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            text, It.IsAny<CancellationToken>()), Times.Once);
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_quick_reply_uses_the_work_branch_while_assistance_is_active(bool endBeforeSend)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var conversation = await db.WhatsAppConversations.SingleAsync();
        conversation.ChannelSettingId = null;
        conversation.OperationalBranchId = null;
        conversation.BranchId = 2;
        conversation.BranchLineId = 42;
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting
        {
            Id = 42, BranchId = 2, PhoneNumberId = "assisted", AccessToken = "local-assisted-token",
            IsActive = true, IsVerified = true, CoexistenceEnabled = true
        });
        var agreement = new WhatsAppBranchAssistance
        {
            SourceBranchId = 2, ReceivingBranchId = 1, BranchLineId = 42,
            RequestedById = 7, Status = "active", ReceiverDispatches = true
        };
        db.WhatsAppBranchAssistances.Add(agreement);
        db.WhatsAppQuickReplies.Add(new WhatsAppQuickReply
        {
            Id = 20, BranchId = 1, Shortcut = "recibido", MessageTemplate = "Pedido recibido."
        });
        await db.SaveChangesAsync();

        var (queue, cloud, _, http) = ManualQueue(db);
        cloud.Setup(x => x.SendTextMessageAsync("assisted", "local-assisted-token", "573000000001",
                "Pedido recibido.", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudSendResult(true, "wamid.assisted-reply", null));
        var accepted = await queue.EnqueueAsync<WhatsAppMessageDto>("send-quick-reply", conversation.Id,
            JsonSerializer.SerializeToElement(new SendWhatsAppQuickReplyDto { QuickReplyId = 20 }), http.HttpContext!.Request, default);
        Assert.Equal(202, Assert.IsType<ObjectResult>(accepted.Result).StatusCode);
        if (endBeforeSend)
        {
            agreement.Status = "ended";
            await db.SaveChangesAsync();
        }

        var job = Assert.IsType<WhatsAppWebhookEvent>(await Store(db).ClaimAsync(default, manualOnly: true));
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.True(await Store(db).FinishAsync(job, true, default));
        var persisted = await db.WhatsAppWebhookEvents.AsNoTracking().SingleAsync(x => x.Id == job.Id);
        var result = JsonSerializer.Deserialize<WhatsAppManualWorkQueue.Result>(
            _protector.Unprotect(persisted.ProtectedResult!), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(endBeforeSend ? 409 : 200, result.StatusCode);
        if (endBeforeSend)
            Assert.IsType<NotFoundResult>(await queue.GetResultAsync(job.Id, default));
        Assert.Equal(endBeforeSend ? 0 : 1, (await db.WhatsAppQuickReplies.SingleAsync()).UsageCount);
        cloud.Verify(x => x.SendTextMessageAsync("assisted", "local-assisted-token", "573000000001",
            "Pedido recibido.", It.IsAny<CancellationToken>()), endBeforeSend ? Times.Never() : Times.Once());
        cloud.VerifyNoOtherCalls();
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incoming_and_manual_work_share_conversation_order_and_exclusion(bool incomingFirst)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, _, _, http) = ManualQueue(db);
        Task Incoming() => Store(db).EnqueueAsync(1, WhatsAppProcessingTests.Payload("wamid.mixed").Replace("channel-1", "central"), default);
        async Task Manual() => await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "En orden" }), http.HttpContext!.Request, default);
        if (incomingFirst) { await Incoming(); await Manual(); } else { await Manual(); await Incoming(); }
        var rows = await db.WhatsAppWebhookEvents.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(rows[0].PartitionKey, rows[1].PartitionKey);
        var first = (await Store(db).ClaimAsync(default))!;
        Assert.Equal(rows[0].Id, first.Id);
        Assert.Null(await Store(db).ClaimAsync(default));
        await Store(db).FinishAsync(first, true, default);
        Assert.Equal(rows[1].Id, (await Store(db).ClaimAsync(default))!.Id);
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uncertain_manual_transport_requires_review_and_does_not_send_a_menu_fallback(bool menu)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, cloud, _, http) = ManualQueue(db);
        cloud.Setup(x => x.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudSendResult(false, null, "Meta WhatsApp timeout: response lost"));
        cloud.Setup(x => x.SendImageLinkMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudSendResult(false, null, "Meta WhatsApp network_error: response lost"));
        if (menu) await db.Branches.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.MenuImageUrl1, "https://example.invalid/menu.jpg"));
        await queue.EnqueueAsync<WhatsAppMessageDto>(menu ? "send-menu" : "send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "No repetir" }), http.HttpContext!.Request, default);
        var job = (await Store(db).ClaimAsync(default))!;
        await Assert.ThrowsAsync<IOException>(() => ExecuteManualWorkerAsync(queue, job, db));
        Assert.True(await Store(db).FinishAsync(job, false, default));
        Assert.Null(await Store(db).ClaimAsync(default));
        Assert.Equal(409, Assert.IsType<ConflictObjectResult>(await queue.GetResultAsync(job.Id, default)).StatusCode);
        Assert.Empty(await db.WhatsAppMessages.ToListAsync());
        cloud.Verify(x => x.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), menu ? Times.Never() : Times.Once());
        cloud.Verify(x => x.SendImageLinkMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), menu ? Times.Once() : Times.Never());
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Menu_sends_only_configured_images_and_reports_partial_delivery(int acceptedImages)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        const string first = "https://example.invalid/menu-1.png", second = "https://example.invalid/menu-2.png";
        await db.Branches.Where(x => x.Id == 1).ExecuteUpdateAsync(update => update
            .SetProperty(x => x.MenuImageUrl1, first).SetProperty(x => x.MenuImageUrl2, second));
        var (queue, cloud, _, http) = ManualQueue(db);
        cloud.Setup(x => x.SendImageLinkMessageAsync("central", "local-token", "573000000001", first,
                "Nuestra carta actual", It.IsAny<CancellationToken>()))
            .ReturnsAsync(acceptedImages >= 1 ? new WhatsAppCloudSendResult(true, "wamid.menu1", null) : new(false, null, "Archivo no disponible."));
        cloud.Setup(x => x.SendImageLinkMessageAsync("central", "local-token", "573000000001", second,
                "Carta (continuación)", It.IsAny<CancellationToken>()))
            .ReturnsAsync(acceptedImages == 2 ? new WhatsAppCloudSendResult(true, "wamid.menu2", null) : new(false, null, "Archivo no disponible."));

        await queue.EnqueueAsync<WhatsAppMessageDto>("send-menu", 11,
            JsonSerializer.SerializeToElement(new { }), http.HttpContext!.Request, default);
        var job = (await Store(db).ClaimAsync(default))!;
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.True(await Store(db).FinishAsync(job, true, default));
        var result = Assert.IsType<ObjectResult>(await queue.GetResultAsync(job.Id, default));

        Assert.Equal(acceptedImages == 2 ? 200 : 400, result.StatusCode);
        if (acceptedImages == 1)
            Assert.Contains("Solo se envió 1 de 2", Assert.IsType<JsonElement>(result.Value).GetProperty("message").GetString());
        var messages = await db.WhatsAppMessages.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        Assert.All(messages, message => Assert.Equal(WhatsAppMessageType.Image, message.Type));
        Assert.Equal(new[] { first, second }.Take(acceptedImages), messages.Select(message => message.MediaUrl));
        cloud.Verify(x => x.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forwarding_queue_allows_a_free_chat_even_if_another_cashier_takes_it_before_sending(bool sendImage)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var destination = await db.WhatsAppConversations.SingleAsync(x => x.Id == 11);
        destination.AssignedUserId = null;
        destination.AttentionMode = WhatsAppAttentionMode.WaitingForHuman;
        destination.NeedsHumanResponse = true;
        db.Users.Add(new User { Id = 8, BranchId = 1, Role = UserRole.Cashier, Name = "Otro asesor", Email = "another@example.invalid" });
        db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 12, BranchId = 1, OperationalBranchId = 1,
            ChannelSettingId = 1, PhoneNumber = "573000000009", AttentionModeUpdatedAt = _clock.UtcNow });
        const string sourceUrl = "https://storage.example.invalid/imagen.png";
        var source = new WhatsAppMessage
        {
            ConversationId = 12, Direction = WhatsAppMessageDirection.Inbound, Timestamp = _clock.UtcNow,
            Type = sendImage ? WhatsAppMessageType.Image : WhatsAppMessageType.Text,
            TextBody = "Prueba de reenvío", MediaUrl = sendImage ? sourceUrl : null,
            MediaMimeType = sendImage ? "image/png" : null, MediaFileName = sendImage ? "imagen.png" : null
        };
        db.WhatsAppMessages.Add(source);
        await db.SaveChangesAsync();

        var (queue, cloud, storage, http) = ManualQueue(db);
        if (sendImage)
        {
            byte[] bytes = [1, 2, 3];
            storage.Setup(x => x.DownloadObjectFromUrlAsync(sourceUrl, 69_000_000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(bytes);
            storage.Setup(x => x.UploadPublicObjectAsync(bytes, It.IsAny<string>(), "image/png", It.IsAny<CancellationToken>()))
                .ReturnsAsync(sourceUrl);
            cloud.Setup(x => x.UploadMediaAsync("central", "local-token", bytes, "imagen.png", "image/png", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WhatsAppCloudUploadMediaResult(true, "media-id", null));
            cloud.Setup(x => x.SendMediaMessageAsync("central", "local-token", "573000000001", "image", "media-id",
                    source.TextBody, "imagen.png", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WhatsAppCloudSendResult(true, "wamid.forwarded-image", null));
        }
        var request = http.HttpContext!.Request;
        var direct = await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "Mensaje directo" }), request, default);
        Assert.IsType<ForbidResult>(direct.Result);
        var queued = await queue.EnqueueAsync<WhatsAppMessageDto>("forward-message", 11,
            JsonSerializer.SerializeToElement(new { sourceConversationId = 12, messageId = source.Id }), request, default);
        Assert.Equal(202, Assert.IsType<ObjectResult>(queued.Result).StatusCode);
        destination.AssignedUserId = 8;
        destination.AttentionMode = WhatsAppAttentionMode.Human;
        destination.AttentionModeUpdatedAt = _clock.UtcNow.AddSeconds(1);
        await db.SaveChangesAsync();

        var job = (await Store(db).ClaimAsync(default))!;
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.True(await Store(db).FinishAsync(job, true, default));
        Assert.Equal(200, Assert.IsType<ObjectResult>(await queue.GetResultAsync(job.Id, default)).StatusCode);
        var sent = await db.WhatsAppMessages.AsNoTracking().SingleAsync(x => x.ConversationId == 11);
        Assert.Equal(source.Type, sent.Type);
        Assert.Equal(7, sent.SentByUserId);
        using var payload = JsonDocument.Parse(sent.RawPayload!);
        Assert.True(payload.RootElement.GetProperty("_pos_forwarded").GetBoolean());
        var saved = await db.WhatsAppConversations.AsNoTracking().SingleAsync(x => x.Id == 11);
        Assert.Equal(8, saved.AssignedUserId);
        Assert.Equal(WhatsAppAttentionMode.Human, saved.AttentionMode);
        Assert.True(saved.NeedsHumanResponse);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Superadmin_without_selected_branch_keeps_server_assigned_work_origin()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        await db.Users.ExecuteUpdateAsync(x => x.SetProperty(u => u.Role, UserRole.Superadmin));
        var (queue, _, _, http) = ManualQueue(db, "superadmin");
        var accepted = await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "Global" }), http.HttpContext!.Request, default);
        Assert.Equal(202, Assert.IsType<ObjectResult>(accepted.Result).StatusCode);
        var job = (await Store(db).ClaimAsync(default))!;
        var command = JsonSerializer.Deserialize<WhatsAppManualWorkQueue.Command>(Store(db).ReadPayload(job), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(1, command.WorkBranchId);
        Assert.Null(http.HttpContext.Request.Headers["X-Branch-Id"].FirstOrDefault());
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.True(await Store(db).FinishAsync(job, true, default));
        Assert.Equal(200, Assert.IsType<ObjectResult>(await queue.GetResultAsync(job.Id, default)).StatusCode);
        Assert.Equal(2, (await db.Orders.AsNoTracking().SingleAsync()).BranchId);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Ai_consumers_run_different_chats_concurrently_and_continue_the_same_chat_in_order_without_recovery_polling()
    {
        using (_tenant.BeginTenantScope(1))
        {
            await using var seed = Db();
            await SeedManualAsync(seed);
            seed.WhatsAppConversations.Add(new WhatsAppConversation { Id = 12, BranchId = 1,
                PhoneNumber = "573000000002", AttentionModeUpdatedAt = _clock.UtcNow, LastCustomerMessageAt = _clock.UtcNow });
            seed.WhatsAppMessages.AddRange(Enumerable.Range(1, 3).Select(id => new WhatsAppMessage
            {
                Id = id, ConversationId = id == 3 ? 12 : 11, WhatsAppMessageId = $"wamid.ai-{id}",
                Direction = WhatsAppMessageDirection.Inbound, TextBody = "test", Timestamp = _clock.UtcNow,
                Status = WhatsAppMessageStatus.Received, AiProcessingStatus = WhatsAppAiProcessingStatus.Pending
            }));
            await seed.SaveChangesAsync();
        }
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedConcurrency = new System.Collections.Concurrent.ConcurrentBag<int>();
        var active = 0;
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentTenant>(_tenant);
        services.AddSingleton<ITenantExecutionContext>(_tenant);
        services.AddDbContext<ApplicationDbContext>(x => x.UseNpgsql(_databaseConnection));
        services.AddScoped<IWhatsAppAiOrchestrator>(sp =>
        {
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var claimer = new WhatsAppAiMessageClaimer(db, Options.Create(new WhatsAppAiOrchestratorOptions()));
            var orchestrator = new Mock<IWhatsAppAiOrchestrator>();
            orchestrator.Setup(x => x.ProcessIncomingMessageAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(async (int conversationId, int messageId, CancellationToken ct) =>
                {
                    if (!await claimer.TryClaimAsync(conversationId, messageId, ct))
                        return new WhatsAppAiProcessingResult(false, true, null, false, false, null, null, 0, 0, null);
                    if (messageId == 3) await firstStarted.Task.WaitAsync(ct);
                    observedConcurrency.Add(Interlocked.Increment(ref active));
                    try
                    {
                        if (messageId == 1) { firstStarted.TrySetResult(); await release.Task.WaitAsync(ct); }
                        if (messageId == 3) otherStarted.TrySetResult();
                        await db.WhatsAppMessages.Where(x => x.Id == messageId).ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.AiProcessingStatus, WhatsAppAiProcessingStatus.Completed), ct);
                        if (messageId == 2) secondStarted.TrySetResult();
                        return new WhatsAppAiProcessingResult(true, false, null, false, false, null, null, 0, 0, null);
                    }
                    finally { Interlocked.Decrement(ref active); }
                });
            return orchestrator.Object;
        });
        using var provider = services.BuildServiceProvider();
        var queue = new WhatsAppAiWorkQueue();
        foreach (var id in new[] { 1, 2, 3 }) Assert.True(queue.TryEnqueue(id == 3 ? 12 : 11, id));
        using var background = new WhatsAppAiBackgroundService(queue, provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WhatsAppAiBackgroundService>.Instance, Options.Create(new WhatsAppAiOrchestratorOptions()),
            Options.Create(new WhatsAppProcessingOptions { Mode = "External", AiConcurrency = 2 }));
        await background.StartAsync(default);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await otherStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(secondStarted.Task.IsCompleted);
            Assert.Equal(2, observedConcurrency.Max());
            release.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await background.StopAsync(stop.Token);
        }
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Queue_benchmark_records_reproducible_latency_backlog_connections_and_sql_commands()
    {
        const int messages = 240;
        const int producers = 8;
        const int consumers = 4;
        long commands = 0;
        var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
        var processing = new System.Collections.Concurrent.ConcurrentBag<double>();
        var benchmarkOptions = new DbContextOptionsBuilder<ApplicationDbContext>(_dbOptions)
            .LogTo(_ => Interlocked.Increment(ref commands), new[] { Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted }).Options;
        ApplicationDbContext BenchDb() => new(benchmarkOptions, currentTenant: _tenant, tenantExecutionContext: _tenant);
        using (_tenant.BeginTenantScope(1))
        {
            await using var seed = BenchDb();
            await SeedManualAsync(seed);
        }
        // Warm up model, connection pool, encryption and the two queue query paths.
        await using (var warm = BenchDb())
        {
            await Store(warm).EnqueueAsync(1, WhatsAppProcessingTests.Payload("warm"), default);
            await Store(warm).FinishAsync((await Store(warm).ClaimAsync(default))!, true, default);
        }
        commands = 0;
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        var payloadBytes = System.Text.Encoding.UTF8.GetByteCount(WhatsAppProcessingTests.Payload());
        await Parallel.ForEachAsync(Enumerable.Range(0, messages), new ParallelOptions { MaxDegreeOfParallelism = producers }, async (index, ct) =>
        {
            await using var db = BenchDb();
            var watch = Stopwatch.StartNew();
            await Store(db).EnqueueAsync(index % 2 + 1, WhatsAppProcessingTests.Payload($"benchmark-{index}", $"57300000{index % 32:D4}"), ct);
            latencies.Add(watch.Elapsed.TotalMilliseconds);
        });
        var ingressSeconds = elapsed.Elapsed.TotalSeconds;
        int backlog;
        int connections;
        using (_tenant.BeginSystemScope())
        {
            await using var measure = BenchDb();
            backlog = (int)(await WhatsAppProcessingMaintenance.ReadAsync(measure, DateTime.UtcNow, default)).Pending;
            connections = await measure.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database()").SingleAsync();
        }
        var drain = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, consumers).Select(async _ =>
        {
            await using var db = BenchDb();
            while (await Store(db).ClaimAsync(default) is { } job)
            {
                var watch = Stopwatch.StartNew();
                await Task.Delay(10);
                Assert.True(await Store(db).FinishAsync(job, true, default));
                processing.Add(watch.Elapsed.TotalMilliseconds);
            }
        }));
        Assert.Equal(messages, processing.Count);
        Assert.Equal(messages, backlog);
        drain.Stop();
        var relayLatency = new System.Collections.Concurrent.ConcurrentBag<double>();
        var allowed = TenantRealtimeGroups.BranchRole(1, 1, "WhatsApp");
        using (_tenant.BeginTenantScope(1))
        {
            await using var seed = BenchDb();
            seed.WhatsAppRealtimeEvents.AddRange(Enumerable.Range(1, 32).Select(_ => new WhatsAppRealtimeEvent
            { ConversationId = 11, EventName = "WhatsAppMessageCreated", Payload = "{\"conversation\":{\"id\":11}}", Groups = [allowed] }));
            await seed.SaveChangesAsync();
        }
        var relayWatch = Stopwatch.StartNew();
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback(() => relayLatency.Add(relayWatch.Elapsed.TotalMilliseconds)).Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients.Setup(x => x.Groups(It.IsAny<IReadOnlyList<string>>())).Returns(proxy.Object);
        var hub = new Mock<IHubContext<WhatsAppHub>>();
        hub.SetupGet(x => x.Clients).Returns(clients.Object);
        var services = new ServiceCollection();
        services.AddSingleton<ITenantExecutionContext>(_tenant);
        services.AddScoped(_ => BenchDb());
        using var provider = services.BuildServiceProvider();
        var relay = new WhatsAppRealtimeRelay(provider.GetRequiredService<IServiceScopeFactory>(), hub.Object,
            Options.Create(new WhatsAppAiOrchestratorOptions()), NullLogger<WhatsAppRealtimeRelay>.Instance);
        Assert.Equal(32, await relay.RelayOnceAsync(default));
        Assert.Equal(32, relayLatency.Count);
        process.Refresh();
        var result = new
        {
            capturedAtUtc = DateTime.UtcNow, profile = "Disposable PostgreSQL, durable queue only; no Meta/LLM, no production traffic, simulated handler 10 ms",
            framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            operatingSystem = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            messages, producers, consumers, conversations = 32, tenants = 2, payloadBytes,
            ingress = new { p50Ms = Percentile(latencies, .50), p95Ms = Percentile(latencies, .95), seconds = ingressSeconds, perSecond = messages / ingressSeconds },
            processing = new { p50Ms = Percentile(processing, .50), p95Ms = Percentile(processing, .95), drainSeconds = drain.Elapsed.TotalSeconds },
            relay = new { events = 32, p50Ms = Percentile(relayLatency, .50), p95Ms = Percentile(relayLatency, .95), transport = "mock SignalR proxy; client network excluded" },
            peakQueuedAtDrain = backlog, postgresConnectionsAfterIngress = connections, sqlCommandCount = commands,
            testProcessCpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds,
            testProcessWorkingSetBytes = process.WorkingSet64,
            budgets = new { ingressP95Ms = 500, metIngressBudget = Percentile(latencies, .95) <= 500,
                relayP95Ms = 1500, metRelayBudget = Percentile(relayLatency, .95) <= 1500 }
        };
        var directory = Path.Combine(RepositoryRoot(), "artifacts", "whatsapp-stage01");
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(directory, "queue-benchmark.json"), json);
        output.WriteLine(json);
    }

    private static double Percentile(IEnumerable<double> samples, double percentile)
    {
        var ordered = samples.OrderBy(x => x).ToArray();
        return Math.Round(ordered[(int)Math.Ceiling(ordered.Length * percentile) - 1], 2);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Manual_send_is_durable_idempotent_and_completed_result_survives_a_crash()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, cloud, _, http) = ManualQueue(db);
        var body = JsonSerializer.SerializeToElement(new { text = "Pedido para otra sede" });
        var first = await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11, body, http.HttpContext!.Request, default);
        Assert.Equal(202, Assert.IsType<ObjectResult>(first.Result).StatusCode);
        await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11, body, http.HttpContext.Request, default);
        var conflicting = await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "Otra solicitud" }), http.HttpContext.Request, default);
        Assert.IsType<ConflictObjectResult>(conflicting.Result);
        Assert.Single(await db.WhatsAppWebhookEvents.ToListAsync());
        cloud.VerifyNoOtherCalls();
        var job = (await Store(db).ClaimAsync(default))!;
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.Single(await db.WhatsAppMessages.Where(x => x.Direction == WhatsAppMessageDirection.Outbound).ToListAsync());
        // The response is persisted; simulate a crash before FinishAsync.
        _clock.UtcNow = _clock.UtcNow.AddMinutes(4);
        Assert.Null(await Store(db).ClaimAsync(default));
        var result = Assert.IsType<ObjectResult>(await queue.GetResultAsync(job.Id, default));
        Assert.Equal(200, result.StatusCode);
        var responseProfile = new
        {
            scope = "Serialized response bodies in disposable integration; HTTP headers excluded",
            acceptedBytes = JsonSerializer.SerializeToUtf8Bytes(Assert.IsType<ObjectResult>(first.Result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length,
            completedBytes = JsonSerializer.SerializeToUtf8Bytes(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length
        };
        var artifacts = Path.Combine(RepositoryRoot(), "artifacts", "whatsapp-stage01");
        Directory.CreateDirectory(artifacts);
        await File.WriteAllTextAsync(Path.Combine(artifacts, "manual-response-profile.json"), JsonSerializer.Serialize(responseProfile, new JsonSerializerOptions { WriteIndented = true }));
        Assert.Equal("completed", (await db.WhatsAppWebhookEvents.AsNoTracking().SingleAsync()).ProcessingState);
        Assert.False(await Store(db).FinishAsync(job, true, default));
        await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11, body, http.HttpContext.Request, default);
        Assert.Null(await Store(db).ClaimAsync(default));
        cloud.Verify(x => x.SendTextMessageAsync("central", "local-token", "573000000001", "Pedido para otra sede", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, (await db.WhatsAppConversations.AsNoTracking().SingleAsync()).OperationalBranchId);
        var remoteOrder = await db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(1, remoteOrder.OriginBranchId);
        Assert.Equal(2, remoteOrder.BranchId);
        Assert.Equal(7, remoteOrder.TakenById);
        using (_tenant.BeginTenantScope(2))
            Assert.IsType<NotFoundResult>(await queue.GetResultAsync(job.Id, default));
    }

    [PostgreSqlIntegrationTheory]
    [Trait("Category", "PostgreSqlIntegration")]
    [InlineData("attention", 409)]
    [InlineData("branch", 403)]
    [InlineData("role", 403)]
    public async Task Manual_worker_revalidates_attention_actor_and_branch(string change, int expectedStatus)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, cloud, _, http) = ManualQueue(db);
        await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "No enviar" }), http.HttpContext!.Request, default);
        if (change == "attention")
            await db.WhatsAppConversations.ExecuteUpdateAsync(s => s.SetProperty(x => x.AttentionModeUpdatedAt, _clock.UtcNow.AddMinutes(1)));
        else if (change == "branch")
            await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.BranchId, 2));
        else await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.Role, UserRole.Kitchen));
        var job = (await Store(db).ClaimAsync(default))!;
        await ExecuteManualWorkerAsync(queue, job, db);
        Assert.True(await Store(db).FinishAsync(job, true, default));
        var persisted = await db.WhatsAppWebhookEvents.AsNoTracking().SingleAsync();
        var response = JsonSerializer.Deserialize<WhatsAppManualWorkQueue.Result>(_protector.Unprotect(persisted.ProtectedResult!), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Empty(await db.WhatsAppMessages.ToListAsync());
        cloud.VerifyNoOtherCalls();
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Interrupted_manual_send_requires_review_and_is_never_automatically_reposted()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, cloud, _, http) = ManualQueue(db);
        await queue.EnqueueAsync<WhatsAppMessageDto>("send-message", 11,
            JsonSerializer.SerializeToElement(new { text = "Incierto" }), http.HttpContext!.Request, default);
        Assert.NotNull(await Store(db).ClaimAsync(default));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(4);
        Assert.Null(await Store(db).ClaimAsync(default));
        Assert.Equal(409, Assert.IsType<ConflictObjectResult>(await queue.GetResultAsync((await db.WhatsAppWebhookEvents.SingleAsync()).Id, default)).StatusCode);
        cloud.VerifyNoOtherCalls();
    }

    [PostgreSqlIntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Manual_media_uses_durable_storage_and_never_places_binary_content_in_postgres(bool asSticker)
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var (queue, cloud, storage, http) = ManualQueue(db);
        var bytes = asSticker ? Convert.FromBase64String("UklGRi4AAABXRUJQVlA4TCIAAAAv/8F/AAfQlAIVsv8BgUCyv/cMRfQ/4z//+c9//vOf//wf") : new byte[] { 0, 1, 2, 3 };
        var fileName = asSticker ? "sticker.webp" : "audio.ogg";
        var mimeType = asSticker ? "image/webp" : "audio/ogg";
        var mediaType = asSticker ? "sticker" : "audio";
        var stagedUrl = $"https://example.invalid/{fileName}";
        var maxBytes = asSticker ? 500 * 1024 : 69_000_000;
        storage.Setup(x => x.UploadPublicObjectAsync(It.IsAny<byte[]>(), It.IsAny<string>(), mimeType, It.IsAny<CancellationToken>())).ReturnsAsync(stagedUrl);
        storage.Setup(x => x.DownloadObjectAsync(It.Is<string>(s => s.StartsWith("whatsapp/1/manual/11/")), maxBytes, It.IsAny<CancellationToken>())).ReturnsAsync(bytes);
        cloud.Setup(x => x.UploadMediaAsync("central", "local-token", It.IsAny<byte[]>(), fileName, mimeType, It.IsAny<CancellationToken>())).ReturnsAsync(new WhatsAppCloudUploadMediaResult(true, "media-id", null));
        cloud.Setup(x => x.SendMediaMessageAsync("central", "local-token", "573000000001", mediaType, "media-id", null, fileName, It.IsAny<CancellationToken>())).ReturnsAsync(new WhatsAppCloudSendResult(true, "wamid.sent", null));
        using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", fileName) { Headers = new HeaderDictionary(), ContentType = mimeType };
        for (var retry = 0; retry < 2; retry++)
            await queue.EnqueueMediaAsync(11, file, null, http.HttpContext!.Request, default, asSticker: asSticker);
        var job = (await Store(db).ClaimAsync(default))!;
        Assert.DoesNotContain(Convert.ToBase64String(bytes), Store(db).ReadPayload(job));
        await ExecuteManualWorkerAsync(queue, job, db);
        await Store(db).FinishAsync(job, true, default);
        Assert.Equal(200, Assert.IsType<ObjectResult>(await queue.GetResultAsync(job.Id, default)).StatusCode);
        var saved = await db.WhatsAppMessages.SingleAsync();
        Assert.Equal(stagedUrl, saved.MediaUrl);
        using var savedPayload = JsonDocument.Parse(saved.RawPayload);
        Assert.Equal(http.HttpContext!.Request.Headers["X-WhatsApp-Request-Id"].ToString(),
            savedPayload.RootElement.GetProperty("_pos_client_request_id").GetString());
        Assert.Equal(asSticker ? WhatsAppMessageType.Sticker : WhatsAppMessageType.Audio, saved.Type);
        storage.Verify(x => x.UploadPublicObjectAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        http.HttpContext.Request.Headers["X-WhatsApp-Request-Id"] = Guid.NewGuid().ToString();
        storage.Setup(x => x.UploadPublicObjectAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Storage unavailable"));
        var failedStage = await queue.EnqueueMediaAsync(11, file, null, http.HttpContext.Request, default, asSticker: asSticker);
        Assert.IsType<BadRequestObjectResult>(failedStage.Result);
        Assert.Single(await db.WhatsAppWebhookEvents.ToListAsync());
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Phone_and_bsuid_aliases_share_order_without_merging_other_lines_or_tenants()
    {
        await using var db = Db();
        var phone = WhatsAppProcessingTests.Payload("phone-first");
        var bridge = WhatsAppProcessingTests.Payload("bridge").Replace("\"from\":\"573000000001\"", "\"from\":\"573000000001\",\"from_user_id\":\"user.one\"");
        var bsuid = WhatsAppProcessingTests.Payload("bsuid-third").Replace("\"from\":\"573000000001\"", "\"from_user_id\":\"user.one\"");
        await Store(db).EnqueueAsync(1, phone, default);
        await Store(db).EnqueueAsync(1, bridge, default);
        await Store(db).EnqueueAsync(1, bsuid, default);
        await Store(db).EnqueueAsync(1, bsuid.Replace("channel-1", "channel-2"), default);
        await Store(db).EnqueueAsync(2, phone, default);
        using (_tenant.BeginTenantScope(1))
        {
            var same = await db.WhatsAppWebhookEvents.AsNoTracking().OrderBy(x => x.Id).Take(3).ToListAsync();
            Assert.Single(same.Select(x => x.PartitionKey).Distinct());
            Assert.Equal(2, same[^1].PartitionAliases.Length);
        }
        var jobs = new[] { await Store(db).ClaimAsync(default), await Store(db).ClaimAsync(default), await Store(db).ClaimAsync(default) };
        Assert.All(jobs, x => Assert.NotNull(x));
        Assert.Null(await Store(db).ClaimAsync(default));
        foreach (var job in jobs) await Store(db).FinishAsync(job!, true, default);
        Assert.NotNull(await Store(db).ClaimAsync(default));
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Retention_is_bounded_keeps_deduplication_and_never_removes_pending_work()
    {
        await using var db = Db();
        await Store(db).EnqueueAsync(1, WhatsAppProcessingTests.Payload("old-completed"), default);
        var first = (await Store(db).ClaimAsync(default))!;
        await Store(db).FinishAsync(first, true, default);
        await Store(db).EnqueueAsync(1, WhatsAppProcessingTests.Payload("pending"), default);
        using var tenant = _tenant.BeginTenantScope(1);
        db.WhatsAppRealtimeEvents.AddRange(Enumerable.Range(1, 4).Select(x => new WhatsAppRealtimeEvent { ConversationId = x, EventName = "test", Groups = [], Payload = "{}" }));
        await db.SaveChangesAsync();
        await db.WhatsAppWebhookEvents.Where(x => x.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAt, _clock.UtcNow.AddDays(-10)));
        await db.WhatsAppRealtimeEvents.ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, _clock.UtcNow.AddDays(-10)));
        var before = await WhatsAppProcessingMaintenance.ReadAsync(db, _clock.UtcNow, default);
        Assert.Equal(1, before.Pending);
        Assert.Equal(4, before.RealtimeEvents);
        await WhatsAppProcessingMaintenance.PruneAsync(db, _clock.UtcNow, new WhatsAppProcessingOptions { CleanupBatchSize = 2 }, default);
        Assert.Equal(2, await db.WhatsAppRealtimeEvents.CountAsync());
        Assert.Equal("{}", (await db.WhatsAppWebhookEvents.AsNoTracking().SingleAsync(x => x.Id == first.Id)).RawPayload);
        await Store(db).EnqueueAsync(1, WhatsAppProcessingTests.Payload("old-completed"), default);
        Assert.Equal(2, await db.WhatsAppWebhookEvents.CountAsync());
        Assert.Equal(1, (await WhatsAppProcessingMaintenance.ReadAsync(db, _clock.UtcNow, default)).Pending);
    }

    [PostgreSqlIntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Daily_reservations_run_once_per_branch_after_concurrent_logins_and_recheck_before_send(bool assisting)
    {
        _clock.UtcNow = new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc);
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        const string line = "4008724282488249";
        const string template = "confirmacion_reserva_del_dia_v2";
        db.WhatsAppBranchSettings.AddRange(
            new WhatsAppBranchSetting { Id = 41, BranchId = 1, PhoneNumberId = line, AccessToken = "local-token",
                BusinessAccountId = "account", IsActive = true, IsVerified = true, CoexistenceEnabled = true },
            new WhatsAppBranchSetting { Id = 42, BranchId = 2, PhoneNumberId = "other", AccessToken = "other-token",
                BusinessAccountId = "other-account", IsActive = true, IsVerified = true, CoexistenceEnabled = true });
        if (assisting)
            db.WhatsAppBranchAssistances.Add(new() { SourceBranchId = 2, ReceivingBranchId = 1, BranchLineId = 42,
                RequestedById = 7, Status = "active", ReceiverDispatches = true });
        db.Customers.Add(new() { Id = 12, BranchId = 1, Name = "Cliente", Phone1 = "3001234567" });
        db.Addresses.Add(new() { Id = 20, CustomerId = 12, AddressText = "Dirección" });
        db.ProductCategories.Add(new() { Id = 10, BranchId = 1, Name = "Productos" });
        db.Products.Add(new() { Id = 10, CategoryId = 10, Name = "Arroz especial" });
        foreach (var id in Enumerable.Range(101, 8))
            db.Orders.Add(new Order
            {
                Id = id, TakenById = 7, BranchId = id == 104 ? 2 : 1, Type = OrderType.Reservation,
                CustomerId = 12, AddressId = id == 101 ? 20 : null, Total = 22000,
                Status = id == 105 ? OrderStatus.Delivered : OrderStatus.Taken,
                ReservedFor = _clock.UtcNow.AddHours(id switch { 106 => 5, 107 => -1, _ => 1 }),
                ReservationVerification = id switch
                {
                    102 => new() { Status = ReservationVerification.Reconfirm, Revision = 2 },
                    108 => new() { Status = ReservationVerification.VerifiedPhone },
                    _ => null
                },
                OrderDetails = [new() { ProductId = 10, Quantity = 1 }]
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        WhatsAppDailyReservations Scheduler(ApplicationDbContext context) =>
            new(context, _tenant, _protector, _clock, NullLogger<WhatsAppDailyReservations>.Instance);
        await using var other = Db();
        await Task.WhenAll(Scheduler(db).Handle(new(1, 1, 7), default), Scheduler(other).Handle(new(1, 1, 7), default));
        var job = Assert.Single(await db.WhatsAppWebhookEvents.AsNoTracking().ToArrayAsync());
        Assert.Equal("reservations:1:2026-12-08", job.DeduplicationKey);
        var (queue, cloud, _, _) = ManualQueue(db, buttons: true);
        const string components = """
            [{"type":"BODY","text":"{{1}} {{2}} {{3}} {{4}} {{5}} {{6}}"},
             {"type":"BUTTONS","buttons":[{"type":"QUICK_REPLY","text":"Sí, está bien"},{"type":"QUICK_REPLY","text":"No, quiero modificar"}]}]
            """;
        cloud.Setup(x => x.GetMessageTemplatesAsync("account", "local-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudTemplateSyncResult(true, [new("v2", template, "es_CO", "UTILITY", "APPROVED", components)], null));
        cloud.Setup(x => x.SendReplyTemplateMessageAsync(line, "local-token", "573001234567", template, "es_CO",
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new WhatsAppCloudSendResult(true, $"wamid.{Guid.NewGuid():N}", null));
        async Task RunNext()
        {
            db.ChangeTracker.Clear();
            var next = Assert.IsType<WhatsAppWebhookEvent>(await Store(db).ClaimAsync(default, manualOnly: true));
            await ExecuteManualWorkerAsync(queue, next, db);
            Assert.True(await Store(db).FinishAsync(next, true, default));
        }
        await RunNext();
        Assert.Equal(assisting ? 4 : 3, await db.WhatsAppWebhookEvents.CountAsync(x => x.ProcessingState == "pending"));
        await db.Orders.Where(x => x.Id == 103).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled));
        await RunNext();
        await RunNext();
        await RunNext();
        if (assisting)
        {
            await RunNext();
            Assert.Contains(await db.WhatsAppMessages.ToListAsync(), m => m.TextBody!.Contains("recoger en la sede Preparación remota"));
            Assert.Equal(41, (await db.WhatsAppConversations.SingleAsync(c => c.CustomerId == 12)).BranchLineId);
        }
        Assert.Equal(assisting ? new[] { 101, 102, 104 } : new[] { 101, 102 }, await db.ReservationVerifications.Where(v => v.Status == ReservationVerification.AwaitingReply)
            .OrderBy(v => v.OrderId).Select(v => v.OrderId).ToArrayAsync());
        await Scheduler(db).Handle(new(1, 1, 7), default);
        Assert.Null(await Store(db).ClaimAsync(default, manualOnly: true));
        _clock.UtcNow = _clock.UtcNow.AddHours(4);
        await Scheduler(db).Handle(new(1, 1, 7), default);
        Assert.Equal("reservations:1:2026-12-09", (await Store(db).ClaimAsync(default, manualOnly: true))?.DeduplicationKey);
    }

    private async Task ExecuteManualWorkerAsync(WhatsAppManualWorkQueue queue, WhatsAppWebhookEvent job, ApplicationDbContext db)
    {
        var payload = Store(db).ReadPayload(job);
        Task work;
        using (ExecutionContext.SuppressFlow())
            work = Task.Run(async () =>
            {
                using var tenant = _tenant.BeginTenantScope(job.TenantId);
                await queue.ExecuteAsync(job, payload, default);
            });
        await work;
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Early_delivery_only_repairs_matching_phone_echoes_and_never_downgrades_read()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var chat = await EnableRecoveryAsync(db);
        const string payload = """{"entry":[{"changes":[{"value":{"metadata":{"phone_number_id":"test"},"statuses":[{"id":"one","status":"read"},{"id":"one","status":"delivered"},{"id":"two","status":"delivered"},{"id":"three","status":"delivered"}]}},{"value":{"metadata":{"phone_number_id":"other"},"statuses":[{"id":"four","status":"read"}]}}]}]}""";
        db.WhatsAppWebhookEvents.Add(new() { EventType = "webhook", RawPayload = payload });
        await db.SaveChangesAsync();
        foreach (var id in new[] { "one", "two", "three", "four" })
            db.WhatsAppMessages.Add(new() { ConversationId = chat.Id, WhatsAppMessageId = id, Source = "businessApp",
                Direction = WhatsAppMessageDirection.Outbound, Timestamp = _clock.UtcNow,
                Status = id == "three" ? WhatsAppMessageStatus.Read : WhatsAppMessageStatus.Sent });
        await db.SaveChangesAsync();
        var since = DateTime.UtcNow.AddMinutes(-10);
        Assert.Equal(2, await WhatsAppProcessingMaintenance.ReconcileEchoesAsync(db, since, default));
        Assert.Equal(0, await WhatsAppProcessingMaintenance.ReconcileEchoesAsync(db, since, default));
        var statuses = await db.WhatsAppMessages.AsNoTracking().ToDictionaryAsync(x => x.WhatsAppMessageId!, x => x.Status);
        Assert.Equal(WhatsAppMessageStatus.Read, statuses["one"]);
        Assert.Equal(WhatsAppMessageStatus.Delivered, statuses["two"]);
        Assert.Equal(WhatsAppMessageStatus.Read, statuses["three"]);
        Assert.Equal(WhatsAppMessageStatus.Sent, statuses["four"]);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Incoming_media_is_visible_before_download_and_retries_update_the_same_message()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var cloud = new Mock<IWhatsAppCloudClient>();
        var storage = new Mock<IFirebaseGcsStorage>();
        var notify = new Mock<IWhatsAppNotificationService>();
        var attention = new WhatsAppAttentionService();
        var processor = new WhatsAppWebhookProcessor(db, _clock, cloud.Object, notify.Object, storage.Object,
            Options.Create(new FirebaseStorageOptions()), Options.Create(new WhatsAppAiOrchestratorOptions()),
            NullLogger<WhatsAppWebhookProcessor>.Instance, attention, new WhatsAppAiWorkQueue(),
            Mock.Of<IWhatsAppAutomaticMessageSender>(), Mock.Of<IBranchBusinessHoursService>(), null!, null!, _tenant,
            processing: Options.Create(new WhatsAppProcessingOptions { QueuedTextLineIds = [42] }));
        var operations = new WhatsAppManualOperations(db, Mock.Of<ICurrentUser>(), Mock.Of<IBranchContext>(), _clock,
            cloud.Object, notify.Object, Options.Create(new WhatsAppCloudOptions()), NullLogger<WhatsAppController>.Instance,
            attention, null!, processor, _tenant);
        var payload = WhatsAppProcessingTests.Payload("wamid.media").Replace("channel-1", "central")
            .Replace("\"type\":\"text\"", "\"type\":\"image\",\"image\":{\"id\":\"media-id\"}");
        await processor.ProcessAsync(new(), payload, default);
        await processor.ProcessAsync(new(), payload, default);
        var message = await db.WhatsAppMessages.AsNoTracking().SingleAsync();
        Assert.Null(message.MediaUrl);
        cloud.VerifyNoOtherCalls();
        var store = Store(db);
        var job = Assert.IsType<WhatsAppWebhookEvent>(await store.ClaimAsync(default, manualOnly: true));
        Assert.Equal("inbound_media", job.EventType);
        cloud.Setup(x => x.GetMediaInfoAsync("media-id", "local-token", default))
            .ReturnsAsync(new WhatsAppCloudMediaInfoResult(true, "media-id", "download", "image/png", null, 3, null));
        cloud.Setup(x => x.DownloadMediaAsync("download", "local-token", default))
            .ReturnsAsync(new WhatsAppCloudDownloadedMedia(true, [1, 2, 3], "image/png", null));
        storage.Setup(x => x.UploadPublicObjectAsync(It.IsAny<byte[]>(), It.IsAny<string>(), "image/png", default))
            .ReturnsAsync("https://example.invalid/image.png");
        await processor.ProcessMediaAsync(job, operations, default);
        await processor.ProcessMediaAsync(job, operations, default);
        Assert.True(await store.FinishAsync(job, true, default));
        var ready = await db.WhatsAppMessages.AsNoTracking().SingleAsync();
        Assert.Equal(message.Id, ready.Id);
        Assert.Equal("https://example.invalid/image.png", ready.MediaUrl);
        Assert.Null(await store.ClaimAsync(default, manualOnly: true));
        cloud.Verify(x => x.DownloadMediaAsync("download", "local-token", default), Times.Once);
        notify.Verify(x => x.NotifyMessageCreatedAsync(1, It.IsAny<WhatsAppConversationDto>(),
            It.Is<WhatsAppMessageDto>(m => m.IsUpdate && m.MediaUrl != null), default), Times.AtLeastOnce);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Follow_up_distinguishes_unassigned_chats_pending_delivery_and_review()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var chat = await db.WhatsAppConversations.SingleAsync();
        chat.AssignedUserId = null;
        chat.AttentionMode = WhatsAppAttentionMode.WaitingForHuman;
        chat.NeedsHumanResponse = true;
        var message = new WhatsAppMessage { ConversationId = chat.Id, Timestamp = _clock.UtcNow,
            Direction = WhatsAppMessageDirection.Outbound, Status = WhatsAppMessageStatus.Sent };
        var review = new WhatsAppWebhookEvent { EventType = "manual_operation", ProcessingState = "review" };
        db.AddRange(message, review);
        await db.SaveChangesAsync();
        Assert.Equal($"1/operation/{review.Id}", await WhatsAppProcessingMaintenance.DelaysAsync(db, _clock.UtcNow, default));
        var later = _clock.UtcNow.AddMinutes(6);
        var alerts = await WhatsAppProcessingMaintenance.DelaysAsync(db, later, default);
        Assert.Contains($"1/unassigned/{chat.Id}", alerts);
        Assert.Contains($"1/unconfirmed/{message.Id}", alerts);
        chat.AssignedUserId = 7;
        message.Status = WhatsAppMessageStatus.Delivered;
        review.ProcessingState = "completed";
        await db.SaveChangesAsync();
        Assert.Empty(await WhatsAppProcessingMaintenance.DelaysAsync(db, later, default));
    }

    private async Task SeedManualAsync(ApplicationDbContext db)
    {
        db.Branches.AddRange(new Branch { Id = 1, Name = "Santander", Address = "-", Phone1 = "3000000000" },
            new Branch { Id = 2, Name = "Preparación remota", Address = "-", Phone1 = "3000000002" });
        db.Users.Add(new User { Id = 7, BranchId = 1, Role = UserRole.Cashier, Name = "Asesor", Email = "worker@example.invalid" });
        db.WhatsAppChannelSettings.Add(new WhatsAppChannelSetting { Id = 1, PhoneNumberId = "central", AccessToken = "local-token", IsActive = true, IsVerified = true });
        db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 11, BranchId = 1, OperationalBranchId = 1,
            ChannelSettingId = 1, AssignedUserId = 7, PhoneNumber = "573000000001", AttentionMode = WhatsAppAttentionMode.Human,
            AttentionModeUpdatedAt = _clock.UtcNow, LastCustomerMessageAt = _clock.UtcNow });
        db.Orders.Add(new Order { Id = 91, BranchId = 2, OriginBranchId = 1, TakenById = 7,
            WhatsAppConversationId = 11, Type = OrderType.Onsite, Status = OrderStatus.Taken });
        await db.SaveChangesAsync();
    }

    private (WhatsAppManualWorkQueue Queue, Mock<IWhatsAppCloudClient> Cloud, Mock<IFirebaseGcsStorage> Storage, IHttpContextAccessor Http) ManualQueue(ApplicationDbContext db, string role = "cashier", bool buttons = false)
    {
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        http.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "7"),
            new Claim(ClaimTypes.Role, role), new Claim("branch_id", "1"), new Claim("tenant_id", "1") }, "test"));
        http.HttpContext.Request.Scheme = "https";
        http.HttpContext.Request.Host = new HostString("test.invalid");
        http.HttpContext.Request.Headers["X-WhatsApp-Request-Id"] = Guid.NewGuid().ToString();
        var current = new CurrentUserService(http);
        var branch = new BranchContextService(http, current, db, _tenant);
        var cloud = new Mock<IWhatsAppCloudClient>();
        cloud.Setup(x => x.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudSendResult(true, "wamid.manual", null));
        var notifications = Mock.Of<IWhatsAppNotificationService>();
        var storage = new Mock<IFirebaseGcsStorage>();
        var attention = new WhatsAppAttentionService();
        var processor = new WhatsAppWebhookProcessor(db, _clock, cloud.Object, notifications, storage.Object,
            Options.Create(new FirebaseStorageOptions()), Options.Create(new WhatsAppAiOrchestratorOptions()),
            NullLogger<WhatsAppWebhookProcessor>.Instance, attention, new WhatsAppAiWorkQueue(),
            Mock.Of<IWhatsAppAutomaticMessageSender>(), Mock.Of<IBranchBusinessHoursService>(), null!, null!, _tenant);
        var operations = new WhatsAppManualOperations(db, current, branch, _clock, cloud.Object, notifications,
            Options.Create(new WhatsAppCloudOptions { ReservationConfirmationButtonsEnabled = buttons }), NullLogger<WhatsAppController>.Instance, attention, null!, processor, _tenant,
            processing: Options.Create(new WhatsAppProcessingOptions { Mode = "External" }));
        return (new WhatsAppManualWorkQueue(db, current, branch, _tenant, _protector, _clock, operations,
            storage.Object, http, NullLogger<WhatsAppManualWorkQueue>.Instance, Store(db), Options.Create(new WhatsAppProcessingOptions { QueuedTextLineIds = [42], QueuedMediaLineIds = [42], RecoveryMediaKinds = ["audio"] })), cloud, storage, http);
    }
}

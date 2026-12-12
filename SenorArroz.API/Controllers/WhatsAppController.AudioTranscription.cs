using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Services;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    [HttpPost("conversations/{conversationId:int}/messages/{messageId:int}/audio-transcription")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> QueueAudioTranscription(int conversationId, int messageId,
        [FromServices] IAiApiKeyProvider keys, CancellationToken ct)
    {
        var conversation = await _db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == conversationId, ct);
        if (conversation is null) return NotFound();
        if (!await CanAccessConversationAsync(conversation, ct) || !WhatsAppAttentionService.CanWrite(conversation, _currentUser.Id))
            return Forbid();
        var query = _db.WhatsAppMessages.Where(x => x.ConversationId == conversationId && x.Id == messageId);
        var message = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (message is null || message.HiddenAt.HasValue) return NotFound();
        if (!WhatsAppAudioTranscriptionWorker.CanTranscribe(message))
            return BadRequest(ApiResponse<object>.ErrorResponse("Este audio no está disponible para transcribir."));
        if (keys.GetApiKey("openai") is null)
            return StatusCode(503, ApiResponse<object>.ErrorResponse("La transcripción de audios no está configurada."));

        var now = _clock.UtcNow;
        await query.Where(x => x.HiddenAt == null && (x.AudioTranscriptionStatus == null || x.AudioTranscriptionStatus == WhatsAppAudioTranscriptionWorker.Failed))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AudioTranscriptionStatus, WhatsAppAudioTranscriptionWorker.Pending)
                .SetProperty(x => x.AudioTranscriptionAttempts, 0)
                .SetProperty(x => x.AudioTranscriptionNextAt, now), ct);
        var updated = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (updated is null || updated.HiddenAt.HasValue) return NotFound();
        return Ok(ApiResponse<WhatsAppMessageDto>.SuccessResponse(ToMessageDto(updated)));
    }
}

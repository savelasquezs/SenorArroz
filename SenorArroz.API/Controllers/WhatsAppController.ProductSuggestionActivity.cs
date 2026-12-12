using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SenorArroz.Application.Features.WhatsApp.DTOs;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    [HttpPost("conversations/{conversationId:int}/product-suggestions/activity")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> RecordProductSuggestionActivity(int conversationId,
        [FromBody] WhatsAppProductSuggestionActivityRequest request, CancellationToken ct)
    {
        if (request.Action is not ("shown" or "added" or "options_sent" or "reply_prepared" or "reply_sent" or "reply_edited")
            || request.SuggestionIds is not { Length: > 0 and <= 100 }
            || request.SuggestionIds.Any(id => id is not { Length: 64 } || !id.All(Uri.IsHexDigit))) return BadRequest();
        var conversation = await _db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == conversationId, ct);
        if (conversation is null) return NotFound();
        if (!await CanAccessConversationAsync(conversation, ct)) return Forbid();
        if (!_db.Database.IsNpgsql()) return NoContent();

        var action = request.Action;
        var ids = request.SuggestionIds;
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.whatsapp_product_suggestion_audit
            SET shown_at = CASE WHEN {action} = 'shown' THEN COALESCE(shown_at, now()) ELSE shown_at END,
                added_at = CASE WHEN {action} = 'added' THEN COALESCE(added_at, now()) ELSE added_at END,
                options_sent_at = CASE WHEN {action} = 'options_sent' THEN COALESCE(options_sent_at, now()) ELSE options_sent_at END,
                reply_prepared_at = CASE WHEN {action} = 'reply_prepared' THEN COALESCE(reply_prepared_at, now()) ELSE reply_prepared_at END,
                reply_sent_at = CASE WHEN {action} = 'reply_sent' THEN COALESCE(reply_sent_at, now()) ELSE reply_sent_at END,
                reply_edited_at = CASE WHEN {action} = 'reply_edited' THEN COALESCE(reply_edited_at, now()) ELSE reply_edited_at END
            WHERE tenant_id = {TenantId} AND conversation_id = {conversationId} AND suggestion_id = ANY({ids})
              AND CASE {action}
                  WHEN 'shown' THEN shown_at IS NULL
                  WHEN 'added' THEN kind = 'add' AND added_at IS NULL
                  WHEN 'options_sent' THEN kind = 'choices' AND options_sent_at IS NULL
                  WHEN 'reply_prepared' THEN kind IN ('clarify', 'reply', 'choices')
                      AND reply_prepared_at IS NULL
                  WHEN 'reply_sent' THEN kind IN ('clarify', 'reply') AND reply_sent_at IS NULL
                  WHEN 'reply_edited' THEN kind IN ('clarify', 'reply') AND reply_edited_at IS NULL
              END
            """, ct);
        return NoContent();
    }

    private async Task<WhatsAppMessageProductSuggestionsDto[]> RecordProductSuggestionsAsync(
        int conversationId, int branchId, WhatsAppMessageProductSuggestionsDto[] messages, int[] superseded,
        CancellationToken ct)
    {
        if (!_db.Database.IsNpgsql()) return messages;
        var withIds = messages.Select(m => m with
        {
            Suggestions = m.Suggestions.Select(s =>
            {
                var source = new { conversationId, branchId, m.MessageId, s.Kind, s.ProductId, s.Quantity, s.UnitPrice,
                    s.Reply, s.ChoiceGroupId, s.ChoiceIndex, s.ChoiceOptions };
                var bytes = s.ReservationSchedule is { } schedule
                    ? JsonSerializer.SerializeToUtf8Bytes(new { source, schedule })
                    : JsonSerializer.SerializeToUtf8Bytes(source);
                return s with { AuditId = Convert.ToHexString(SHA256.HashData(bytes)) };
            }).ToArray()
        }).ToArray();
        var rows = withIds.SelectMany(m => m.Suggestions.Select(s => new
        {
            suggestion_id = s.AuditId,
            message_id = m.MessageId,
            kind = s.Kind,
            product_id = s.ProductId,
            choice_group_id = s.ChoiceGroupId,
            choice_index = s.ChoiceIndex,
            quantity = s.Quantity,
            unit_price = s.UnitPrice,
            availability = s.Kind is not ("add" or "choices") ? "not_applicable"
                : branchId <= 0 ? "no_branch" : s.Available ? "available" : "unavailable"
        })).ToArray();
        if (rows.Length == 0 && superseded.Length == 0) return withIds;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            var json = JsonSerializer.Serialize(rows);
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH obsolete AS (
                    UPDATE public.whatsapp_product_suggestion_audit SET superseded_at = now()
                    WHERE tenant_id = {TenantId} AND conversation_id = {conversationId}
                      AND message_id = ANY({superseded}) AND superseded_at IS NULL
                )
                INSERT INTO public.whatsapp_product_suggestion_audit
                    (tenant_id, conversation_id, branch_id, suggestion_id, message_id, kind,
                     product_id, choice_group_id, choice_index, quantity, unit_price, availability, blocked_at)
                SELECT {TenantId}, {conversationId}, {branchId}, suggestion_id, message_id, kind,
                       product_id, choice_group_id, choice_index, quantity, unit_price, availability,
                       CASE WHEN availability IN ('no_branch', 'unavailable') THEN now() END
                FROM jsonb_to_recordset({json}::jsonb) AS incoming(
                    suggestion_id text, message_id integer, kind text, product_id integer,
                    choice_group_id integer, choice_index integer, quantity integer, unit_price integer, availability text)
                ON CONFLICT (tenant_id, suggestion_id) DO UPDATE
                SET availability = EXCLUDED.availability,
                    blocked_at = COALESCE(whatsapp_product_suggestion_audit.blocked_at, EXCLUDED.blocked_at)
                WHERE whatsapp_product_suggestion_audit.availability IS DISTINCT FROM EXCLUDED.availability
                """, budget.Token);
            return withIds;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("WhatsApp product suggestion audit unavailable. ErrorType={ErrorType}", error.GetType().Name);
            return messages;
        }
    }
}

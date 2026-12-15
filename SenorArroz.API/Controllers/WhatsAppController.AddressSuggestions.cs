using System.Data;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Services;
using SenorArroz.Infrastructure.Helpers;
using SenorArroz.Infrastructure.Services;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    private const string AddressUnitKind = @"apartamento|apto\.?|apart\.?|piso|torre|bloque|interior";
    private static readonly Regex AddressUnits = new(
        $@"\b(?<kind>{AddressUnitKind})\s*(?:es\s+(?:el\s+)?|n[úu]mero\s+|nro\.?\s*)?[:#-]?\s*(?<value>\d+[a-z]?|[a-z]\d+|[a-z]\b|primer[oa]?\b|segund[oa]\b|tercer[oa]?\b|cuart[oa]\b|quint[oa]\b)|\b(?<value>primer[oa]?|segund[oa]|tercer[oa]?|cuart[oa]|quint[oa]|\d+\s*[°º])\s+(?<kind>piso)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AddressStreet = new(
        @"\b(?:cl|kr|av|dg|diagonal|transversal|tv)\s+\d+[a-z]?(?:\s+(?:bis|sur|norte))?\s+\d+[a-z]?(?:\s+(?:bis|sur|norte))?\s+\d+[a-z]?\b");
    private static readonly Regex AddressLeadIn = new(
        @"^(?:(?:para|es|en|es en|a|direccion|la direccion es|la direccion|mi direccion es|mi direccion|queda en|envialo a|envia a|mandalo a|domicilio a) )?$");
    private static readonly Regex AddressCorrection = new(
        @"(?:^\s*no\b(?![.°º#]?\s*\d)|\b(?:no\s+es|no\s+era|anterior|equivoqu[eé]|corrijo|otra\s+direcci[oó]n|en\s+vez|cambia)\b)");

    [HttpPost("conversations/{conversationId:int}/commercial-draft/address-suggestions")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    public async Task<IActionResult> ResolveDraftAddress(int conversationId, [FromBody] WhatsAppDraftAddressRequest request, CancellationToken ct)
    {
        if (request.ComplementMessageId.HasValue && (string.IsNullOrWhiteSpace(request.Complement) || request.Complement.Length > 150
            || AddressStreet.IsMatch(CustomerAddressResolutionService.NormalizeAddress(request.Complement))))
            return BadRequest(ApiResponse<object>.ErrorResponse("Escribe el complemento de la dirección en máximo 150 caracteres."));

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        var empty = new WhatsAppDraftAddressSuggestion(null, false, null, null);
        IActionResult Done(WhatsAppDraftAddressSuggestion suggestion) => Ok(ApiResponse<WhatsAppDraftAddressSuggestion>.SuccessResponse(suggestion));
        IActionResult Stale() => Conflict(ApiResponse<object>.ErrorResponse("La dirección o el pedido cambiaron. Revisa la sugerencia antes de guardar."));
        IActionResult NoMatch() => request.ComplementMessageId.HasValue ? Stale() : Done(empty);
        try
        {
            await WhatsAppAssistance.LockAsync(_db, TenantId, ct);
            await WhatsAppCommercialDraft.LockAsync(_db, TenantId, conversationId, ct);
            var conversation = await _db.WhatsAppConversations.SingleOrDefaultAsync(x => x.Id == conversationId, ct);
            if (conversation is null) return NotFound();
            if (!await CanAccessConversationAsync(conversation, ct)) return Forbid();
            if (!WhatsAppAttentionService.CanWrite(conversation, _currentUser.Id) || conversation.AttentionRevision != request.AttentionVersion)
                return Stale();
            var session = await _db.WhatsAppCommerceSessions.Where(x => x.ConversationId == conversationId)
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            if (session is not { Status: "active", OrderId: null, CheckoutId: null }) return NoMatch();
            if (session.Id != request.SessionId || session.Version != request.ExpectedVersion) return Stale();
            var order = WhatsAppCommercialDraft.Read(session, conversation);
            if (order.Type != OrderType.Delivery || conversation.CustomerId is not int customerId || order.CustomerId != customerId || order.BranchId <= 0)
                return NoMatch();
            var route = await WhatsAppAssistance.ResolveAsync(_db, conversation, _branchContext.EffectiveBranchId ?? _currentUser.BranchId,
                order.WhatsAppAssistanceSourceBranchId, ct);
            if (route is not null && route.DispatchBranchId != order.BranchId) return Stale();

            var since = _clock.UtcNow.AddHours(-24);
            var previousCompletion = await _db.WhatsAppCommerceSessions.Where(x => x.ConversationId == conversationId
                && x.Id < session.Id && x.OrderId != null).MaxAsync(x => x.CompletedAt, ct);
            if (previousCompletion > since) since = previousCompletion.Value;
            var messages = await _db.WhatsAppMessages.AsNoTracking().Where(x => x.ConversationId == conversationId
                && x.Direction == WhatsAppMessageDirection.Inbound && (x.Type == WhatsAppMessageType.Text
                    || x.Type == WhatsAppMessageType.Audio && x.AudioTranscriptionStatus == WhatsAppAudioTranscriptionWorker.Completed
                    && x.AudioTranscription != null)
                && !x.IsHistorical && x.HiddenAt == null && x.Timestamp >= since)
                .OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id)
                .Select(x => new { x.Id, TextBody = x.Type == WhatsAppMessageType.Audio ? x.AudioTranscription ?? "" : x.TextBody })
                .Take(25).ToArrayAsync(ct);

            var addressMessage = messages.FirstOrDefault(x => AddressStreet.IsMatch(CustomerAddressResolutionService.NormalizeAddress(x.TextBody)));
            if (addressMessage is null) return NoMatch();
            var street = ParseIncomingStreet(addressMessage.TextBody);
            if (street is null) return NoMatch();
            var unitText = AddressUnits.Match(addressMessage.TextBody) is { Success: true } unit
                ? addressMessage.TextBody[unit.Index..] : "";
            var newer = messages.TakeWhile(x => x.Id != addressMessage.Id).ToArray();
            if (newer.Any(x => AddressCorrection.IsMatch(x.TextBody.ToLowerInvariant()) &&
                Regex.IsMatch(x.TextBody, @"\b(?:direcci[oó]n|piso|apto|apartamento|torre|bloque)\b", RegexOptions.IgnoreCase)))
                return NoMatch();
            var complement = newer.Select(x => (x.Id, Text: IncomingComplement(x.TextBody))).FirstOrDefault(x => x.Text is not null);
            var incomingUnits = Units($"{unitText}, {complement.Text}");
            if (complement.Text is null && incomingUnits.Count > 0)
                complement = (addressMessage.Id, IncomingComplement(unitText));

            var addresses = await _db.Addresses.Where(x => x.CustomerId == customerId && x.Customer.Active).ToArrayAsync(ct);
            var matchingStreets = addresses.Where(address => MatchesSavedStreet(address.AddressText, street)
                || MatchesSavedStreet(address.OriginalAddressText, street)).Select(address => (Address: address, Units: SavedUnits(address))).ToArray();
            var exact = matchingStreets.Where(x => x.Units.Count == incomingUnits.Count && AddressUnitsMatch(incomingUnits, x.Units)).ToArray();
            var matches = exact.Length > 0 ? exact : matchingStreets.Where(x => order.AddressId == x.Address.Id
                || AddressUnitsMatch(incomingUnits, x.Units)).ToArray();
            if (matches.Length != 1) return NoMatch();
            var (selected, savedUnits) = matches[0];
            if (order.AddressId is int selectedId && selectedId != selected.Id) return NoMatch();
            var coverage = await WhatsAppAssistance.CoveredAddresses(_db, TenantId, route?.SourceBranchId ?? order.BranchId)
                .SingleOrDefaultAsync(x => x.AddressId == selected.Id, ct);
            if (coverage is null) return NoMatch();

            var state = JsonNode.Parse(session.StateJson) as JsonObject ?? new();
            if (state["advisorAddressComplement"] is JsonObject acknowledged
                && (int?)acknowledged["addressId"] == selected.Id
                && (int?)acknowledged["messageId"] == complement.Id) complement = default;
            var proposedUnits = Units(complement.Text);
            if (proposedUnits.All(entry => savedUnits.GetValueOrDefault(entry.Key) == entry.Value)) complement = default;

            var update = order.AddressId != selected.Id || order.DeliveryFee != coverage.DeliveryFee;
            if (request.ComplementMessageId is int sourceId)
            {
                if (complement.Text is null || complement.Id != sourceId || order.AddressId != selected.Id) return Stale();
                selected.AdditionalInfo = MergeAddressComplement(selected.AdditionalInfo, request.Complement!.Trim());
                if (selected.AdditionalInfo.Length > 150)
                    return BadRequest(ApiResponse<object>.ErrorResponse("La información adicional de esta dirección supera los 150 caracteres."));
                selected.UpdatedAt = _clock.UtcNow;
                state["advisorAddressComplement"] = new JsonObject { ["addressId"] = selected.Id, ["messageId"] = sourceId };
                session.StateJson = state.ToJsonString(WhatsAppCommercialDraft.JsonOptions);
                savedUnits = SavedUnits(selected);
                complement = default;
                update = true;
            }

            WhatsAppCommercialDraftDto? draft = null;
            if (update)
            {
                order.AddressId = selected.Id;
                order.DeliveryFee = coverage.DeliveryFee;
                WhatsAppCommercialDraft.Write(session, order);
                if (session.EditorJson is not null && JsonNode.Parse(session.EditorJson) is JsonObject editor)
                {
                    editor["addressId"] = selected.Id;
                    editor["addressDescription"] = selected.AddressText;
                    editor["addressAdditionalInfo"] = selected.AdditionalInfo;
                    editor["deliveryFee"] = coverage.DeliveryFee;
                    session.EditorJson = editor.ToJsonString(WhatsAppCommercialDraft.JsonOptions);
                }
                session.Version++;
                session.UpdatedAt = _clock.UtcNow;
                await _db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                draft = await CommercialDtoAsync(session, conversation, ct);
            }

            return Done(new(draft, complement.Text is null && !savedUnits.ContainsKey("piso") && !savedUnits.ContainsKey("apartamento"),
                complement.Text, complement.Text is null ? null : complement.Id, complement.Text is null ? addressMessage.Id : complement.Id));
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || PostgresExceptionHelper.IsTransactionConflict(ex))
        {
            return Stale();
        }
    }

    private static string? ParseIncomingStreet(string text)
    {
        var normalized = CustomerAddressResolutionService.NormalizeAddress(AddressUnits.Replace(text, " "));
        var street = AddressStreet.Match(normalized);
        return street.Success && AddressLeadIn.IsMatch(normalized[..street.Index])
            && !AddressCorrection.IsMatch(text.ToLowerInvariant()) ? normalized[street.Index..] : null;
    }

    private static bool MatchesSavedStreet(string? text, string incoming)
    {
        if (text is null) return false;
        var normalized = CustomerAddressResolutionService.NormalizeAddress(AddressUnits.Replace(text, " "));
        var street = AddressStreet.Match(normalized);
        return street.Success && (street.Value == incoming || normalized[street.Index..] == incoming);
    }

    private static Dictionary<string, string> SavedUnits(Address address) =>
        Units($"{address.AddressText}, {address.OriginalAddressText}, {address.AdditionalInfo}, {address.Instructions}");

    private static bool AddressUnitsMatch(Dictionary<string, string> incoming, Dictionary<string, string> saved) =>
        saved.All(entry => incoming.GetValueOrDefault(entry.Key) == entry.Value);

    private static string? IncomingComplement(string text)
    {
        if (text.Length > 150 || AddressCorrection.IsMatch(text.ToLowerInvariant())) return null;
        var matches = AddressUnits.Matches(text);
        var rest = CustomerAddressResolutionService.NormalizeAddress(AddressUnits.Replace(text, " "));
        if (matches.Count == 0 || !Regex.IsMatch(rest, @"^(?:(?:es|en|el|la|un|una|del|de|y|gracias|por|favor)\s*)*$")) return null;
        return string.Join(", ", matches.Select(x => x.Value));
    }

    private static Dictionary<string, string> Units(string? text) =>
        AddressUnits.Matches(text ?? "").GroupBy(UnitKind).ToDictionary(x => x.Key, x =>
        {
            var value = x.Last().Groups["value"].Value.ToLowerInvariant().TrimEnd(' ', '°', 'º');
            return value switch
            {
                "primer" or "primero" or "primera" => "1",
                "segundo" or "segunda" => "2",
                "tercer" or "tercero" or "tercera" => "3",
                "cuarto" or "cuarta" => "4",
                "quinto" or "quinta" => "5",
                _ => value
            };
        });

    private static string UnitKind(Match match)
    {
        var name = match.Groups["kind"].Value.ToLowerInvariant();
        return name.StartsWith("ap", StringComparison.Ordinal) ? "apartamento" : name;
    }

    private static string MergeAddressComplement(string? previous, string complement)
    {
        var updated = Units(complement);
        var rest = AddressUnits.Replace(previous ?? "", match => updated.ContainsKey(UnitKind(match)) ? "" : match.Value);
        var kept = Regex.Replace(rest, @"(?:\s*[,;·]\s*){2,}", ", ").Trim(' ', ',', ';', '·', '-');
        if (kept.Length == 0) return complement;
        if (kept.Contains(complement, StringComparison.OrdinalIgnoreCase)) return kept;
        return $"{kept}, {complement}";
    }
}

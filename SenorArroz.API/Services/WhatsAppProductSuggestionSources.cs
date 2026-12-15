using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Services;

internal static class WhatsAppProductSuggestionSources
{
    private const int Neighbors = 4;
    private const int WindowMinutes = 10;

    public static IQueryable<Product> PublicCatalog(IApplicationDbContext db) => db.Products.AsNoTracking()
        .Where(p => p.Active && StorefrontCommerceService.PublicRoles.Contains(p.Category.StorefrontRole));

    internal sealed record Source(int Id, DateTime Timestamp, string Text, bool CanSuggest, string? CartPayload)
    {
        public bool Superseded { get; init; }
        public bool CanAsk { get; init; }
        public bool IsAudio { get; init; }
        public string? ChoicePayload { get; init; }
        public WhatsAppOrderSuggestionIntent.Intent? OrderIntent { get; init; }
    }

    public static async Task<Dictionary<int, Source>> ReadAsync(IApplicationDbContext db, int conversationId,
        int[] ids, IReadOnlyList<WhatsAppProductSuggestions.CatalogProduct> catalog, CancellationToken ct)
    {
        var timeline = db.WhatsAppMessages.AsNoTracking().Where(m => m.ConversationId == conversationId && !m.Conversation.IsSupplier)
            .Select(m => new
            {
                m.Id,
                m.Timestamp,
                Text = m.Type == WhatsAppMessageType.Audio ? m.AudioTranscription ?? "" : m.TextBody,
                IsAudio = m.Type == WhatsAppMessageType.Audio,
                CanSuggest = m.Direction == WhatsAppMessageDirection.Inbound
                    && (m.Type == WhatsAppMessageType.Text || m.Type == WhatsAppMessageType.Audio
                        && m.AudioTranscriptionStatus == WhatsAppAudioTranscriptionWorker.Completed && m.AudioTranscription != null)
                    && !m.IsHistorical && m.HiddenAt == null && m.AiProcessingError != WhatsAppCommercialDraft.ProductApplied
                    && m.AiProcessingError != "order_product_unavailable",
                CanAsk = m.Direction == WhatsAppMessageDirection.Outbound && m.Type == WhatsAppMessageType.Text
                    && !m.IsHistorical && m.HiddenAt == null && m.Status != WhatsAppMessageStatus.Failed,
                ChoicePayload = m.Direction == WhatsAppMessageDirection.Outbound && m.AgentDispatchKey != null ? m.RawPayload : null,
                CartPayload = m.AiProcessingError == WhatsAppCatalogCart.ManualReview ? m.RawPayload : null
            });
        var wanted = timeline.Where(m => ids.Contains(m.Id) && m.CanSuggest);
        var sources = await wanted.OrderBy(m => m.Timestamp).ThenBy(m => m.Id).ToListAsync(ct);
        if (sources.Count == 0) return [];

        var earliest = DateTime.SpecifyKind(DateTime.MinValue.AddMinutes(WindowMinutes), DateTimeKind.Utc);
        var latest = DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-WindowMinutes), DateTimeKind.Utc);
        var contextual = wanted.Where(m => m.Timestamp >= earliest && m.Timestamp <= latest && m.CartPayload == null);
        var before = await contextual.SelectMany(anchor => timeline.Where(m => m.Timestamp >= anchor.Timestamp.AddMinutes(-WindowMinutes)
                && (m.Timestamp < anchor.Timestamp || m.Timestamp == anchor.Timestamp && m.Id < anchor.Id))
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).Take(Neighbors),
            (anchor, message) => new { anchor.Id, Message = message }).ToListAsync(ct);
        var after = await contextual.SelectMany(anchor => timeline.Where(m => m.Timestamp <= anchor.Timestamp.AddMinutes(WindowMinutes)
                && (m.Timestamp > anchor.Timestamp || m.Timestamp == anchor.Timestamp && m.Id > anchor.Id))
            .OrderBy(m => m.Timestamp).ThenBy(m => m.Id).Take(Neighbors),
            (anchor, message) => new { anchor.Id, Message = message }).ToListAsync(ct);

        var nearby = before.Concat(after).ToLookup(r => r.Id,
            r => new Source(r.Message.Id, r.Message.Timestamp, r.Message.Text, r.Message.CanSuggest, r.Message.CartPayload)
                { CanAsk = r.Message.CanAsk, IsAudio = r.Message.IsAudio, ChoicePayload = r.Message.ChoicePayload });
        return sources.ToDictionary(m => m.Id,
            m => Resolve(new Source(m.Id, m.Timestamp, m.Text, m.CanSuggest, m.CartPayload) { IsAudio = m.IsAudio }, nearby[m.Id], catalog));
    }

    internal static Source Resolve(Source anchor, IEnumerable<Source> neighbors,
        IReadOnlyList<WhatsAppProductSuggestions.CatalogProduct> catalog)
    {
        if (anchor.CartPayload is not null) return anchor;
        var ordered = neighbors.Append(anchor).OrderBy(m => m.Timestamp).ThenBy(m => m.Id).ToArray();
        var index = Array.FindIndex(ordered, m => m.Id == anchor.Id);
        var previousInbound = ordered.Take(index).Reverse().Where(m => m.CanSuggest && !string.IsNullOrWhiteSpace(m.Text)).Take(2).ToArray();
        var previousQuestion = index > 0 && ordered[index - 1].CanAsk ? ordered[index - 1].Text : null;
        if (WhatsAppOrderSuggestionIntent.Find(anchor.Text, anchor.Timestamp,
            previousInbound.ElementAtOrDefault(0)?.Text, previousInbound.ElementAtOrDefault(1)?.Text, previousQuestion) is { } intent)
        {
            if (intent.IsScheduleChange && index + 1 < ordered.Length && ordered[index + 1] is { CanSuggest: true } nextMessage
                && WhatsAppOrderSuggestionIntent.Find(nextMessage.Text, nextMessage.Timestamp, anchor.Text) is { IsScheduleChange: true })
                return anchor with { Text = "", Superseded = true };
            return anchor with { Text = intent.ProductText, OrderIntent = intent };
        }

        if (index > 0 && ordered[index - 1] is { CanAsk: true } offer)
        {
            var previous = index > 1 && ordered[index - 2] is { CanSuggest: true } inbound ? inbound.Text : null;
            var completed = WhatsAppProductSuggestions.CompleteFromOffer(anchor.Text, offer.Text, previous, catalog,
                ChoiceQuantity(offer.ChoicePayload));
            if (completed is not null) anchor = ordered[index] = anchor with { Text = completed };
        }
        var current = ordered[0];
        var start = current.Timestamp;
        var crossedQuestion = false;
        var riceQuestion = false;
        for (var i = 1; i < ordered.Length; i++)
        {
            var next = ordered[i];
            if (!crossedQuestion && current.CanSuggest && next.CanAsk && i + 1 < ordered.Length)
            {
                var response = ordered[i + 1];
                if (response.CanSuggest)
                {
                    riceQuestion = WhatsAppProductSuggestions.IsRiceClarification(next.Text);
                    if (riceQuestion || WhatsAppProductSuggestions.IsRiceFamilyQuestion(next.Text, response.Text, catalog)
                        || WhatsAppProductSuggestions.IsVariantContinuation(current.Text, next.Text, response.Text, catalog))
                    {
                        crossedQuestion = true;
                        continue;
                    }
                }
                else if (response.CanAsk && i + 2 < ordered.Length && ordered[i + 2].CanSuggest
                    && WhatsAppProductSuggestions.IsGreetingOnly(next.Text)
                    && WhatsAppProductSuggestions.IsRiceClarification(response.Text))
                {
                    crossedQuestion = riceQuestion = true;
                    i++;
                    continue;
                }
            }
            var elapsed = next.Timestamp - start;
            var merged = current.CanSuggest && next.CanSuggest && current.CartPayload is null && next.CartPayload is null
                && elapsed <= TimeSpan.FromMinutes(WindowMinutes)
                ? WhatsAppProductSuggestions.CompleteRice(current.Text, next.Text, catalog,
                    allowPrice: (!crossedQuestion || riceQuestion) && elapsed <= TimeSpan.FromMinutes(3))
                : null;
            if (merged is not null)
            {
                var target = current.IsAudio && !next.IsAudio ? current : next;
                if ((current.Id == anchor.Id || next.Id == anchor.Id) && target.Id != anchor.Id)
                    return anchor with { Text = "", Superseded = true };
                current = target with { Text = merged };
            }
            else
            {
                if (current.Id == anchor.Id) return current;
                current = next;
                start = next.Timestamp;
            }
            crossedQuestion = false;
            riceQuestion = false;
        }
        return current.Id == anchor.Id ? current : anchor;
    }

    private static int? ChoiceQuantity(string? payload)
    {
        if (payload is null) return null;
        try
        {
            using var json = JsonDocument.Parse(payload);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("productGroupId", out _)
                && json.RootElement.TryGetProperty("quantity", out var quantity) && quantity.ValueKind == JsonValueKind.Number
                && quantity.TryGetInt32(out var count) ? count : null;
        }
        catch (JsonException) { return null; }
    }
}

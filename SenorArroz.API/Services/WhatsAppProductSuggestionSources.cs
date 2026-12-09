using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Services;

internal static class WhatsAppProductSuggestionSources
{
    private const int Neighbors = 2;
    private const int WindowMinutes = 3;

    public static IQueryable<Product> PublicCatalog(IApplicationDbContext db) => db.Products.AsNoTracking()
        .Where(p => p.Active && StorefrontCommerceService.PublicRoles.Contains(p.Category.StorefrontRole));

    internal sealed record Source(int Id, DateTime Timestamp, string Text, bool CanSuggest, string? CartPayload)
    {
        public bool Superseded { get; init; }
    }

    public static async Task<Dictionary<int, Source>> ReadAsync(IApplicationDbContext db, int conversationId,
        int[] ids, IReadOnlyList<WhatsAppProductSuggestions.CatalogProduct> catalog, CancellationToken ct)
    {
        var timeline = db.WhatsAppMessages.AsNoTracking().Where(m => m.ConversationId == conversationId)
            .Select(m => new
            {
                m.Id,
                m.Timestamp,
                Text = m.TextBody,
                CanSuggest = m.Direction == WhatsAppMessageDirection.Inbound && m.Type == WhatsAppMessageType.Text
                    && !m.IsHistorical && m.HiddenAt == null && m.AiProcessingError != WhatsAppCommercialDraft.ProductApplied
                    && m.AiProcessingError != "order_product_unavailable",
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
            r => new Source(r.Message.Id, r.Message.Timestamp, r.Message.Text, r.Message.CanSuggest, r.Message.CartPayload));
        return sources.ToDictionary(m => m.Id,
            m => Resolve(new Source(m.Id, m.Timestamp, m.Text, m.CanSuggest, m.CartPayload), nearby[m.Id], catalog));
    }

    internal static Source Resolve(Source anchor, IEnumerable<Source> neighbors,
        IReadOnlyList<WhatsAppProductSuggestions.CatalogProduct> catalog)
    {
        if (anchor.CartPayload is not null) return anchor;
        var ordered = neighbors.Append(anchor).OrderBy(m => m.Timestamp).ThenBy(m => m.Id).ToArray();
        var current = ordered[0];
        var start = current.Timestamp;
        for (var i = 1; i < ordered.Length; i++)
        {
            var next = ordered[i];
            var merged = current.CanSuggest && next.CanSuggest && current.CartPayload is null && next.CartPayload is null
                && next.Timestamp - start <= TimeSpan.FromMinutes(WindowMinutes)
                ? WhatsAppProductSuggestions.CompleteRice(current.Text, next.Text, catalog)
                : null;
            if (merged is not null)
            {
                if (current.Id == anchor.Id) return anchor with { Text = "", Superseded = true };
                current = next with { Text = merged };
            }
            else
            {
                if (current.Id == anchor.Id) return current;
                current = next;
                start = next.Timestamp;
            }
        }
        return current.Id == anchor.Id ? current : anchor;
    }
}

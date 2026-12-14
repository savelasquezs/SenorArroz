using System.Linq.Expressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.Inventory.DTOs;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

public partial class WhatsAppController
{
    private const int ProductSuggestionBatchSize = 10;

    [HttpPost("conversations/{conversationId:int}/product-suggestions")]
    [Authorize(Roles = "Superadmin, Admin, Cashier")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> GetProductSuggestions(int conversationId, [FromBody] WhatsAppProductSuggestionsRequest request, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            return await GetProductSuggestionsCoreAsync(conversationId, request, budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            _logger.LogWarning("WhatsApp product suggestions interrupted. Reason=server_timeout TraceId={TraceId}", HttpContext.TraceIdentifier);
            return StatusCode(StatusCodes.Status504GatewayTimeout,
                ApiResponse<object>.ErrorResponse("Las sugerencias tardaron demasiado. Puedes agregar productos desde el catálogo."));
        }
    }

    private async Task<IActionResult> GetProductSuggestionsCoreAsync(int conversationId, WhatsAppProductSuggestionsRequest request, CancellationToken ct)
    {
        if (request.MessageIds is not { Length: > 0 and <= ProductSuggestionBatchSize } || request.MessageIds.Any(id => id <= 0))
            return BadRequest(ApiResponse<object>.ErrorResponse("Selecciona entre uno y diez mensajes."));

        var conversation = await _db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == conversationId, ct);
        if (conversation is null) return NotFound();
        if (!await CanAccessConversationAsync(conversation, ct)) return Forbid();
        var session = await _db.WhatsAppCommerceSessions.AsNoTracking().Where(x => x.ConversationId == conversationId)
            .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        var taken = await WhatsAppCommercialDraft.TakenOrder(_db, session, conversationId).AsNoTracking().SingleOrDefaultAsync(ct);
        var order = session is { Status: "active" } ? WhatsAppCommercialDraft.Read(session, conversation)
            : new CreateOrderDto { BranchId = taken?.BranchId ?? WhatsAppCommercialDraft.InitialBranch(conversation) };
        var (matches, superseded) = await MatchProductSuggestionsAsync(conversation, request.MessageIds, ct);
        var available = await ProductSuggestionAvailabilityAsync(
            matches.Values.SelectMany(list => list).SelectMany(m => m.Offer?.Products.Select(p => p.Id)
                ?? m.Prices?.Products.Select(p => p.Id)
                ?? (m.Product is not null ? [m.Product.Id] : Array.Empty<int>())), order.BranchId, ct);
        var quantities = order.OrderDetails.ToLookup(x => x.ProductId);
        var messages = matches.Select(pair => new WhatsAppMessageProductSuggestionsDto(pair.Key, pair.Value
            .Select((m, index) =>
            {
                if (m.Offer is { } offer)
                {
                    if (offer.GroupId is int groupId)
                    {
                        var availableProducts = offer.Products.Where(p => order.BranchId > 0 && CanAddSuggestedProduct(available, p.Id,
                            quantities[p.Id].Sum(x => (long)x.Quantity) + m.Quantity)).ToArray();
                        var question = WhatsAppProductSuggestions.ChoiceQuestion(offer, m.Quantity);
                        var options = question is not null || taken is not null ? availableProducts.Select(p =>
                            new WhatsAppProductSuggestionOptionDto(p.Id, offer.IsChicharronPair
                                ? WhatsAppProductSuggestions.ChoiceLabelWithPrice(WhatsAppProductSuggestions.ChicharronLabel(
                                    WhatsAppProductSuggestions.ChicharronPresentation(p)!.Value.WithChicharron), p.Price)
                                : offer.Question is not null
                                    ? WhatsAppProductSuggestions.ChoiceLabelWithPrice(WhatsAppProductSuggestions.PriceChoiceLabel(p.Name), p.Price)
                                : WhatsAppProductSuggestions.PriceChoiceLabel(p.Name))).ToArray() : null;
                        return new WhatsAppProductSuggestionDto("choices", offer.Products[0].Id, offer.Name, m.Quantity, offer.UnitPrice,
                            availableProducts.Length > 0, question, groupId, index, ChoiceOptions: options, KitchenNote: m.KitchenNote);
                    }
                    return new WhatsAppProductSuggestionDto("clarify", null, offer.Name, m.Quantity, null, false,
                        $"¿Qué presentación de {offer.Name} prefieres?");
                }
                var reply = m.Prices is { } prices
                    ? prices.Format(prices.Products.Where(p => order.BranchId > 0 && CanAddSuggestedProduct(available, p.Id, 1)))
                    : m.Reply;
                return new WhatsAppProductSuggestionDto(m.Clarification ? "clarify" : reply is not null || m.Schedule is not null ? "reply" : "add",
                    m.Product?.Id, m.Product?.Name ?? m.Label, m.Quantity, m.Product?.Price,
                    taken is null && m.Product is not null && order.BranchId > 0 && CanAddSuggestedProduct(available, m.Product.Id,
                        quantities[m.Product.Id].Sum(x => (long)x.Quantity) + m.Quantity), reply, KitchenNote: m.KitchenNote,
                    ReservationSchedule: m.Schedule);
            }).ToArray())).ToArray();
        messages = await RecordProductSuggestionsAsync(conversationId, order.BranchId, messages, superseded, ct);
        return Ok(ApiResponse<WhatsAppProductSuggestionsDto>.SuccessResponse(new(order.BranchId, messages)));
    }

    private async Task<(Dictionary<int, IReadOnlyList<WhatsAppProductSuggestions.Match>> Matches, int[] Superseded)> MatchProductSuggestionsAsync(
        WhatsAppConversation conversation, int[] ids, CancellationToken ct)
    {
        if (conversation.IsSupplier) return ([], ids);
        var catalog = await ReadProductSuggestionCatalogAsync(ct);
        var messages = await WhatsAppProductSuggestionSources.ReadAsync(_db, conversation.Id, ids, catalog, ct);
        var days = messages.Values.Select(m => m.OrderIntent?.ConfirmationDay).OfType<DateOnly>().Distinct().ToArray();
        var reservations = days.Length > 0 ? await ReadSuggestedReservationsAsync(conversation, days, ct) : [];
        var products = catalog.ToDictionary(p => p.Id);
        var matches = messages.Values.ToDictionary(m => m.Id, m =>
        {
            var selections = m.CartPayload is null ? WhatsAppProductSuggestions.Find(m.Text, catalog)
                : WhatsAppCatalogCart.Read(m.CartPayload) is { } cart ? MatchCatalogCart(cart, products) : [];
            if (m.OrderIntent is not { } intent) return selections;
            var suggestion = intent.ConfirmationDay is { } day && reservations.TryGetValue(day, out var reservation)
                ? reservation : intent.Suggestion;
            return suggestion.Schedule is { } schedule && schedule.PrepareAt < _clock.UtcNow
                ? [] : [.. selections, suggestion];
        });
        return (matches, messages.Values.Where(m => m.Superseded).Select(m => m.Id).ToArray());
    }

    private async Task<Dictionary<DateOnly, WhatsAppProductSuggestions.Match>> ReadSuggestedReservationsAsync(
        WhatsAppConversation conversation, DateOnly[] days, CancellationToken ct)
    {
        var customerId = await ResolveCommercialCustomerIdAsync(conversation, ct);
        var linkedIds = _db.WhatsAppCommerceSessions.Where(s => s.ConversationId == conversation.Id).Select(s => s.OrderId);
        var from = ColombiaTimeHelper.ConvertColombiaToUtc(days.Min().ToDateTime(TimeOnly.MinValue));
        var until = ColombiaTimeHelper.ConvertColombiaToUtc(days.Max().ToDateTime(TimeOnly.MaxValue));
        Expression<Func<CommercialOrderReservationState, bool>> matches = x =>
            x.IsPendingReservation && x.Order.ReservedFor >= from && x.Order.ReservedFor <= until
            && (x.Order.WhatsAppConversationId == conversation.Id || linkedIds.Contains(x.Order.Id)
                || (customerId != null && x.Order.CustomerId == customerId));
        var commercialOrders = await GetAccessibleCommercialOrdersAsync(matches, ct);
        var candidates = await CommercialOrderReservationStates(commercialOrders)
            .Where(matches)
            .Select(x => new { x.Order.Id, When = x.Order.ReservedFor!.Value }).ToListAsync(ct);
        var culture = System.Globalization.CultureInfo.GetCultureInfo("es-CO");
        return candidates.Select(x => new { x.Id, When = ColombiaTimeHelper.GetNowInColombiaFromUtc(DateTime.SpecifyKind(x.When, DateTimeKind.Utc)) })
            .GroupBy(x => DateOnly.FromDateTime(x.When)).Where(group => group.Count() == 1 && days.Contains(group.Key))
            .ToDictionary(group => group.Key, group =>
            {
                var reservation = group.Single();
                var date = reservation.When.ToString("d 'de' MMMM", culture);
                var time = reservation.When.ToString("h:mm tt", culture);
                return new WhatsAppProductSuggestions.Match(null, 0,
                    $"Tu reserva #{reservation.Id} está registrada para el {date} a las {time}.",
                    Label: $"Reserva #{reservation.Id} · {date} · {time}");
            });
    }

    private Task<List<WhatsAppProductSuggestions.CatalogProduct>> ReadProductSuggestionCatalogAsync(CancellationToken ct) =>
        WhatsAppProductSuggestions.Catalog(WhatsAppProductSuggestionSources.PublicCatalog(_db)).ToListAsync(ct);

    private IReadOnlyList<WhatsAppProductSuggestions.Match> MatchCatalogCart(WhatsAppCatalogCart cart,
        IReadOnlyDictionary<int, WhatsAppProductSuggestions.CatalogProduct> catalog)
        => cart.Items.Select(item => (Id: cart.ProductId(_whatsAppOptions, item), item.Quantity))
            .Where(item => item.Id.HasValue && catalog.ContainsKey(item.Id.Value))
            .GroupBy(item => item.Id!.Value, item => (long)item.Quantity)
            .Select(group => (group.Key, Quantity: group.Sum()))
            .Where(item => item.Quantity <= 999)
            .Select(item => new WhatsAppProductSuggestions.Match(catalog[item.Key], (int)item.Quantity, null))
            .ToArray();

    private async Task<IReadOnlyDictionary<int, ProductAvailabilityDto>?> ProductSuggestionAvailabilityAsync(
        IEnumerable<int> ids, int branchId, CancellationToken ct)
    {
        if (_inventory is null) return null;
        var products = ids.Distinct().ToArray();
        if (branchId <= 0 || products.Length == 0) return new Dictionary<int, ProductAvailabilityDto>();
        return (await _inventory.GetAvailabilityAsync(products, branchId, ct, true)).ToDictionary(x => x.ProductId);
    }

    private static bool CanAddSuggestedProduct(IReadOnlyDictionary<int, ProductAvailabilityDto>? availability, int productId, long total)
        => total is > 0 and <= int.MaxValue && (availability is null || availability.TryGetValue(productId, out var product)
            && product.Available && (!product.MaximumQuantity.HasValue || product.MaximumQuantity.Value >= total));

    private async Task ValidateProductSuggestionsAsync(WhatsAppConversation conversation, WhatsAppCommerceSession session, CreateOrderDto order, CancellationToken ct)
    {
        var selected = order.OrderDetails.Where(i => i.WhatsAppSuggestionMessageId.HasValue).ToArray();
        if (selected.Length == 0) return;
        if (selected.GroupBy(i => (i.WhatsAppSuggestionMessageId, i.ProductId)).Any(group => group.Count() > 1))
            throw new BusinessException("Una sugerencia solo se puede agregar una vez al borrador.");

        var previous = WhatsAppCommercialDraft.Read(session).OrderDetails
            .Where(i => i.WhatsAppSuggestionMessageId.HasValue).Select(i => (i.WhatsAppSuggestionMessageId, i.ProductId)).ToHashSet();
        var additions = selected.Where(i => !previous.Contains((i.WhatsAppSuggestionMessageId, i.ProductId))).ToArray();
        if (additions.Length == 0) return;
        if (order.BranchId <= 0) throw new BusinessException("Elige la sucursal que prepara el pedido.");
        var (matches, _) = await MatchProductSuggestionsAsync(conversation, additions.Select(i => i.WhatsAppSuggestionMessageId!.Value).Distinct().ToArray(), ct);
        foreach (var item in additions)
        {
            if (!matches.TryGetValue(item.WhatsAppSuggestionMessageId!.Value, out var options)
                || !options.Any(m => m.Reply is null && m.Product?.Id == item.ProductId && m.Quantity == item.Quantity
                    && m.Product.Price == item.UnitPrice))
                throw new BusinessException("La sugerencia o su precio cambió. Vuelve a consultar el mensaje.");
        }
        var available = await ProductSuggestionAvailabilityAsync(additions.Select(i => i.ProductId), order.BranchId, ct);
        var totals = order.OrderDetails.ToLookup(i => i.ProductId);
        if (additions.Any(i => !CanAddSuggestedProduct(available, i.ProductId, totals[i.ProductId].Sum(x => (long)x.Quantity))))
            throw new BusinessException("No hay inventario suficiente para la cantidad solicitada en la sucursal que prepara.");
    }
}

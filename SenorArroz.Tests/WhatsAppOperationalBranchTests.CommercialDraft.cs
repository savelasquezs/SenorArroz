using System.Text.Json;
using AutoMapper;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Models;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Branches.Commands;
using SenorArroz.Application.Features.Orders.Commands;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Features.Inventory.DTOs;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Domain.Services;
using SenorArroz.Infrastructure.Repositories;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public sealed partial class WhatsAppOperationalBranchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creating_a_neighborhood_for_an_assisted_order_requires_an_active_agreement_and_owned_chat(bool ownLine)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, operationalBranchId: 1, assignedUserId: 7);
        var conversation = await db.WhatsAppConversations.SingleAsync();
        conversation.ChannelSettingId = null;
        conversation.BranchId = ownLine ? 1 : 2;
        conversation.BranchLineId = ownLine ? 41 : 42;
        db.WhatsAppBranchSettings.AddRange(
            new WhatsAppBranchSetting { Id = 41, BranchId = 1, PhoneNumberId = "local", IsActive = true, IsVerified = true },
            new WhatsAppBranchSetting { Id = 42, BranchId = 2, PhoneNumberId = "assisted", IsActive = true, IsVerified = true });
        var agreement = new WhatsAppBranchAssistance
        {
            SourceBranchId = 2, ReceivingBranchId = 1, BranchLineId = 42, RequestedById = 7,
            Status = "active", ReceiverDispatches = true,
        };
        db.WhatsAppBranchAssistances.Add(agreement);
        await db.SaveChangesAsync();

        var mapper = new MapperConfiguration(configuration =>
            configuration.AddProfile<SenorArroz.Application.Mappings.BranchMappingProfile>(), NullLoggerFactory.Instance).CreateMapper();
        var actor = new Mock<ICurrentUser>();
        actor.SetupGet(user => user.Id).Returns(7);
        actor.SetupGet(user => user.Role).Returns("Cashier");
        actor.SetupGet(user => user.BranchId).Returns(1);
        var handler = new CreateNeighborhoodHandler(new NeighborhoodRepository(db), new BranchRepository(db, Mock.Of<IClock>()),
            actor.Object, mapper, db, TestTenantContext.Default, new TestBranchContext());
        var request = new CreateNeighborhoodCommand { BranchId = 2, Name = "  Los Cedros  ", DeliveryFee = 5000 };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => handler.Handle(request, default));
        request.AssistanceConversationId = conversation.Id;
        conversation.AssignedUserId = 8;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BranchAccessDeniedException>(() => handler.Handle(request, default));
        conversation.AssignedUserId = 7;
        await db.SaveChangesAsync();

        var result = await handler.Handle(request, default);
        Assert.Equal(2, result.BranchId);
        Assert.Equal("Los Cedros", result.Name);
        Assert.Equal(5000, result.DeliveryFee);
        await Assert.ThrowsAsync<BusinessException>(() => handler.Handle(request, default));

        agreement.Status = "ended";
        await db.SaveChangesAsync();
        request.Name = "Otro barrio";
        var failure = await Record.ExceptionAsync(() => handler.Handle(request, default));
        Assert.True(failure is BusinessException or BranchAccessDeniedException);
        Assert.Single(await db.Neighborhoods.ToListAsync());
    }

    private static readonly WhatsAppProductSuggestions.CatalogProduct[] SuggestionCatalog =
    [
        new(1, "Arroz ropa vieja con chicharrón Súper", "Arroz Ropa Vieja con Chicharrón", "rice", null, 7, 9, 66000),
        new(2, "Arroz ropa vieja Súper", "Arroz Ropa Vieja", "rice", null, 7, 9, 61000),
        new(3, "Arroz paisa Dúo", "Arroz Paisa", "rice", null, 2, 3, 31000),
        new(4, "Arroz paisa con chicharrón Dúo", "Arroz Paisa con Chicharrón", "rice", null, 2, 3, 34000),
        new(5, "Papas a la francesa 500 gr", "Papas a la francesa", "addition", "500 g", null, null, 9000),
        new(6, "Papas a la francesa 250 gr", "Papas a la francesa", "addition", "250 g", null, null, 5500),
        new(7, "Yuca x5 unidades", "Yuca", "addition", "5 unidades", null, null, 5000),
        new(8, "Yuca x12 unidades", "Yuca", "addition", "12 unidades", null, null, 11000),
        new(9, "CocaCola 1.5L", "Coca-Cola", "beverage", "1.5 L", null, null, 8000),
        new(10, "CocaCola zero 1.5 l", "Coca-Cola", "beverage", null, null, null, 8000),
        new(11, "CocaCola PET 400", "Coca-Cola", "beverage", "400 ml", null, null, 3500),
        new(12, "Pepsi pet 400", "Pepsi", "beverage", "400 ml", null, null, 3000),
        new(13, "Pepsi Econo", "Pepsi", "beverage", "1 L", null, null, 5000),
        new(14, "Pepsi econo zero", "Pepsi", "beverage", "1 L sin azúcar", null, null, 5000),
        new(15, "Manzana litro y medio", "Manzana", "beverage", "1.5 L", null, null, 6000),
        new(16, "Manzana Personal", "Manzana", "beverage", "Personal", null, null, 3000),
        new(17, "Hit Mango 1Litro", "Hit", "beverage", "1 L", null, null, 6000),
        new(18, "Hit frutos 1Litro", "Hit", "beverage", "1 L", null, null, 6000),
        new(19, "Arroz ropa vieja Personal", "Ropa Vieja", "rice", null, 1, 2, 19000),
        new(20, "Arroz ropa vieja Dúo", "Ropa Vieja", "rice", null, 2, 3, 33000),
        new(21, "Arroz ropa vieja Trío", "Ropa Vieja", "rice", null, 3, 4, 44000),
        new(22, "Arroz ropa vieja con chicharrón Trío", "Ropa Vieja Chich", "rice", null, 3, 4, 50000),
        new(23, "Arroz paisa Familiar", "Paisa", "rice", "Familiar", 5, 6, 53000),
        new(24, "Arroz paisa con chicharrón Familiar", "Paisa Chich", "rice", "Familiar", 5, 6, 61000),
        new(25, "Arroz ropa vieja Familiar", "Ropa Vieja", "rice", "Familiar", 5, 6, 58000),
        new(26, "Arroz carbonara Familiar", "Carbonara", "rice", "Familiar", 5, 6, 58000)
    ];

    [Theory]
    [InlineData("Ropa vieja con chicharrón súper", 1, 1)]
    [InlineData("dos ropavieja super familiar com chicharron", 1, 2)]
    [InlineData("ropa vieja sin chicharrón para 7 personas", 2, 1)]
    [InlineData("ropa vieja sin chicharrón de 7 porciones", 2, 1)]
    [InlineData("El pedido es una porción de Ropa Vieja con chicharrón para 7 personas", 1, 1)]
    [InlineData("Una Coca-Cola 1.5", 9, 1)]
    [InlineData("Una Coca-Cola zero 1,5", 10, 1)]
    [InlineData("Quiero un arroz ropa vieja súper, sin chicharrón, por favor.", 2, 1)]
    [InlineData("Me das un arroz ropa vieja sin chicharrón para 2 o 3 personas", 20, 1)]
    [InlineData("2 yucas x5", 7, 2)]
    [InlineData("Yuca x12", 8, 1)]
    [InlineData("Yuca x5 para dos personas", 7, 1)]
    [InlineData("papas de 500 g en 20 minutos", 5, 1)]
    [InlineData("un paiza dúo sin chillaron", 3, 1)]
    [InlineData("2 botellas de Coca-Cola de 1,5 litros", 9, 2)]
    [InlineData("una Coca Cola de litro y medio sin azúcar", 10, 1)]
    [InlineData("coca cola pet 400", 11, 1)]
    [InlineData("4 Pepsi de 400 ml", 12, 4)]
    [InlineData("Pepsi Econo", 13, 1)]
    [InlineData("Pepsi de un litro cero", 14, 1)]
    [InlineData("Manzana litro y medio", 15, 1)]
    [InlineData("manzana personal", 16, 1)]
    [InlineData("2 Hit mango de 1 litro", 17, 2)]
    [InlineData("un arroz ropa vieja de 58000", 25, 1)]
    [InlineData("una porción de ropa vieja", 19, 1)]
    [InlineData("ropa vieja de una porción", 19, 1)]
    [InlineData("2 arroces ropa vieja de $58.000", 25, 2)]
    [InlineData("ropa vieja de 58,000", 25, 1)]
    [InlineData("ropa vieja de 58 mil", 25, 1)]
    [InlineData("ropa vieja trío de 50mil", 22, 1)]
    [InlineData("Para pedir arroz ropa vieja con chicharrón el de 50", 22, 1)]
    [InlineData("Arroz ropa vieja con chicharrón\nDe 50.000\nCalle 20 #12-30", 22, 1)]
    [InlineData("Arroz ropa vieja con chicharrón\nTrío 50.000\nCalle 20 #12-30", 22, 1)]
    [InlineData("ropa vieja súper\ncon chicharrón", 1, 1)]
    [InlineData("paisa familiar de $61.000", 24, 1)]
    [InlineData("el de 50 mil", 22, 1)]
    [InlineData("quiero dos arroces de $50.000", 22, 2)]
    [InlineData("¿Me das el de 50.000?", 22, 1)]
    [InlineData("arroz de 31mil", 3, 1)]
    public void Suggestions_match_catalog_product_and_order_quantity(string input, int productId, int quantity)
    {
        var match = Assert.Single(WhatsAppProductSuggestions.Find(input, SuggestionCatalog));
        Assert.Equal(productId, match.Product!.Id);
        Assert.Equal(quantity, match.Quantity);
        Assert.Null(match.Reply);
    }

    [Fact]
    public void Audited_followups_keep_both_prices_and_the_explicit_rice_capacity()
    {
        var menu = SuggestionCatalog.Select(product => product.Id switch
        {
            2 => product with { Price = 73000 },
            1 => product with { Price = 84000 },
            25 => product with { GroupId = 9 },
            _ => product
        }).Append(new(27, "Arroz ropa vieja con chicharrón Familiar", "Ropa Vieja", "rice", null, 5, 6, 66000, 9)).ToArray();
        var items = WhatsAppProductSuggestions.Find("Para pedir una caja de arroz ropa vieja de $73.000 y una de $58.000", menu);
        Assert.Equal(new int?[] { 2, 25 }, items.Select(item => item.Product?.Id));
        Assert.All(items, item => Assert.Equal(1, item.Quantity));
        var first = "El pedido sería una caja grande de esas para siete porciones.";
        var complete = WhatsAppProductSuggestions.CompleteRice(first, "Sí, ropa vieja con chicharrón.", menu);
        Assert.Equal(1, Assert.Single(WhatsAppProductSuggestions.Find(Assert.IsType<string>(complete), menu)).Product?.Id);
        var price = WhatsAppProductSuggestions.CompleteRice("Un arroz ropa vieja", "De 58", menu);
        var variant = WhatsAppProductSuggestions.CompleteRice(Assert.IsType<string>(price), "Con chicharrones", menu);
        var offer = Assert.Single(WhatsAppProductSuggestions.Find(Assert.IsType<string>(variant), menu)).Offer;
        Assert.True(offer?.IsChicharronPair);
        Assert.Equal(new[] { 58000, 66000 }, offer!.Products.Select(product => product.Price));
        var selection = WhatsAppProductSuggestions.CompleteFromOffer("66",
            "Arroz Ropa Vieja Familiar\nCon chicharrón: $ 66.000\nSin chicharrón: $ 58.000",
            "Con chicharrones", menu, null);
        Assert.Equal(27, Assert.Single(WhatsAppProductSuggestions.Find(Assert.IsType<string>(selection), menu)).Product?.Id);
        Assert.Empty(WhatsAppProductSuggestions.Find("No, así está bien. Muchas gracias por las yuquitas.", menu));
    }

    [Fact]
    public void Suggestions_keep_separate_products_and_prepare_price_or_clarification()
    {
        var matches = WhatsAppProductSuggestions.Find("Dos ropa vieja súper con chicharrón y papas de 500 g", SuggestionCatalog);
        Assert.Equal(new[] { (1, 2), (5, 1) }, matches.Select(m => (m.Product!.Id, m.Quantity)));
        var offer = Assert.Single(WhatsAppProductSuggestions.Find("ropa vieja súper", SuggestionCatalog)).Offer!;
        Assert.True(offer.ChicharronVariants);
        Assert.Equal(new[] { 2, 1 }, offer.Products.Select(p => p.Id));
        var price = Assert.Single(WhatsAppProductSuggestions.Find("¿Cuánto vale el paisa dúo sin chicharrón?", SuggestionCatalog));
        Assert.Contains("31.000", price.Reply!);
        Assert.False(price.Clarification);
    }

    [Theory]
    [InlineData("ropa vieja para 1", 19, 0)]
    [InlineData("ropa vieja para dos", 20, 0)]
    [InlineData("ropa vieja para 3", 21, 22)]
    [InlineData("ropa vieja dúo para 3", 20, 0)]
    [InlineData("ropa vieja de $19.000 para 2 personas", 19, 0)]
    [InlineData("paisa familiar", 23, 24)]
    public void Suggestions_use_the_requested_size_price_or_catalog_capacity(string text, int first, int second)
    {
        var match = Assert.Single(WhatsAppProductSuggestions.Find(text, SuggestionCatalog));
        if (second == 0) Assert.Equal(first, match.Product?.Id);
        else Assert.Equal(new[] { first, second }, match.Offer!.Products.Select(p => p.Id));
        Assert.Equal(1, match.Quantity);
    }

    [Fact]
    public void Suggestions_follow_catalog_capacity_when_the_menu_changes()
    {
        var catalog = SuggestionCatalog.Where(p => p.Id is 19 or 20)
            .Select(p => p.Id == 20 ? p with { ServesMin = 3, ServesMax = 4 } : p).ToArray();
        var match = Assert.Single(WhatsAppProductSuggestions.Find("Ropa Vieja para dos personas", catalog));
        Assert.Equal(19, match.Product?.Id);
    }

    [Theory]
    [InlineData("Hola, buenas tardes. Como está? Por favor me envía arroz ropa vieja tamaño familiar", 25, 27)]
    [InlineData("Me puedes enviar porfa arroz ropa vieja para dos porfa", 20, 28)]
    public void Suggestions_keep_the_size_after_a_greeting_or_before_courtesy(string text, int plain, int withChicharron)
    {
        WhatsAppProductSuggestions.CatalogProduct[] catalog = [.. SuggestionCatalog,
            new(27, "Arroz ropa vieja con chicharrón Familiar", "Ropa Vieja Chich", "rice", null, 5, 6, 66000),
            new(28, "Arroz ropa vieja con chicharrón Dúo", "Ropa Vieja Chich", "rice", null, 2, 3, 37000)];
        var match = Assert.Single(WhatsAppProductSuggestions.Find(text, catalog));
        Assert.True(match.Offer!.IsChicharronPair);
        Assert.Equal(new[] { plain, withChicharron }, match.Offer.Products.Select(p => p.Id));
    }

    [Fact]
    public void Suggestions_keep_the_variant_when_the_customer_sends_portions_separately()
    {
        var catalog = SuggestionCatalog.Append(new(27, "Arroz ropa vieja con chicharrón Familiar",
            "Ropa Vieja Chich", "rice", null, 5, 6, 66000)).ToArray();
        var merged = WhatsAppProductSuggestions.CompleteRice("Arroz ropa vieja el que trae chicharrón", "5 porciones", catalog);
        Assert.NotNull(merged);
        Assert.Equal(27, Assert.Single(WhatsAppProductSuggestions.Find(merged, catalog)).Product?.Id);
        Assert.Empty(WhatsAppProductSuggestions.Find("¿El arroz ropa vieja para 5 personas trae chicharrón?", catalog));
    }

    [Fact]
    public void Suggestions_split_rice_and_side_dishes_and_resolve_menu_alias()
    {
        WhatsAppProductSuggestions.CatalogProduct[] catalog = [.. SuggestionCatalog,
            new(27, "Arroz carbonara Personal", "Carbonara", "rice", null, 1, 2, 19000),
            new(28, "Arroz ropa vieja con chicharrón Familiar", "Ropa Vieja Chich", "rice", null, 5, 6, 66000),
            new(29, "Costicombo", null, "combo", null, null, null, 25000)];
        var carbonara = WhatsAppProductSuggestions.Find("Me envías por favor un arroz personal carbonara con papas a la francesa", catalog);
        Assert.Equal(2, carbonara.Count);
        Assert.Equal(27, carbonara[0].Product?.Id);
        Assert.Equal(new[] { 6, 5 }, carbonara[1].Offer!.Products.Select(p => p.Id));
        var rice = WhatsAppProductSuggestions.Find("1 arroz ropa vieja faliliar y unas yuquitas fritras .. Cr40#104 22 plan granizal Transferencia ..", catalog);
        Assert.Equal(2, rice.Count);
        Assert.True(rice[0].Offer!.IsChicharronPair);
        Assert.Equal(1, rice[1].Quantity);
        Assert.Equal(new[] { 7, 8 }, rice[1].Offer!.Products.Select(p => p.Id));
        Assert.Equal(29, Assert.Single(WhatsAppProductSuggestions.Find("Un combo con costilla", catalog)).Product?.Id);
    }

    [Fact]
    public async Task Supplier_chats_do_not_offer_products_from_the_customer_menu()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        (await db.WhatsAppConversations.SingleAsync(c => c.Id == 11)).IsSupplier = true;
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Acompañamientos", StorefrontRole = "addition" });
        db.Products.Add(new Product { Id = 31, CategoryId = 4, Name = "Yuca x5 unidades", Price = 5000 });
        db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 91, ConversationId = 11, Type = WhatsAppMessageType.Text,
            Direction = WhatsAppMessageDirection.Inbound, TextBody = "Pida también 2 de humo, 2 de soya y 5 yucas" });
        await db.SaveChangesAsync();
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await CreateController(db).GetProductSuggestions(11, new([91]), default)).Value).Data!;
        Assert.Empty(result.Messages);
    }

    [Fact]
    public async Task Reservation_and_deadline_reply_suggestions_stay_on_the_voice_message()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var timestamp = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Text, Timestamp = timestamp,
                TextBody = "Holaaa, ¿van a trabajar el 24? Quiero llevar dos cajas de arroz ropa vieja para esa fecha." },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Audio, Timestamp = timestamp.AddMinutes(1), AudioTranscriptionStatus = "completed",
                AudioTranscription = "Somos diez personas. Queríamos saber si podemos encargarlas para ese día y recogerlas temprano." },
            new WhatsAppMessage { Id = 93, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Audio, Timestamp = timestamp.AddHours(1), AudioTranscriptionStatus = "completed",
                AudioTranscription = "¿El arroz me lo pueden traer antes de las doce y media? Si no pueden, no lo puedo pedir." });
        await db.SaveChangesAsync();
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await CreateController(db).GetProductSuggestions(11, new([92, 93]), default)).Value).Data!;
        var reserve = Assert.Single(result.Messages.Single(m => m.MessageId == 92).Suggestions);
        Assert.Contains("24 de diciembre para 10 personas", reserve.Name);
        Assert.Equal("clarify", reserve.Kind);
        var delivery = Assert.Single(result.Messages.Single(m => m.MessageId == 93).Suggestions);
        Assert.Equal("Revisar entrega antes de las 12:30", delivery.Name);
        Assert.Contains("Voy a revisar si podemos entregarte", delivery.Reply);
    }

    [Theory]
    [InlineData("Quiero cancelar mi reserva del 24.")]
    [InlineData("No quiero reservar el arroz para el 24.")]
    [InlineData("No quiero que el domicilio llegue antes de las doce y media.")]
    public void Cancellation_and_negative_time_requirements_do_not_prepare_the_opposite_reply(string text)
    {
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        Assert.Null(WhatsAppOrderSuggestionIntent.Find(text, now, null));
    }

    [Theory]
    [InlineData("Quiero un arroz para mañana a las 12 o 12:30", 13, 17, 0)]
    [InlineData("Quiero un arroz para mañana a las 12:30 o 12", 13, 17, 0)]
    [InlineData("Para el domingo quiero un arroz entre las 11:30 y las 12", 13, 16, 30)]
    [InlineData("Quiero un arroz para el 14/12 a las 5:30 p. m. o 5 p. m.", 14, 22, 0)]
    [InlineData("Quiero reservar un arroz para pasado mañana a las doce y media", 14, 17, 30)]
    public void Reservation_suggestions_use_the_earliest_delivery_time_in_Colombia(
        string text, int day, int utcHour, int utcMinute)
    {
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        var schedule = WhatsAppOrderSuggestionIntent.Find(text, now, null)?.Suggestion.Schedule;
        Assert.NotNull(schedule);
        Assert.Equal(new DateTime(2026, 12, day, utcHour, utcMinute, 0, DateTimeKind.Utc), schedule.ReservedFor);
        Assert.Equal(schedule.ReservedFor.AddHours(-1), schedule.PrepareAt);
    }

    [Fact]
    public async Task Reservation_suggestions_keep_the_matching_product_and_the_draft_can_save_both_times()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        var clock = Mock.Of<IClock>(c => c.UtcNow == now);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.Products.Add(new Product { Id = 31, CategoryId = 4, Name = "Arroz ropa vieja con chicharrón Familiar", Price = 66000 });
        db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
            Type = WhatsAppMessageType.Text, Timestamp = now,
            TextBody = "Quiero un arroz ropa vieja familiar con chicharrón para mañana a las 12:30 o 12." });
        await db.SaveChangesAsync();
        var controller = CreateController(db, clock: clock);
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([91]), default)).Value).Data!;
        var suggestions = Assert.Single(result.Messages).Suggestions;
        Assert.Equal(31, Assert.Single(suggestions, x => x.Kind == "add").ProductId);
        var schedule = Assert.Single(suggestions, x => x.Kind == "reply").ReservationSchedule!;
        Assert.Equal(now.AddDays(1), schedule.ReservedFor);
        Assert.Equal(now.AddDays(1).AddHours(-1), schedule.PrepareAt);

        var session = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = session.SessionId, ExpectedVersion = session.Version, Order = new()
            {
                BranchId = 1, Type = OrderType.Reservation, ReservedFor = schedule.ReservedFor, PrepareAt = schedule.PrepareAt,
                OrderDetails = [new() { ProductId = 31, Quantity = 1, UnitPrice = 66000, WhatsAppSuggestionMessageId = 91 }]
            }
        }, default));
        Assert.Equal(OrderType.Reservation, saved.Order.Type);
        Assert.Equal(schedule.ReservedFor, saved.Order.ReservedFor);
        Assert.Equal(schedule.PrepareAt, saved.Order.PrepareAt);
    }

    [Fact]
    public void Reservations_can_use_a_date_and_a_time_given_in_separate_messages()
    {
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        var schedule = WhatsAppOrderSuggestionIntent.Find("12 o 12:30, porfa", now, "Para mañana", "Quiero un arroz ropa vieja")
            ?.Suggestion.Schedule;
        Assert.NotNull(schedule);
        Assert.Equal(now.AddDays(1), schedule.ReservedFor);
        var ambiguous = WhatsAppOrderSuggestionIntent.Find("Quiero reservar un arroz para mañana a las 5", now, null);
        Assert.Null(ambiguous?.Suggestion.Schedule);
        Assert.Contains("a. m. o p. m.", ambiguous?.Suggestion.Reply);
    }

    [Fact]
    public void Exact_delivery_reply_keeps_minutes_and_can_follow_a_staff_question()
    {
        var now = new DateTime(2026, 12, 12, 16, 0, 0, DateTimeKind.Utc);
        var schedule = WhatsAppOrderSuggestionIntent.Find("12:30 pm", now, "Mañana domingo",
            "Pero sería para mañana a las 12:30 pm", "¿Para qué hora?")?.Suggestion.Schedule;
        Assert.Equal(new DateTime(2026, 12, 13, 17, 30, 0, DateTimeKind.Utc), schedule?.ReservedFor);
        Assert.Equal(new DateTime(2026, 12, 13, 16, 30, 0, DateTimeKind.Utc), schedule?.PrepareAt);
        var ambiguity = WhatsAppOrderSuggestionIntent.Find("Me los puedes mandar de 4 y media a 5", now, "Sin chicharrón",
            "Para hacer un pedido", "¿A qué hora es que me dijiste que lo necesitabas?");
        Assert.True(ambiguity?.Suggestion.Clarification);
        Assert.Null(ambiguity?.Suggestion.Schedule);
    }

    [Fact]
    public void Scheduling_a_pickup_keeps_all_requested_products_and_the_pickup_reply()
    {
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        var catalog = SuggestionCatalog.Append(new(27, "Arroz ropa vieja con chicharrón Familiar",
            "Ropa Vieja Chich", "rice", null, 5, 6, 66000)).ToArray();
        var suggestion = WhatsAppOrderSuggestionIntent.Find(
            "Para el día de mañana necesito un arroz ropa vieja, súper y otro familiar, ¿será posible pasar a las 11 en punto por ellos?",
            now, null);
        Assert.Equal(now.Date.AddDays(1).AddHours(16), suggestion?.Suggestion.Schedule?.ReservedFor);
        var matches = WhatsAppProductSuggestions.Find(suggestion!.ProductText, catalog);
        Assert.Equal(2, matches.Count(m => m.Offer?.IsChicharronPair == true));
        Assert.Contains(matches, m => m.Label == "Confirmar recogida");
    }

    [Theory]
    [InlineData("Quería recordarte el pedido de mañana. Iba a cambiar la hora. Que llegue a las dos y media o tres de la tarde.", null, "2:30")]
    [InlineData("Ya no me llegue a las cinco, sino a las dos o tres de la tarde, porfa.", "Quería cambiar la hora del pedido de mañana.", "2:00")]
    public void Changing_a_reservation_suggests_reviewing_the_existing_schedule(string text, string? previous, string newHour)
    {
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        var suggestion = WhatsAppOrderSuggestionIntent.Find(text, now, previous)?.Suggestion;
        Assert.NotNull(suggestion);
        Assert.Null(suggestion.Schedule);
        Assert.Equal("Revisar cambio de horario", suggestion.Label);
        Assert.Contains(newHour, suggestion.Reply);
    }

    [Fact]
    public async Task The_latest_voice_note_supersedes_a_previous_reservation_time_change()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var now = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Audio, Timestamp = now, AudioTranscriptionStatus = "completed",
                AudioTranscription = "Iba a cambiar la hora del pedido de mañana. ¿Puede llegar a las dos y media o tres de la tarde?" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Audio, Timestamp = now.AddSeconds(20), AudioTranscriptionStatus = "completed",
                AudioTranscription = "Ya no me llegue a las cinco, sino a las dos o tres de la tarde, porfa." });
        await db.SaveChangesAsync();
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await CreateController(db).GetProductSuggestions(11, new([91, 92]), default)).Value).Data!;
        Assert.Empty(result.Messages.Single(m => m.MessageId == 91).Suggestions);
        var latest = Assert.Single(result.Messages.Single(m => m.MessageId == 92).Suggestions);
        Assert.Null(latest.ReservationSchedule);
        Assert.Contains("2:00", latest.Reply);
        Assert.DoesNotContain("..", latest.Reply);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconfirmation_reuses_an_existing_reservation_only_when_it_is_unique(bool ambiguous)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var now = new DateTime(2026, 12, 12, 14, 23, 0, DateTimeKind.Utc);
        var order = new Order { Id = 201, BranchId = 1, TakenById = 7, Type = OrderType.Reservation,
            Status = OrderStatus.Taken, WhatsAppConversationId = 11, ReservedFor = now.Date.AddDays(1).AddHours(16.5) };
        db.Orders.Add(order);
        if (ambiguous)
            db.Orders.Add(new Order { Id = 202, BranchId = 1, TakenById = 7, Type = OrderType.Reservation,
                Status = OrderStatus.Taken, WhatsAppConversationId = 11, ReservedFor = order.ReservedFor!.Value.AddHours(2) });
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Text, Timestamp = now, TextBody = "Para confirmarte nuevamente el pedido del día de mañana" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Text, Timestamp = now.AddSeconds(15),
                TextBody = "Domingo 13 de diciembre a las 11:30 en la carrera 20 # 12-99 tercer piso Arroz ropa vieja" });
        await db.SaveChangesAsync();
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await CreateController(db, role: "Superadmin").GetProductSuggestions(11, new([92]), default)).Value).Data!;
        var suggestion = Assert.Single(Assert.Single(result.Messages).Suggestions);
        if (ambiguous) Assert.Equal("Revisar reserva", suggestion.Name);
        else Assert.Contains("Reserva #201 · 13 de diciembre · 11:30", suggestion.Name);
        Assert.Null(suggestion.ProductId);
    }

    [Fact]
    public void Suggestions_separate_rice_capacity_from_quantity_and_offer_papas()
    {
        var matches = WhatsAppProductSuggestions.Find("Una caja de 7 porciones ropa vieja y unas Papas", SuggestionCatalog);
        Assert.Equal(2, matches.Count);
        Assert.Equal(new[] { 2, 1 }, matches[0].Offer!.Products.Select(p => p.Id));
        Assert.Equal(new[] { 6, 5 }, matches[1].Offer!.Products.Select(p => p.Id));
        Assert.All(matches, match => Assert.Equal(1, match.Quantity));
    }

    [Fact]
    public void Suggestions_keep_beverage_volume_together_in_a_mixed_order()
    {
        var matches = WhatsAppProductSuggestions.Find(
            "Dos ropa vieja súper con chicharrón y 3 Pepsi de 400 ml, 1 Manzana litro y medio y 2 Coca-Cola Zero de 1,5 litros",
            SuggestionCatalog);
        Assert.Equal(new[] { (1, 2), (12, 3), (15, 1), (10, 2) }, matches.Select(m => (m.Product!.Id, m.Quantity)));
    }

    [Theory]
    [InlineData("No me mandes ropa vieja con chicharrón súper")]
    [InlineData("mejor ropa vieja con chicharron super")]
    [InlineData("ropa vieja con chicharrón súper sin un ingrediente que no reconozco")]
    [InlineData("ropa vieja súper con y sin chicharrón")]
    [InlineData("1,5 ropa vieja con chicharrón súper")]
    [InlineData("con chicharrón")]
    [InlineData("papas")]
    [InlineData("2 yucas")]
    [InlineData("2 coca cola")]
    [InlineData("Pepsi de 400 ml sin azúcar")]
    [InlineData("Manzana personal de litro y medio")]
    [InlineData("una Coca Cola 1.5 L o 400 ml")]
    [InlineData("2 Hit de un litro")]
    [InlineData("ropa vieja familiar con chicharrón de 58000")]
    [InlineData("ropa vieja de máximo 58000")]
    [InlineData("ropa vieja con domicilio de 58000")]
    [InlineData("el de 58 mil")]
    [InlineData("$50.000")]
    [InlineData("pago con $50.000")]
    [InlineData("el total es 50.000")]
    public void Suggestions_leave_unclear_orders_to_the_cashier(string input)
        => Assert.DoesNotContain(WhatsAppProductSuggestions.Find(input, SuggestionCatalog), m => m.Product is not null && m.Reply is null);

    [Theory]
    [InlineData("Arroz ropa vieja sin chicarrón en dúo Calle 20 #12-30", 20, null)]
    [InlineData("Un arroz ropa vieja súper con chicharrón sin cilantro por favor", 1, "Sin cilantro")]
    [InlineData("Ropa vieja súper con chicharrón, sin cilantro, salsa aparte", 1, "Sin cilantro, Salsa aparte")]
    public void Suggestions_keep_the_product_with_a_delivery_address_or_kitchen_note(
        string text, int productId, string? note)
    {
        var match = Assert.Single(WhatsAppProductSuggestions.Find(text, SuggestionCatalog));
        Assert.Equal(productId, match.Product?.Id);
        Assert.Equal(note, match.KitchenNote);
    }

    [Fact]
    public void Suggestions_keep_several_rices_and_prepare_a_pickup_question()
    {
        var catalog = SuggestionCatalog.Append(new(50, "Arroz vegetariano Súper", "Vegetariano", "rice", null, 7, 9, 39000)).ToArray();
        var direct = WhatsAppProductSuggestions.Find("Ya solo quiero 1 super vegetariano y 2 super ropa vieja con chicharron. Se puede?", catalog);
        Assert.Equal(new[] { (50, 1), (1, 2) }, direct.Select(x => (x.Product!.Id, x.Quantity)));

        var pickup = WhatsAppProductSuggestions.Find(
            "Para el día de mañana necesito un arroz ropa vieja, súper y otro familiar, será posible pasar a las 11 en punto por ellos?", catalog);
        Assert.Collection(pickup,
            item => Assert.Equal(new[] { 2, 1 }, item.Offer!.Products.Select(p => p.Id)),
            item => Assert.Equal(25, item.Product?.Id),
            item => Assert.Equal("¿Confirmamos la recogida mañana a las 11 en punto?", item.Reply));
    }

    [Fact]
    public void Suggestions_prepare_the_known_variant_and_confirm_short_price_or_mega()
    {
        var catalog = SuggestionCatalog.Select(p => p.Role == "rice" ? p with { GroupId = p.Id is 1 or 4 or 22 or 24 ? 5 : 4 } : p).ToArray();
        var sizes = Assert.Single(WhatsAppProductSuggestions.Find("Quiero un arroz paisa con chicharrón", catalog)).Offer!;
        Assert.Equal(new[] { 4, 24 }, sizes.Products.Select(p => p.Id));
        Assert.Contains("presentación", sizes.Question);

        var price = Assert.Single(WhatsAppProductSuggestions.Find("Ropa vieja de 58", catalog)).Offer!;
        Assert.Equal(25, Assert.Single(price.Products).Id);
        Assert.Contains("$58.000", WhatsAppProductSuggestions.ChoiceQuestion(price, 1));
        Assert.Equal(new[] { 25, 26 }, Assert.Single(WhatsAppProductSuggestions.Find("El de 58", catalog)).Offer!.Products.Select(p => p.Id));

        var mega = Assert.Single(WhatsAppProductSuggestions.Find("Un ropa vieja mega con chicharrón", catalog)).Offer!;
        Assert.Equal(1, Assert.Single(mega.Products).Id);
        Assert.Equal("¿Te refieres al Súper de Ropa Vieja?", mega.Question);
    }

    [Theory]
    [InlineData("Ropa Vieja", 2)]
    [InlineData("Paisa", null)]
    public async Task Suggestions_read_variant_only_after_a_matching_quote(string family, int? expected)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.Products.AddRange(SuggestionCatalog.Where(p => p.Role == "rice")
            .Select(p => new Product { Id = p.Id, CategoryId = 4, Name = p.Name, Price = p.Price }));
        var timestamp = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Timestamp = timestamp, TextBody = "Un Ropa Vieja Súper" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Outbound,
                Timestamp = timestamp.AddSeconds(10), TextBody = $"Arroz {family} Súper\nCon chicharrón: $84.000\nSin chicharrón: $73.000" },
            new WhatsAppMessage { Id = 93, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Timestamp = timestamp.AddSeconds(20), TextBody = "Sin chicharrón" });
        await db.SaveChangesAsync();
        var response = Assert.IsType<OkObjectResult>(await CreateController(db).GetProductSuggestions(11, new([93]), default));
        var messages = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(response.Value).Data!.Messages;
        Assert.Equal(expected, Assert.Single(messages).Suggestions.SingleOrDefault()?.ProductId);
    }

    [Theory]
    [InlineData("Sin chicharrón por favor", "Para Ropa Vieja · Familiar, ¿lo prefieres con o sin chicharrón?\nSin chicharrón · $58.000\nCon chicharrón · $66.000", 25)]
    [InlineData("Y una gaseosa manzana", "Gaseosa litro y medio: quatro $7000, manzana $6000", 15)]
    [InlineData("Coca cola porfa", "Mega tengo cocacola, colombiana y manzana", 27)]
    public void Suggestions_use_the_product_and_presentation_in_the_latest_offer(string answer, string offer, int productId)
    {
        WhatsAppProductSuggestions.CatalogProduct[] catalog =
            [.. SuggestionCatalog, new(27, "CocaCola 3L", "Coca-Cola", "beverage", "3 L", null, null, 12000)];
        var resolved = WhatsAppProductSuggestions.CompleteFromOffer(answer, offer, null, catalog, null);
        Assert.NotNull(resolved);
        Assert.Equal(productId, Assert.Single(WhatsAppProductSuggestions.Find(resolved!, catalog)).Product?.Id);
    }

    [Theory]
    [InlineData("ropa vieja súper", "con chicharrón", 1)]
    [InlineData("un ropa vieja con chicharrón", "Trío", 22)]
    [InlineData("un ropa vieja con chicharrón", "Trío 50.000", 22)]
    [InlineData("ropa vieja", "el de 58 mil", 25)]
    [InlineData("ropa vieja", "58000", 25)]
    public void Suggestions_complete_the_same_rice_from_a_followup(string initial, string continuation, int productId)
    {
        var merged = WhatsAppProductSuggestions.CompleteRice(initial, continuation, SuggestionCatalog);
        Assert.NotNull(merged);
        Assert.Equal(productId, Assert.Single(WhatsAppProductSuggestions.Find(merged, SuggestionCatalog)).Product?.Id);
        Assert.Null(WhatsAppProductSuggestions.CompleteRice(initial, "y un paisa dúo", SuggestionCatalog));
        Assert.Null(WhatsAppProductSuggestions.CompleteRice(initial, "mejor sin chicharrón", SuggestionCatalog));
    }

    [Theory]
    [InlineData("Familiar", null, "Ropa Vieja", 1, 58000, 66000)]
    [InlineData("Ropa Vieja", null, "2 porciones", 1, 33000, 37000)]
    [InlineData("Ropa Vieja", null, "Súper", 5, 61000, 66000)]
    [InlineData("Ropa Vieja", "¿Qué tamaño prefieres?", "Dúo", 6, 33000, 37000)]
    [InlineData("Ropa Vieja", "¿Qué dirección tienes?", "Dúo", 1, null, null)]
    [InlineData("Ropa Vieja", null, "Súper", 11, null, null)]
    [InlineData(null, null, "¿Cuánto cuesta el Ropa Vieja Dúo?", 1, 33000, 37000)]
    [InlineData("Ropa Vieja", null, "¿Cuánto vale el Dúo?", 1, 33000, 37000)]
    [InlineData(null, null, "Una porción de ropa vieja", 1, 19000, 21000)]
    [InlineData(null, null, "Porción de ropa vieja", 1, 19000, 21000)]
    [InlineData(null, null, "¿Cuánto cuesta una porción de ropa vieja?", 1, 19000, 21000)]
    [InlineData(null, null, "Una porción de arroz paisa", 1, 18000, 20000)]
    [InlineData(null, null, "Ropa Vieja para 1 persona", 1, 19000, 21000)]
    [InlineData(null, null, "Ropa Vieja para 2 personas", 1, 33000, 37000)]
    [InlineData(null, null, "Ropa Vieja para 3 personas", 1, 44000, 50000)]
    [InlineData(null, null, "Ropa Vieja para 4 personas", 1, 44000, 50000)]
    [InlineData(null, null, "Ropa Vieja para 6 personas", 1, 58000, 66000)]
    [InlineData(null, null, "Ropa Vieja para 8 personas", 1, 61000, 66000)]
    [InlineData(null, null, "Ropa Vieja para 9 personas", 1, 61000, 66000)]
    [InlineData(null, null, "Ropa Vieja de 7 a 8 porciones", 1, 61000, 66000)]
    [InlineData("Ropa Vieja", null, "para ocho personas", 1, 61000, 66000)]
    [InlineData(null, null, "Ropa vieja\n1porción", 1, 19000, 21000)]
    [InlineData("Ropa Vieja", null, "1porción", 1, 19000, 21000)]
    [InlineData("Una porción", "¿Cuál arroz prefieres?", "Ropa Vieja", 1, 19000, 21000)]
    [InlineData(null, null, "Ropa Vieja para 5  personas", 1, 58000, 66000)]
    [InlineData(null, null, "Ropa Vieja para 7 personas", 1, 61000, 66000)]
    [InlineData(null, null, "Ropa Vieja de 5 porciones", 1, 58000, 66000)]
    [InlineData(null, null, "Ropa Vieja 7 porciones", 1, 61000, 66000)]
    [InlineData(null, null, "¿Tienen Ropa Vieja para 7 personas?", 1, 61000, 66000)]
    [InlineData("Ropa Vieja", "¿Para cuántas personas?", "para cinco personas", 1, 58000, 66000)]
    [InlineData("Para 7 personas", "¿Cuál arroz prefieres?", "Ropa Vieja", 1, 61000, 66000)]
    [InlineData("Ropa Vieja", null, "¿El de 7 porciones?", 1, 61000, 66000)]
    [InlineData(null, null, "¿Tiene cebolla el Ropa Vieja para 7 personas?", 1, null, null)]
    [InlineData(null, null, "¿Qué ingredientes trae el Ropa Vieja para 5 personas?", 1, null, null)]
    [InlineData(null, null, "¿Tienen combos con arroz Ropa Vieja para 7 personas?", 1, null, null)]
    public async Task Suggestions_prepare_chicharron_choices_from_the_same_order(
        string? first, string? question, string body, int minutes, int? without, int? with)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.CommercialProfiles.AddRange(
            new CommercialProfile { Id = 4, BranchId = 1, Name = "Ropa Vieja" },
            new CommercialProfile { Id = 5, BranchId = 1, Name = "Ropa Vieja con chicharrón" },
            new CommercialProfile { Id = 6, BranchId = 1, Name = "Paisa" },
            new CommercialProfile { Id = 7, BranchId = 1, Name = "Paisa con chicharrón" });
        db.Products.AddRange(SuggestionCatalog.Where(p => p.Role == "rice" && p.Name.Contains("ropa vieja"))
            .Select(p => new Product { Id = p.Id, CategoryId = 4,
                CommercialProfileId = p.Name.Contains("con chicharrón") ? 5 : 4, Name = p.Name, Price = p.Price,
                ServesPeopleMin = p.ServesMin, ServesPeopleMax = p.ServesMax }));
        db.Products.AddRange(
            new Product { Id = 27, CategoryId = 4, CommercialProfileId = 5, Name = "Arroz ropa vieja con chicharrón Dúo",
                Price = 37000, ServesPeopleMin = 2, ServesPeopleMax = 3 },
            new Product { Id = 28, CategoryId = 4, CommercialProfileId = 5, Name = "Arroz ropa vieja con chicharrón Familiar",
                Price = 66000, ServesPeopleMin = 5, ServesPeopleMax = 6 },
            new Product { Id = 29, CategoryId = 4, CommercialProfileId = 5, Name = "Arroz ropa vieja con chicharrón Personal",
                Price = 21000, ServesPeopleMin = 1, ServesPeopleMax = 2 },
            new Product { Id = 30, CategoryId = 4, CommercialProfileId = 6, Name = "Arroz paisa Personal",
                Price = 18000, ServesPeopleMin = 1, ServesPeopleMax = 2 },
            new Product { Id = 31, CategoryId = 4, CommercialProfileId = 7, Name = "Arroz paisa con chicharrón Personal",
                Price = 20000, ServesPeopleMin = 1, ServesPeopleMax = 2 });
        var at = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);
        if (first is not null)
            db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, Timestamp = at, TextBody = first });
        if (question is not null)
            db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Outbound, Timestamp = at.AddSeconds(10), TextBody = question });
        db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 93, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, Timestamp = at.AddMinutes(minutes), TextBody = body });
        await db.SaveChangesAsync();
        var response = Assert.IsType<OkObjectResult>(await CreateController(db).GetProductSuggestions(11, new([91, 93]), default));
        var messages = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(response.Value).Data!.Messages;
        var suggestion = messages.Single(x => x.MessageId == 93).Suggestions;
        if (without is null)
        {
            Assert.Empty(suggestion);
            return;
        }
        if (first is not null) Assert.Empty(messages.Single(x => x.MessageId == 91).Suggestions);
        var choices = Assert.Single(suggestion);
        Assert.Equal("choices", choices.Kind);
        Assert.Equal(1, choices.Quantity);
        Assert.Equal(new[] { WhatsAppProductSuggestions.ChoiceLabelWithPrice("Sin chicharrón", without.Value),
                WhatsAppProductSuggestions.ChoiceLabelWithPrice("Con chicharrón", with!.Value) },
            choices.ChoiceOptions!.Select(option => option.Name));
    }

    [Fact]
    public async Task Suggested_product_uses_latest_message_even_when_requested_alone()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.Products.AddRange(
            new Product { Id = 1, CategoryId = 4, Name = "Arroz ropa vieja con chicharrón Súper", Price = 84000 },
            new Product { Id = 2, CategoryId = 4, Name = "Arroz ropa vieja Súper", Price = 73000 });
        var timestamp = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, Timestamp = timestamp, TextBody = "ropa vieja súper" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, Timestamp = timestamp.AddSeconds(4), TextBody = "con chicharrón" },
            new WhatsAppMessage { Id = 93, ConversationId = 11, Direction = WhatsAppMessageDirection.Outbound, Timestamp = timestamp.AddSeconds(6), TextBody = "Con gusto" },
            new WhatsAppMessage { Id = 94, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, Timestamp = timestamp.AddSeconds(8), TextBody = "sin chicharrón" });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        var full = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([91, 92, 94]), default)).Value).Data!;
        Assert.Empty(full.Messages.Single(m => m.MessageId == 91).Suggestions);
        Assert.Empty(full.Messages.Single(m => m.MessageId == 94).Suggestions);
        var standalone = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([92]), default)).Value).Data!;
        var suggestion = Assert.Single(Assert.Single(standalone.Messages).Suggestions);
        Assert.Equal(1, suggestion.ProductId);
        Assert.Equal(84000, suggestion.UnitPrice);
        Assert.Equal(suggestion, Assert.Single(full.Messages.Single(m => m.MessageId == 92).Suggestions));
    }

    [Fact]
    public async Task Suggested_product_stays_under_transcribed_audio_when_text_completes_it()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.Products.AddRange(
            new Product { Id = 1, CategoryId = 4, Name = "Arroz ropa vieja con chicharrón Súper", Price = 84000 },
            new Product { Id = 2, CategoryId = 4, Name = "Arroz ropa vieja Súper", Price = 73000 });
        var date = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);
        var voice = new WhatsAppMessage { Id = 91, ConversationId = 11, Type = WhatsAppMessageType.Audio,
            Direction = WhatsAppMessageDirection.Inbound, Timestamp = date, AudioTranscriptionStatus = "pending" };
        db.WhatsAppMessages.AddRange(voice, new WhatsAppMessage { Id = 92, ConversationId = 11,
            Direction = WhatsAppMessageDirection.Inbound, Timestamp = date.AddSeconds(4), TextBody = "sin chicharrón" });
        await db.SaveChangesAsync();
        var controller = CreateController(db);
        var before = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([91, 92]), default)).Value).Data!;
        Assert.All(before.Messages, message => Assert.Empty(message.Suggestions));

        voice.AudioTranscriptionStatus = "completed";
        voice.AudioTranscription = "Ropa vieja súper";
        await db.SaveChangesAsync();
        var after = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([91, 92]), default)).Value).Data!;
        Assert.Equal(2, Assert.Single(after.Messages.Single(message => message.MessageId == 91).Suggestions).ProductId);
        Assert.Empty(after.Messages.Single(message => message.MessageId == 92).Suggestions);
    }

    [Fact]
    public void Transcribed_delivery_request_offers_both_rice_variants()
    {
        var suggestion = Assert.Single(WhatsAppProductSuggestions.Find(
            "Hola, muy buenas tardes, ¿cómo está? Para pedir un domicilio, por favor, de ropa vieja trío, porfa, y le transfiero de acá.",
            SuggestionCatalog));

        Assert.Equal(1, suggestion.Quantity);
        Assert.True(suggestion.Offer?.IsChicharronPair);
        Assert.Equal(new[] { 21, 22 }, suggestion.Offer!.Products.Select(p => p.Id));
    }

    [Theory]
    [InlineData("Buenas tardes, hazme un favor para pedido en domicilio un arroz paisa del grande de 66 mil pesos.")]
    [InlineData("Para pedir un domicilio, un arroz paisa de 66 mil pesos y el domicilio de $4000.")]
    public void Transcribed_delivery_request_matches_rice_price(string transcript)
    {
        var catalog = SuggestionCatalog.Append(new(30, "Arroz paisa Súper", "Paisa", "rice", null, 7, 9, 66000)).ToArray();
        var suggestion = Assert.Single(WhatsAppProductSuggestions.Find(transcript, catalog));

        Assert.Equal(30, suggestion.Product?.Id);
        Assert.Equal(1, suggestion.Quantity);
    }

    [Theory]
    [InlineData("¿Tienen arroz paisa del grande para domicilio?")]
    [InlineData("Voy a pagar el domicilio por transferencia, son 66 mil pesos.")]
    [InlineData("¿Cuánto cuesta el domicilio para un arroz paisa?")]
    public void Delivery_or_payment_question_does_not_add_a_product(string transcript)
    {
        Assert.DoesNotContain(WhatsAppProductSuggestions.Find(transcript, SuggestionCatalog), match =>
            match.Product is not null && match.Reply is null || match.Offer is not null);
    }

    [Fact]
    public async Task Transcribed_price_reply_selects_the_quoted_variant_and_keeps_the_kitchen_note()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.Products.AddRange(
            new Product { Id = 30, CategoryId = 4, Name = "Arroz ropa vieja Personal", Price = 19000 },
            new Product { Id = 31, CategoryId = 4, Name = "Arroz ropa vieja con chicharrón Personal", Price = 21000 });
        var timestamp = new DateTime(2026, 12, 11, 17, 0, 0, DateTimeKind.Utc);
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Text, Timestamp = timestamp, TextBody = "Ropa vieja" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Outbound,
                Type = WhatsAppMessageType.Text, Timestamp = timestamp.AddSeconds(20),
                TextBody = "El de 19 va sin chicharron, y 21 con chicharron" },
            new WhatsAppMessage { Id = 93, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                Type = WhatsAppMessageType.Audio, Timestamp = timestamp.AddMinutes(1), AudioTranscriptionStatus = "completed",
                AudioTranscription = "Ah, bueno, este es el de 21, que traiga chicharroncitos bien tostaditos." });
        await db.SaveChangesAsync();
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await CreateController(db).GetProductSuggestions(11, new([93]), default)).Value).Data!;
        var message = Assert.Single(result.Messages);
        var suggestion = Assert.Single(message.Suggestions);

        Assert.Equal(93, message.MessageId);
        Assert.Equal(31, suggestion.ProductId);
        Assert.Equal("Chicharrón bien tostado", suggestion.KitchenNote);
    }

    [Theory]
    [InlineData("El de 19, que traiga chicharroncitos bien tostaditos.", "El de 19 va sin chicharrón, y 21 con chicharrón", "Ropa vieja")]
    [InlineData("El de 21.", "El de 21 va sin chicharrón, y 21 con chicharrón", "Ropa vieja")]
    [InlineData("El de 21.", "El de 19 va sin chicharrón, y 21 con chicharrón", null)]
    [InlineData("El de 21.", "El de 18 va sin chicharrón, y 21 con chicharrón", "Ropa vieja")]
    public void Quoted_price_with_uncertain_or_conflicting_context_does_not_select_a_variant(
        string answer, string quote, string? previous)
    {
        var catalog = SuggestionCatalog.Append(new(31, "Arroz ropa vieja con chicharrón Personal",
            "Ropa Vieja Chich", "rice", null, 1, 2, 21000)).ToArray();

        Assert.Null(WhatsAppProductSuggestions.CompleteFromOffer(answer, quote, previous, catalog, null));
    }

    [Fact]
    public async Task Suggested_product_save_checks_owner_price_stock_preparing_branch_and_duplicate()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        var product = new Product { Id = 1, CategoryId = 4, Name = "Arroz ropa vieja con chicharrón Súper", Price = 66000 };
        db.Add(product);
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, TextBody = "dos ropa vieja súper con chicharrón" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Outbound, TextBody = "ropa vieja súper con chicharrón" },
            new WhatsAppMessage { Id = 93, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, IsHistorical = true, TextBody = "ropa vieja súper con chicharrón" });
        await db.SaveChangesAsync();
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(x => x.GetAvailabilityAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync((IReadOnlyCollection<int> ids, int branch, CancellationToken _, bool _) =>
                ids.Select(id => new ProductAvailabilityDto(id, true, branch == 1 ? 5 : 2, InventoryControlMode.Strict, false, [])).ToArray());
        var controller = CreateController(db, inventory: inventory.Object);
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([91, 92, 93]), default)).Value).Data!;
        Assert.Equal(1, result.BranchId);
        Assert.Equal(91, Assert.Single(result.Messages).MessageId);
        Assert.True(Assert.Single(result.Messages[0].Suggestions).Available);
        Assert.Empty(await db.WhatsAppCommerceSessions.ToListAsync());

        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var request = new WhatsAppDraftWriteDto { SessionId = started.SessionId, ExpectedVersion = started.Version,
            Order = new() { BranchId = 2, OrderDetails =
            [
                new() { ProductId = 1, Quantity = 1, UnitPrice = 66000 },
                new() { ProductId = 1, Quantity = 2, UnitPrice = 66000, WhatsAppSuggestionMessageId = 91 },
            ] } };
        Assert.IsType<ConflictObjectResult>(await CreateController(db, userId: 8).SaveCommercialDraft(11, request, default));
        await Assert.ThrowsAsync<BusinessException>(() => controller.SaveCommercialDraft(11, request, default));
        inventory.Verify(x => x.GetAvailabilityAsync(It.IsAny<IReadOnlyCollection<int>>(), 2, It.IsAny<CancellationToken>(), true), Times.Once);
        request.Order.OrderDetails.RemoveAt(0);
        product.Price = 67000;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BusinessException>(() => controller.SaveCommercialDraft(11, request, default));
        request.Order.OrderDetails[0].UnitPrice = 67000;
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, request, default));
        Assert.Equal(2, saved.Order.BranchId);
        Assert.Equal(91, Assert.Single(saved.Order.OrderDetails).WhatsAppSuggestionMessageId);
        Assert.IsType<ConflictObjectResult>(await controller.SaveCommercialDraft(11, request, default));
        request.ExpectedVersion = saved.Version;
        request.Order.OrderDetails.Add(request.Order.OrderDetails[0]);
        await Assert.ThrowsAsync<BusinessException>(() => controller.SaveCommercialDraft(11, request, default));
        Assert.Single(DraftPayload(await controller.GetCommercialDraft(11, default)).Order.OrderDetails);
        Assert.Empty(await db.Orders.ToListAsync());
    }

    [Fact]
    public async Task Catalog_cart_suggests_only_verified_skus_with_customer_quantities_and_current_prices()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = "Arroces", StorefrontRole = "rice" });
        db.Products.Add(new Product { Id = 26, CategoryId = 4, Name = "Arroz paisa Personal", Price = 19000 });
        db.WhatsAppMessages.Add(new WhatsAppMessage
        {
            Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, Type = WhatsAppMessageType.Text,
            AiProcessingError = WhatsAppCatalogCart.ManualReview, TextBody = "Carrito de WhatsApp",
            RawPayload = """
                {"type":"order","order":{"catalog_id":"catalog-1","text":"Arroz paisa personal sin chicharrón",
                "product_items":[{"product_retailer_id":"personal","quantity":"2","item_price":"18000","currency":"COP"},
                {"product_retailer_id":"unmapped","quantity":"1","item_price":"19000","currency":"COP"}]}}
                """
        });
        await db.SaveChangesAsync();
        var options = new WhatsAppCloudOptions { CatalogProductIds = new() { ["catalog-1"] = new() { ["personal"] = 26 } } };
        var controller = CreateController(db, cloudOptions: options);
        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await controller.GetProductSuggestions(11, new([91]), default)).Value).Data!;
        var suggestion = Assert.Single(Assert.Single(result.Messages).Suggestions);
        Assert.Equal(("add", 26, 2, 19000), (suggestion.Kind, suggestion.ProductId, suggestion.Quantity, suggestion.UnitPrice));

        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var request = new WhatsAppDraftWriteDto { SessionId = started.SessionId, ExpectedVersion = started.Version,
            Order = new() { BranchId = 1, OrderDetails = [
                new() { ProductId = 26, Quantity = 2, UnitPrice = 19000, WhatsAppSuggestionMessageId = 91 }
            ] } };
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, request, default));
        Assert.Equal(91, Assert.Single(saved.Order.OrderDetails).WhatsAppSuggestionMessageId);
        Assert.Empty(await db.Orders.ToListAsync());
    }

    [Fact]
    public async Task Product_suggestions_use_public_menu_prices_and_skip_internal_gifts()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        db.ProductCategories.AddRange(
            new ProductCategory { Id = 5, BranchId = 1, Name = "Adiciones", StorefrontRole = "addition" },
            new ProductCategory { Id = 6, BranchId = 1, Name = "Regalos", StorefrontRole = "hidden" });
        db.Products.AddRange(
            new Product { Id = 39, CategoryId = 5, Name = "Chicharrón 250 gr", Price = 12000 },
            new Product { Id = 94, CategoryId = 6, Name = "Chicharron 250g", Price = 0 },
            new Product { Id = 93, CategoryId = 6, Name = "Gaseosa litro y medio", Price = 0 });
        db.WhatsAppMessages.AddRange(
            new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, TextBody = "Un chicharrón 250g" },
            new WhatsAppMessage { Id = 92, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound, TextBody = "Gaseosa litro y medio" });
        await db.SaveChangesAsync();

        var result = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(Assert.IsType<OkObjectResult>(
            await CreateController(db).GetProductSuggestions(11, new([91, 92]), default)).Value).Data!;
        var product = Assert.Single(result.Messages.Single(row => row.MessageId == 91).Suggestions);
        Assert.Equal((39, 12000, 1), (product.ProductId, product.UnitPrice, product.Quantity));
        Assert.Empty(result.Messages.Single(row => row.MessageId == 92).Suggestions);
    }

    [Theory]
    [InlineData("Arroz Paisa con Chicharrón", true, "paisacon")]
    [InlineData("Arroz Paisa", true, "paisasin")]
    [InlineData("Arroz Ropa Vieja con Chicharrón", true, "ropaviejacon")]
    [InlineData("Arroz Ropa Vieja", true, "ropaviejasin")]
    [InlineData("Arroz Carbonara", true, "carbonara")]
    [InlineData("Arroz Ranchero", true, "ranchero")]
    [InlineData("Arroz Vegetariano", true, "vegetariano")]
    [InlineData("Papas a la francesa", false, "papas")]
    [InlineData("Yuca", false, "yucas")]
    [InlineData("Pan", false, null)]
    public void Catalog_shortcuts_use_the_commercial_family(string name, bool isRice, string? shortcut) =>
        Assert.Equal(shortcut, WhatsAppCommercialDraft.ProductChoiceShortcut(name, isRice));

    [Theory]
    [InlineData("Arroz Paisa", 5, false, false, false, false)]
    [InlineData("Papas a la francesa", 2, false, false, false, false)]
    [InlineData("Yuca", 2, false, false, false, false)]
    [InlineData("Arroz Paisa", 5, true, false, false, false)]
    [InlineData("Ropa Vieja", 2, false, true, false, false)]
    [InlineData("Ropa Vieja", 2, true, true, false, false)]
    [InlineData("Ropa Vieja", 2, false, true, true, false)]
    [InlineData("Ropa Vieja", 2, true, true, true, false)]
    [InlineData("Ropa Vieja", 2, false, true, false, true)]
    [InlineData("Ropa Vieja", 2, false, true, true, true)]
    [InlineData("Ropa Vieja", 2, true, true, true, true)]
    public async Task Product_choices_use_catalog_prices_and_apply_once_to_the_target(
        string name, int count, bool priceChanged, bool contextual, bool priceOffer, bool taken)
    {
        const int groupId = 3;
        const string recipient = "573121234567";
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 2, 7);
        var conversation = await db.WhatsAppConversations.SingleAsync();
        conversation.PhoneNumber = recipient;
        conversation.LastCustomerMessageAt = DateTime.UtcNow;
        db.CommercialProfiles.Add(new CommercialProfile { Id = groupId, BranchId = 1, Name = name });
        var isRice = count == 5;
        var selectedVariant = priceOffer ? "Arroz carbonara Familiar" : "Arroz ropa vieja con chicharrón Súper";
        var firstPrice = priceOffer ? 58000 : contextual ? 77000 : 5000;
        var selectedPrice = priceOffer ? 58000 : contextual ? 84000 : 10000;
        var choiceGroup = priceOffer ? WhatsAppProductSuggestions.PriceChoiceGroupId : groupId;
        const int orderId = 351;
        db.ProductCategories.Add(new ProductCategory { Id = 4, BranchId = 1, Name = name,
            StorefrontRole = isRice || contextual ? "rice" : "addition" });
        if (contextual)
        {
            db.CommercialProfiles.Add(new CommercialProfile { Id = groupId + 1, BranchId = 1, Name = priceOffer ? "Carbonara" : "Ropa Vieja Chich" });
            db.Products.AddRange(
                new Product { Id = 1, CategoryId = 4, CommercialProfileId = groupId, Name = priceOffer ? "Arroz ropa vieja Familiar" : "Arroz ropa vieja Súper",
                    Price = firstPrice, ServesPeopleMin = 7, ServesPeopleMax = 9 },
                new Product { Id = 2, CategoryId = 4, CommercialProfileId = groupId + 1, Name = selectedVariant,
                    Price = selectedPrice, ServesPeopleMin = 7, ServesPeopleMax = 9 });
            db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 91, ConversationId = 11, Direction = WhatsAppMessageDirection.Inbound,
                TextBody = priceOffer ? "Dos de $58.000" : "Dos cajas de 7 porciones ropa vieja" });
        }
        else
        {
            for (var i = 1; i <= count; i++)
                db.Products.Add(new Product { Id = i, CategoryId = 4, CommercialProfileId = groupId,
                    Name = $"{name} {i}", StorefrontVariantLabel = $"Tamaño {i}", Price = 5000 * i,
                    ServesPeopleMin = isRice ? i : null, ServesPeopleMax = isRice ? i + 1 : null });
        }
        await db.SaveChangesAsync();

        string? optionId = null;
        var cloud = new Mock<IWhatsAppCloudClient>();
        cloud.Setup(x => x.SendListMessageAsync("phone", "token", recipient, It.Is<string>(body => body.Contains(name)), "Ver opciones",
            It.IsAny<IReadOnlyList<WhatsAppListOption>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string _, string _, IReadOnlyList<WhatsAppListOption> rows, CancellationToken _) =>
            {
                Assert.True(isRice);
                Assert.Equal(5, rows.Count);
                Assert.Equal("Tamaño 2", rows[1].Title);
                Assert.Equal("$10.000 · 2–3 personas", rows[1].Description);
                optionId = rows[1].Id;
                return new(true, "product-prompt", null);
            });
        cloud.Setup(x => x.SendReplyButtonsMessageAsync("phone", "token", recipient, It.Is<string>(body => body.Contains(priceOffer ? "$58.000" : name)),
            It.IsAny<IReadOnlyList<WhatsAppReplyButton>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string body, IReadOnlyList<WhatsAppReplyButton> buttons, CancellationToken _) =>
            {
                Assert.False(isRice);
                Assert.Equal(2, buttons.Count);
                if (taken) Assert.Contains($"pedido #{orderId} ya fue tomado", body);
                Assert.Equal(priceOffer ? "Carbonara Familiar" : contextual ? "Con chicharrón" : "Tamaño 2 · $10.000", buttons[1].Title);
                if (priceOffer)
                    Assert.Equal("Ropa Vieja Familiar", buttons[0].Title);
                else if (contextual)
                {
                    Assert.Equal("Sin chicharrón", buttons[0].Title);
                    Assert.Contains("Ropa Vieja · Súper", body);
                    Assert.Contains("Sin chicharrón · $77.000", body);
                    Assert.Contains("Con chicharrón · $84.000", body);
                }
                optionId = buttons[1].Id;
                return new(true, "product-prompt", null);
            });
        var controller = CreateController(db, cloud: cloud.Object);
        var groups = Assert.IsType<ApiResponse<WhatsAppProductChoiceGroupDto[]>>(
            Assert.IsType<OkObjectResult>(await controller.GetCommercialProductGroups(default)).Value).Data;
        Assert.Contains(groups!, group => group.Name == name && group.Id == groupId);
        var draft = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = draft.SessionId, ExpectedVersion = draft.Version,
            Order = new() { BranchId = 2, Type = OrderType.Delivery, Notes = "Mantener nota del cajero",
                OrderDetails = [new() { ProductId = 1, Quantity = 3, UnitPrice = firstPrice }] },
            Editor = JsonSerializer.SerializeToElement(new { orderItems = new[] { new { productId = 1, quantity = 3 } } })
        }, default));
        var request = new WhatsAppDraftWriteDto { SessionId = saved.SessionId, ExpectedVersion = saved.Version };
        var initialTotal = 3 * firstPrice + 1000;
        if (taken)
        {
            if (!await db.Users.AnyAsync(x => x.Id == 7))
                db.Users.Add(new User { Id = 7, BranchId = 1, Role = UserRole.Cashier });
            var session = await db.WhatsAppCommerceSessions.SingleAsync(x => x.Id == saved.SessionId);
            db.Orders.Add(new Order
            {
                Id = orderId, WhatsAppConversationId = 11, BranchId = 2, OriginBranchId = 1, TakenById = 7,
                Type = OrderType.Delivery, Status = OrderStatus.Taken, Subtotal = firstPrice * 3, Total = initialTotal,
                DeliveryFee = 3000, DiscountTotal = 2000, PaidInStoreCashAmount = 10000,
                Notes = "Mantener nota del cajero",
                OrderDetails = [new OrderDetail { ProductId = 1, Quantity = 3, UnitPrice = firstPrice,
                    Subtotal = firstPrice * 3 - 2000, Discount = 2000 }]
            });
            session.Status = "completed";
            session.CommercialStatus = "order_taken";
            session.OrderId = orderId;
            await db.SaveChangesAsync();
            Assert.Equal(orderId, DraftPayload(await controller.GetCommercialDraft(11, default)).TakenOrderId);
            Assert.IsType<ConflictObjectResult>((await controller.SendCommercialProductChoices(11, choiceGroup, request, default)).Result);
            request.TakenOrderId = orderId;
        }
        if (contextual)
        {
            var result = Assert.IsType<OkObjectResult>(await controller.GetProductSuggestions(11, new([91]), default));
            var suggestions = Assert.IsType<ApiResponse<WhatsAppProductSuggestionsDto>>(result.Value).Data!;
            var offer = Assert.Single(Assert.Single(suggestions.Messages).Suggestions);
            Assert.Equal("choices", offer.Kind);
            Assert.Equal(2, offer.Quantity);
            Assert.Equal(choiceGroup, offer.ChoiceGroupId);
            if (priceOffer)
            {
                Assert.Equal(new[] { "Ropa Vieja Familiar", "Carbonara Familiar" }, offer.ChoiceOptions!.Select(option => option.Name));
                request.ProductChoiceSource = new(91, offer.ChoiceIndex!.Value, offer.ProductId!.Value, [1]);
                Assert.IsType<BadRequestObjectResult>((await controller.SendCommercialProductChoices(11, choiceGroup, request, default)).Result);
            }
            request.ProductChoiceSource = new(91, offer.ChoiceIndex!.Value, offer.ProductId!.Value,
                offer.ChoiceOptions?.Select(option => option.ProductId).ToArray());
        }
        var sent = await controller.SendCommercialProductChoices(11, choiceGroup, request, default);
        Assert.IsType<OkObjectResult>(sent.Result);
        Assert.NotNull(optionId);
        if (priceChanged)
        {
            (await db.Products.SingleAsync(x => x.Id == 2)).Price = 11000;
            await db.SaveChangesAsync();
        }

        var processor = new WhatsAppWebhookProcessor(db, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow),
            cloud.Object, Mock.Of<IWhatsAppNotificationService>(), Mock.Of<IFirebaseGcsStorage>(), Options.Create(new FirebaseStorageOptions()),
            Options.Create(new WhatsAppAiOrchestratorOptions()), NullLogger<WhatsAppWebhookProcessor>.Instance,
            new WhatsAppAttentionService(), Mock.Of<IWhatsAppAiWorkQueue>(), Mock.Of<IWhatsAppAutomaticMessageSender>(),
            Mock.Of<IBranchBusinessHoursService>(), null!, null!, TestTenantContext.Default);
        var replyType = isRice ? "list_reply" : "button_reply";
        string Payload(string id) => JsonSerializer.Serialize(new
        {
            entry = new[] { new { changes = new[] { new { field = "messages", value = new
            {
                metadata = new { phone_number_id = "phone" },
                messages = new[] { new {
                    from = recipient, id, type = "interactive", context = new { id = "product-prompt" },
                    interactive = new Dictionary<string, object> { ["type"] = replyType,
                        [replyType] = new { id = optionId, title = "Tamaño 2" } }
                } }
            } } } } }
        });
        await processor.ProcessAsync(new WhatsAppWebhookEvent(), Payload("product-answer-1"), default);
        await processor.ProcessAsync(new WhatsAppWebhookEvent(), Payload("product-answer-1"), default);
        await processor.ProcessAsync(new WhatsAppWebhookEvent(), Payload("product-answer-2"), default);
        var loaded = DraftPayload(await controller.GetCommercialDraft(11, default));
        if (taken)
        {
            Assert.Equal(saved.Version, loaded.Version);
            Assert.Single(loaded.Order.OrderDetails);
            var final = await db.Orders.Include(x => x.OrderDetails).SingleAsync(x => x.Id == orderId);
            Assert.Equal(OrderStatus.Taken, final.Status);
            Assert.Equal(initialTotal + (priceChanged ? 0 : selectedPrice * 2), final.Total);
            Assert.Equal(3000, final.DeliveryFee);
            Assert.Equal(2000, final.DiscountTotal);
            Assert.Equal(10000, final.PaidInStoreCashAmount);
            Assert.Equal(priceChanged ? 1 : 2, final.OrderDetails.Count);
            var applied = await db.WhatsAppMessages.SingleAsync(x => x.WhatsAppMessageId == "product-answer-1");
            Assert.Equal(priceChanged ? "order_product_unavailable" : WhatsAppCommercialDraft.ProductApplied, applied.AiProcessingError);
            if (!priceChanged)
            {
                var chosen = Assert.Single(final.OrderDetails, x => x.ProductId == 2);
                Assert.Equal(2, chosen.Quantity);
                using var raw = JsonDocument.Parse(applied.RawPayload!);
                Assert.Equal(final.Total, raw.RootElement.GetProperty("_posTakenOrderChoice").GetProperty("total").GetInt32());
            }
            return;
        }
        Assert.Equal(saved.Version + (priceChanged ? 0 : 1), loaded.Version);
        Assert.Equal(2, loaded.Order.BranchId);
        Assert.Equal("Mantener nota del cajero", loaded.Order.Notes);
        Assert.Equal(3, loaded.Order.OrderDetails[0].Quantity);
        Assert.Equal(priceChanged ? 1 : 2, loaded.Order.OrderDetails.Count);
        if (!priceChanged)
        {
            var chosen = loaded.Order.OrderDetails[1];
            Assert.Equal((2, contextual ? 2 : 1, selectedPrice), (chosen.ProductId, chosen.Quantity, chosen.UnitPrice));
            Assert.Equal(contextual ? selectedVariant : $"{name} 2", chosen.WhatsAppProductChoice?.Name);
            Assert.Equal(2, loaded.Editor!.Value.GetProperty("orderItems")[1].GetProperty("productId").GetInt32());
        }
        Assert.Empty(db.Orders);
    }

    [Theory]
    [InlineData(2, null, null, null)]
    [InlineData(7, null, null, null)]
    [InlineData(7, "coverage", null, null)]
    [InlineData(7, "old_context", null, null)]
    [InlineData(7, "newer_prompt", null, null)]
    [InlineData(7, "manual_address", null, null)]
    [InlineData(2, null, "phone", null)]
    [InlineData(2, null, "bsuid", null)]
    [InlineData(2, null, "unrelated", null)]
    [InlineData(2, null, "ambiguous", null)]
    [InlineData(2, null, null, "shared_line")]
    [InlineData(2, null, null, "own_line")]
    [InlineData(2, null, null, "reply_only")]
    [InlineData(2, "ended_assistance", null, "shared_line")]
    public async Task Address_choice_uses_current_order_coverage_and_only_the_linked_prompt(int count, string? stale,
        string? unlinked, string? assistance)
    {
        var recipient = unlinked == "bsuid" ? "CO.address-test" : "573121234567";
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 2, 7);
        var conversation = await db.WhatsAppConversations.SingleAsync();
        conversation.PhoneNumber = unlinked == "bsuid" ? null : recipient;
        conversation.WhatsAppUserId = unlinked == "bsuid" ? recipient : null;
        conversation.CustomerId = unlinked is null ? 20 : null;
        conversation.LastCustomerMessageAt = DateTime.UtcNow;
        var dispatchBranch = assistance is "shared_line" or "own_line" ? 1 : 2;
        var surcharge = assistance switch { "shared_line" => 4000, "own_line" => 5500, _ => 0 };
        WhatsAppBranchAssistance? agreement = null;
        if (assistance is not null)
        {
            var ownLine = assistance == "own_line";
            conversation.BranchId = ownLine ? 1 : 2;
            conversation.BranchLineId = ownLine ? 41 : 42;
            conversation.ChannelSettingId = conversation.OperationalBranchId = null;
            (await db.WhatsAppChannelSettings.SingleAsync()).PhoneNumberId = "central";
            db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting
            {
                Id = 42, BranchId = 2, PhoneNumberId = ownLine ? "source" : "phone", AccessToken = "token",
                IsActive = true, IsVerified = true, CoexistenceEnabled = true
            });
            if (ownLine)
                db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting
                {
                    Id = 41, BranchId = 1, PhoneNumberId = "phone", AccessToken = "token",
                    IsActive = true, IsVerified = true, CoexistenceEnabled = true
                });
            agreement = new WhatsAppBranchAssistance { SourceBranchId = 2, ReceivingBranchId = 1, BranchLineId = 42,
                Status = "active", ReceiverDispatches = dispatchBranch == 1, DeliverySurcharge = surcharge };
            db.WhatsAppBranchAssistances.Add(agreement);
            await SeedCommercialCatalogAsync(db);
        }
        db.Customers.Add(new Customer { Id = 20, Name = "Cliente de pruebas",
            Phone1 = unlinked == "unrelated" ? "3120000000" : "3121234567", WhatsAppUserId = conversation.WhatsAppUserId, Active = true });
        if (unlinked == "ambiguous")
            db.Customers.Add(new Customer { Id = 21, Name = "Número compartido", Phone1 = "3121234567", Active = true });
        for (var i = 1; i <= count + 1; i++)
        {
            db.Addresses.Add(new Address { Id = i, CustomerId = 20, AddressText = $"Calle {i} # 1-2", AdditionalInfo = "A3" });
            db.AddressBranches.Add(new AddressBranch { AddressId = i, BranchId = i <= count ? 2 : 1, DeliveryFee = 3500, IsCovered = true });
        }
        await db.SaveChangesAsync();
        string? optionId = null;
        var sendCount = 0;
        var cloud = new Mock<IWhatsAppCloudClient>();
        cloud.Setup(x => x.SendListMessageAsync("phone", "token", recipient, It.IsAny<string>(), "Ver direcciones",
                It.IsAny<IReadOnlyList<WhatsAppListOption>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string _, string _, IReadOnlyList<WhatsAppListOption> rows, CancellationToken _) =>
            {
                Assert.True(count > 3);
                Assert.Equal(count, rows.Count);
                optionId = rows[0].Id;
                return new(true, $"prompt-{++sendCount}", null);
            });
        cloud.Setup(x => x.SendReplyButtonsMessageAsync("phone", "token", recipient, It.IsAny<string>(),
                It.IsAny<IReadOnlyList<WhatsAppReplyButton>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string _, IReadOnlyList<WhatsAppReplyButton> buttons, CancellationToken _) =>
            {
                Assert.True(count <= 3);
                Assert.Equal(count, buttons.Count);
                optionId = buttons[0].Id;
                return new(true, $"prompt-{++sendCount}", null);
            });
        var controller = CreateController(db, cloud: cloud.Object);
        var draft = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = draft.SessionId, ExpectedVersion = draft.Version,
            Order = new() { BranchId = dispatchBranch, CustomerId = 20, Type = OrderType.Delivery, Notes = "Conservar este pedido",
                WhatsAppConversationId = assistance is not null ? 11 : null,
                WhatsAppAssistanceSourceBranchId = assistance == "own_line" ? 2 : null, GuestName = "Cliente",
                OrderDetails = assistance is not null ? [new() { ProductId = 31, Quantity = 1, UnitPrice = 10000 }] : [] },
            Editor = JsonSerializer.SerializeToElement(new { addressId = (int?)null, orderItems = new[] { 41 } })
        }, default));
        var request = new WhatsAppDraftWriteDto { SessionId = saved.SessionId, ExpectedVersion = saved.Version };
        var sent = await controller.SendCommercialAddressChoices(11, request, default);
        if (unlinked is "unrelated" or "ambiguous")
        {
            Assert.IsType<BadRequestObjectResult>(sent.Result);
            Assert.Equal(0, sendCount);
            Assert.Null(conversation.CustomerId);
            return;
        }
        Assert.IsType<OkObjectResult>(sent.Result);

        Assert.Equal(20, conversation.CustomerId);
        Assert.Equal(1, sendCount);
        Assert.NotNull(optionId);
        var clickedOption = optionId;
        var session = await db.WhatsAppCommerceSessions.SingleAsync();
        if (stale == "ended_assistance") agreement!.Status = "ended";
        if (stale == "coverage") (await db.AddressBranches.SingleAsync(x => x.AddressId == 1)).IsCovered = false;
        if (stale == "newer_prompt") Assert.IsType<OkObjectResult>((await controller.SendCommercialAddressChoices(11, request, default)).Result);
        if (stale == "manual_address")
        {
            var changed = WhatsAppCommercialDraft.Read(session);
            changed.AddressId = 2;
            WhatsAppCommercialDraft.Write(session, changed);
        }
        await db.SaveChangesAsync();

        var processor = new WhatsAppWebhookProcessor(db, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow),
            cloud.Object, Mock.Of<IWhatsAppNotificationService>(), Mock.Of<IFirebaseGcsStorage>(), Options.Create(new FirebaseStorageOptions()),
            Options.Create(new WhatsAppAiOrchestratorOptions()), NullLogger<WhatsAppWebhookProcessor>.Instance,
            new WhatsAppAttentionService(), Mock.Of<IWhatsAppAiWorkQueue>(), Mock.Of<IWhatsAppAutomaticMessageSender>(),
            Mock.Of<IBranchBusinessHoursService>(), null!, null!, TestTenantContext.Default);
        var replyType = count <= 3 ? "button_reply" : "list_reply";
        var payload = JsonSerializer.Serialize(new
        {
            entry = new[] { new { changes = new[] { new { field = "messages", value = new
            {
                metadata = new { phone_number_id = "phone" },
                messages = new[] { new {
                    from = conversation.PhoneNumber, from_user_id = conversation.WhatsAppUserId, id = "chosen-test", type = "interactive",
                    context = new { id = stale == "old_context" ? "another-prompt" : "prompt-1" },
                    interactive = new Dictionary<string, object> { ["type"] = replyType,
                        [replyType] = new { id = clickedOption, title = "Dirección 1" } }
                } }
            } } } } }
        });
        await processor.ProcessAsync(new WhatsAppWebhookEvent(), payload, default);
        await processor.ProcessAsync(new WhatsAppWebhookEvent(), payload, default);
        Assert.Equal(20, conversation.CustomerId);
        var updated = WhatsAppCommercialDraft.Read(session);
        Assert.Equal(stale is null ? 1 : stale == "manual_address" ? 2 : (int?)null, updated.AddressId);
        Assert.Equal(stale is null ? 3500 : (int?)null, updated.DeliveryFee);
        Assert.Equal(saved.Version + (stale is null ? 1 : 0), session.Version);
        Assert.Equal("Conservar este pedido", updated.Notes);
        using var editor = JsonDocument.Parse(session.EditorJson!);
        Assert.Equal(41, editor.RootElement.GetProperty("orderItems")[0].GetInt32());
        if (stale is null) Assert.Equal("Calle 1 # 1-2", editor.RootElement.GetProperty("addressDescription").GetString());
        Assert.Single(db.WhatsAppMessages.Where(x => x.Direction == WhatsAppMessageDirection.Inbound));
        if (assistance is null || stale is not null)
        {
            Assert.Empty(db.Orders);
            return;
        }
        var sender = CommercialSender(db, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow));
        request.ExpectedVersion = session.Version;
        var quote = Assert.IsType<ApiResponse<WhatsAppDraftQuoteDto>>(Assert.IsType<OkObjectResult>(
            await controller.CommercialDraftAction(11, "quote", request, sender.Object, default)).Value).Data!;
        Assert.Empty(quote.Errors);
        Assert.Equal(13500, quote.Total);
        request.ReviewedFingerprint = quote.Fingerprint;
        var confirmed = DraftPayload(await controller.CommercialDraftAction(11, "confirm", request, sender.Object, default));
        var order = await db.Orders.Include(x => x.OrderDetails).SingleAsync(x => x.Id == confirmed.OrderId);
        Assert.Equal((dispatchBranch, 1, 2), (order.BranchId, order.AddressId.GetValueOrDefault(), order.WhatsAppAssistanceSourceBranchId.GetValueOrDefault()));
        Assert.Equal(3500 + surcharge, order.DeliveryFee);
        Assert.Equal(surcharge, order.DiscountTotal);
        Assert.Equal(13500, order.Total);
        Assert.Equal(2800m + surcharge, DeliverymanSettlementCycleHelper.PayableDeliveryFee(order.DeliveryFee!.Value, surcharge, .8m));
        if (dispatchBranch == 2) return;

        (await db.AddressBranches.SingleAsync(x => x.AddressId == 2)).DeliveryFee = 5000;
        await db.SaveChangesAsync();
        var clock = Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow);
        var mapper = new MapperConfiguration(config => config.AddMaps(typeof(CreateOrderCommand).Assembly),
            NullLoggerFactory.Instance).CreateMapper();
        var orderRepository = new Mock<IOrderRepository>();
        orderRepository.Setup(x => x.GetByIdWithDetailsAsync(order.Id, It.IsAny<CancellationToken>())).ReturnsAsync(order);
        orderRepository.Setup(x => x.UpdateAsync(order, It.IsAny<CancellationToken>())).ReturnsAsync(order);
        var editorHandler = new UpdateOrderHandler(orderRepository.Object, db, Mock.Of<IAddressRepository>(),
            Mock.Of<IBankPaymentRepository>(), Mock.Of<IReservationDepositRepository>(), mapper,
            Mock.Of<ICurrentUser>(x => x.Id == 7 && x.Role == "Cashier" && x.BranchId == dispatchBranch),
            new OrderBusinessRulesService(clock), Mock.Of<IOrderNotificationService>(), clock);
        var updatedOrder = await editorHandler.Handle(new() { Id = order.Id, Order = new() { AddressId = 2 } }, default);
        Assert.Equal(2, updatedOrder.AddressId);
        Assert.Equal(5000 + surcharge, updatedOrder.DeliveryFee);
        Assert.Equal(surcharge, updatedOrder.DiscountTotal);
        Assert.Equal(15000, updatedOrder.Total);
        orderRepository.Verify(x => x.UpdateAsync(order, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, null, 1)]
    [InlineData(true, 2, 2)]
    [InlineData(true, null, 0)]
    public async Task New_order_defaults_to_the_branch_attending_the_conversation(bool central, int? operationalBranchId, int expected)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, operationalBranchId, 7);
        if (!central)
        {
            (await db.WhatsAppConversations.SingleAsync()).ChannelSettingId = null;
            db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { BranchId = 1, PhoneNumberId = "branch", IsActive = true, IsVerified = true });
            await db.SaveChangesAsync();
        }
        var started = DraftPayload(await CreateController(db).StartCommercialDraft(11, new(), default));
        Assert.Equal(expected, started.Order.BranchId);
    }

    [Fact]
    public async Task Older_branch_draft_without_destination_can_be_loaded_and_quoted_for_its_branch()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, null, 7);
        (await db.WhatsAppConversations.SingleAsync()).ChannelSettingId = null;
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { BranchId = 1, PhoneNumberId = "branch", IsActive = true, IsVerified = true });
        await db.SaveChangesAsync();
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var stored = await db.WhatsAppCommerceSessions.SingleAsync();
        WhatsAppCommercialDraft.Write(stored, new() { Type = OrderType.Delivery });
        await db.SaveChangesAsync();

        var loaded = DraftPayload(await controller.GetCommercialDraft(11, default));
        Assert.Equal(started.AttemptId, loaded.AttemptId);
        Assert.Equal(1, loaded.Order.BranchId);
        var quoted = await controller.CommercialDraftAction(11, "quote",
            new() { SessionId = loaded.SessionId, ExpectedVersion = loaded.Version }, null!, default);
        var quote = Assert.IsType<ApiResponse<WhatsAppDraftQuoteDto>>(Assert.IsType<OkObjectResult>(quoted).Value).Data!;
        Assert.DoesNotContain("Selecciona la sucursal que prepara.", quote.Errors);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, true)]
    public async Task Remote_quote_uses_shared_catalog_and_destination_inventory(int destinationStock, bool available)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        await SeedCommercialCatalogAsync(db);
        var category = await db.ProductCategories.SingleAsync();
        category.BranchId = 1;
        var product = await db.Products.SingleAsync();
        product.InventoryEnabled = true;
        product.InventoryControlMode = InventoryControlMode.Strict;
        db.AddRange(new Expense { Id = 1, Name = "Arroz", TracksInventory = true, InventoryActive = true },
            new ProductExpenseRequirement { ProductId = product.Id, ExpenseId = 1, BaseQuantity = 1 },
            new InventoryBalance { BranchId = 1, ExpenseId = 1, QuantityOnHand = 100 },
            new InventoryBalance { BranchId = 2, ExpenseId = 1, QuantityOnHand = destinationStock });
        await db.SaveChangesAsync();
        var inventory = new SenorArroz.Application.Features.Inventory.Services.InventoryService(db,
            Mock.Of<ICurrentUser>(x => x.Id == 7 && x.Role == "Cashier" && x.BranchId == 1),
            TestTenantContext.Default, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow),
            Mock.Of<IBranchContext>(x => x.EffectiveBranchId == 1));
        var controller = CreateController(db, inventory: inventory);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = started.SessionId, ExpectedVersion = started.Version,
            Order = new() { BranchId = 2, GuestName = "Recoge en destino", Type = OrderType.Onsite,
                OrderDetails = [new() { ProductId = product.Id, Quantity = 2, UnitPrice = product.Price }] }
        }, default));
        var result = await controller.CommercialDraftAction(11, "quote", new()
            { SessionId = saved.SessionId, ExpectedVersion = saved.Version }, null!, default);
        var quote = Assert.IsType<ApiResponse<WhatsAppDraftQuoteDto>>(Assert.IsType<OkObjectResult>(result).Value).Data!;
        Assert.Equal(available, quote.Errors.Count == 0);
        Assert.Equal(20000, quote.Total);
        Assert.Empty(db.Orders);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shared_draft_retains_remote_destination_and_all_editor_data_across_attention_transfer(bool central)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var conversation = await db.WhatsAppConversations.SingleAsync();
        if (!central)
        {
            conversation.ChannelSettingId = null;
            db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { BranchId = 1, PhoneNumberId = "branch", IsActive = true, IsVerified = true });
        }
        await SeedCommercialCatalogAsync(db);
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var request = new WhatsAppDraftWriteDto
        {
            SessionId = started.SessionId, ExpectedVersion = started.Version, AttentionVersion = 0,
            Order = new() { BranchId = 2, GuestName = "Recoge remoto", Type = OrderType.Reservation,
                ReservedFor = DateTime.UtcNow.AddDays(1), PrepareAt = DateTime.UtcNow.AddDays(1).AddHours(-1),
                Notes = "Sin cubiertos", OrderDetails = [new() { ProductId = 31, Quantity = 2, UnitPrice = 10000, Notes = "Sin cebolla" }],
                BankPayments = [new() { BankId = 41, Amount = 5000 }], FreeDeliveryRequested = true,
                AppliedBenefitType = OrderBenefitType.Manual, ManualBenefitReason = "Cortesía aprobada" },
            Editor = JsonSerializer.SerializeToElement(new { customerName = "Cliente", billingRecipient = new { name = "Facturación" }, tabId = "editor-a" })
        };
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, request, default));
        Assert.Equal(2, saved.Order.BranchId);
        Assert.Equal(1, conversation.OperationalBranchId);
        Assert.Equal(1, conversation.BranchId);
        Assert.Equal(7, conversation.AssignedUserId);
        Assert.Equal("Sin cebolla", Assert.Single(saved.Order.OrderDetails).Notes);
        Assert.Equal(5000, Assert.Single(saved.Order.BankPayments).Amount);
        Assert.Equal("Facturación", saved.Editor!.Value.GetProperty("billingRecipient").GetProperty("name").GetString());
        Assert.IsType<ConflictObjectResult>(await controller.SaveCommercialDraft(11, request, default));
        conversation.AssignedUserId = 8;
        conversation.AttentionRevision++;
        await db.SaveChangesAsync();
        request.ExpectedVersion = saved.Version;
        Assert.IsType<ConflictObjectResult>(await controller.SaveCommercialDraft(11, request, default));
        request.AttentionVersion = 1;
        var restored = DraftPayload(await CreateController(db, 8).GetCommercialDraft(11, default));
        Assert.Equal(saved.AttemptId, restored.AttemptId);
        Assert.Equal(2, restored.Order.BranchId);
        Assert.Empty(db.Orders);
    }

    [Fact]
    public async Task Shared_schedule_can_expire_between_quote_and_confirmation()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        await SeedCommercialCatalogAsync(db);
        var minute = new DateTime(2026, 12, 7, 20, 0, 0, DateTimeKind.Utc);
        var clock = new FakeClock(minute.AddSeconds(59));
        var controller = CreateController(db, clock: clock);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = started.SessionId, ExpectedVersion = started.Version,
            Order = new() { BranchId = 2, GuestName = "Cliente", Type = OrderType.Reservation,
                PrepareAt = minute, ReservedFor = minute.AddHours(1),
                OrderDetails = [new() { ProductId = 31, Quantity = 1, UnitPrice = 10000 }] },
        }, default));
        var sender = CommercialSender(db, clock);
        var request = new WhatsAppDraftWriteDto { SessionId = saved.SessionId, ExpectedVersion = saved.Version };
        async Task<WhatsAppDraftQuoteDto> QuoteAsync() =>
            Assert.IsType<ApiResponse<WhatsAppDraftQuoteDto>>(Assert.IsType<OkObjectResult>(
                await controller.CommercialDraftAction(11, "quote", request, sender.Object, default)).Value).Data!;

        var quote = await QuoteAsync();
        Assert.Empty(quote.Errors);
        request.ReviewedFingerprint = quote.Fingerprint;
        clock.UtcNow = minute.AddMinutes(1);

        var expiredQuote = await QuoteAsync();
        Assert.Contains("La hora de preparación ya pasó.", expiredQuote.Errors);
        Assert.NotEqual(quote.Fingerprint, expiredQuote.Fingerprint);
        var error = await Assert.ThrowsAsync<BusinessException>(() =>
            controller.CommercialDraftAction(11, "confirm", request, sender.Object, default));
        Assert.Equal("order_schedule_in_past", error.Code);
        Assert.Equal(saved.Version, DraftPayload(await controller.GetCommercialDraft(11, default)).Version);
        Assert.Empty(db.Orders);
    }

    [Fact]
    public async Task Shared_confirmation_creates_one_order_without_queueing_a_whatsapp_message()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        await SeedCommercialCatalogAsync(db);
        var conversation = await db.WhatsAppConversations.SingleAsync();
        conversation.NeedsHumanResponse = true;
        await db.SaveChangesAsync();
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = started.SessionId, ExpectedVersion = started.Version,
            Order = new() { BranchId = 2, GuestName = "Cliente remoto", Type = OrderType.Onsite,
                OrderDetails = [new() { ProductId = 31, Quantity = 2, UnitPrice = 10000 }] }
        }, default));
        var sender = CommercialSender(db, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow));
        var request = new WhatsAppDraftWriteDto { SessionId = saved.SessionId, ExpectedVersion = saved.Version };
        var confirmed = DraftPayload(await controller.CommercialDraftAction(11, "confirm", request, sender.Object, default));
        var replay = DraftPayload(await controller.CommercialDraftAction(11, "confirm", request, sender.Object, default));
        Assert.Equal(confirmed.OrderId, replay.OrderId);
        var order = Assert.Single(db.Orders);
        Assert.Equal("whatsapp", order.OrderSource);
        Assert.Equal(2, order.BranchId);
        Assert.Equal(1, order.OriginBranchId);
        Assert.Equal(7, order.TakenById);
        Assert.Equal(saved.AttemptId.ToString("D"), order.PosCreationKey);
        Assert.Equal("order_taken", confirmed.CommercialStatus);
        Assert.Null(confirmed.ConfirmationStatus);
        Assert.Empty(db.WhatsAppCommerceOutboxMessages);
        Assert.Empty(db.WhatsAppMessages);
        Assert.True(conversation.NeedsHumanResponse);
        sender.Verify(x => x.Send(It.IsAny<CreateOrderCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Pedido #71 confirmado. Total: $20,000. Seguimos atendiéndote por este chat.", false)]
    [InlineData("Pedido #71 confirmado por $20.000. La sede asignada continuará contigo por este chat.", true)]
    public async Task Only_self_service_confirmations_remain_visible_and_retryable(string body, bool selfService)
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var session = await db.WhatsAppCommerceSessions.SingleAsync();
        session.Status = "completed";
        session.OrderId = 71;
        var message = new WhatsAppCommerceOutboxMessage
        {
            ConversationId = 11, EventKey = "whatsapp-order-created:71", Body = body,
            Status = "failed", LastError = "provider_rejected_retryable"
        };
        db.WhatsAppCommerceOutboxMessages.Add(message);
        await db.SaveChangesAsync();

        var loaded = DraftPayload(await controller.GetCommercialDraft(11, default));
        Assert.Equal(selfService ? "failed" : null, loaded.ConfirmationStatus);
        var request = new WhatsAppDraftWriteDto { SessionId = started.SessionId, ExpectedVersion = loaded.Version };
        if (selfService)
            Assert.Equal("pending", DraftPayload(await controller.CommercialDraftAction(11, "retry-message", request, null!, default)).ConfirmationStatus);
        else
            await Assert.ThrowsAsync<BusinessException>(() => controller.CommercialDraftAction(11, "retry-message", request, null!, default));
        Assert.Equal(selfService ? "pending" : "failed", message.Status);
    }

    [Fact]
    public async Task Internal_notes_never_become_messages_and_new_attempt_preserves_cancelled_history()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var sender = new Mock<ISender>();
        var request = new WhatsAppDraftWriteDto { SessionId = started.SessionId, ExpectedVersion = started.Version, Note = "Solo asesores" };
        var noted = DraftPayload(await controller.CommercialDraftAction(11, "note", request, sender.Object, default));
        Assert.Equal("Solo asesores", Assert.Single(noted.InternalNotes).Text);
        Assert.Empty(db.WhatsAppMessages);
        Assert.Empty(db.WhatsAppCommerceOutboxMessages);
        request.ExpectedVersion = noted.Version;
        var cancelled = DraftPayload(await controller.CommercialDraftAction(11, "cancel", request, sender.Object, default));
        request.ExpectedVersion = cancelled.Version;
        var next = DraftPayload(await controller.StartCommercialDraft(11, request, default));
        Assert.NotEqual(started.AttemptId, next.AttemptId);
        Assert.Equal(2, await db.WhatsAppCommerceSessions.CountAsync());
        Assert.Equal("no_sale", (await db.WhatsAppCommerceSessions.SingleAsync(x => x.Id == started.SessionId)).CommercialStatus);
        Assert.Empty(next.InternalNotes);
    }

    [Fact]
    public async Task Destination_coverage_and_payment_changes_require_review_and_direct_order_creation_cannot_bypass_shared_revision()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, 1, 7);
        await SeedCommercialCatalogAsync(db);
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var dto = new CreateOrderDto { BranchId = 2, WhatsAppConversationId = 11, Type = OrderType.Onsite, GuestName = "Cliente",
            OrderDetails = [new() { ProductId = 31, Quantity = 1, UnitPrice = 10000 }], BankPayments = [new() { BankId = 99, Amount = 5000 }] };
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new() { SessionId = started.SessionId, ExpectedVersion = started.Version, Order = dto }, default));
        var sender = CommercialSender(db, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow));
        var request = new WhatsAppDraftWriteDto { SessionId = saved.SessionId, ExpectedVersion = saved.Version };
        var quote = Assert.IsType<ApiResponse<WhatsAppDraftQuoteDto>>(Assert.IsType<OkObjectResult>(await controller.CommercialDraftAction(11, "quote", request, sender.Object, default)).Value).Data!;
        Assert.Contains(quote.Errors, x => x.Contains("bancos"));
        await Assert.ThrowsAsync<BusinessException>(() => controller.CommercialDraftAction(11, "confirm", request, sender.Object, default));
        await Assert.ThrowsAsync<BusinessException>(() => CreateOrderHandler(db, 7, 1).Handle(new() { Order = dto }, default));
        Assert.Empty(db.Orders);
    }

    [Fact]
    public async Task Shared_confirmation_revalidates_benefit_expiry_after_review_without_creating_an_order()
    {
        await using var db = CreateDb(); await SeedCentralConversationAsync(db, 1, 7); await SeedCommercialCatalogAsync(db);
        var promotion = new DailyPromotion { Id = 51, BranchId = 2, Type = DailyPromotionType.PercentageDiscount,
            DiscountPercentage = 10, IsActive = true, StartsAt = DateTime.UtcNow.AddDays(-1), EndsAt = DateTime.UtcNow.AddHours(1) };
        db.DailyPromotions.Add(promotion); await db.SaveChangesAsync();
        var controller = CreateController(db);
        var started = DraftPayload(await controller.StartCommercialDraft(11, new(), default));
        var saved = DraftPayload(await controller.SaveCommercialDraft(11, new()
        {
            SessionId = started.SessionId, ExpectedVersion = started.Version,
            Order = new() { BranchId = 2, Type = OrderType.Onsite, GuestName = "Recoge", AppliedBenefitType = OrderBenefitType.DailyPromotion,
                AppliedBenefitSourceId = 51, OrderDetails = [new() { ProductId = 31, Quantity = 1, UnitPrice = 10000, Discount = 1000 }] }
        }, default));
        var sender = CommercialSender(db, Mock.Of<IClock>(x => x.UtcNow == DateTime.UtcNow));
        var request = new WhatsAppDraftWriteDto { SessionId = saved.SessionId, ExpectedVersion = saved.Version };
        var quoted = Assert.IsType<ApiResponse<WhatsAppDraftQuoteDto>>(Assert.IsType<OkObjectResult>(await controller.CommercialDraftAction(11, "quote", request, sender.Object, default)).Value).Data!;
        Assert.Empty(quoted.Errors);
        promotion.IsActive = false; await db.SaveChangesAsync();
        request.ReviewedFingerprint = quoted.Fingerprint;
        await Assert.ThrowsAsync<BusinessException>(() => controller.CommercialDraftAction(11, "confirm", request, sender.Object, default));
        Assert.Empty(db.Orders); Assert.Empty(db.WhatsAppCommerceOutboxMessages);
        sender.Verify(x => x.Send(It.IsAny<CreateOrderCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static WhatsAppCommercialDraftDto DraftPayload(IActionResult result) =>
        Assert.IsType<ApiResponse<WhatsAppCommercialDraftDto>>(Assert.IsType<OkObjectResult>(result).Value).Data!;

    private static async Task SeedCommercialCatalogAsync(SenorArroz.Infrastructure.Data.ApplicationDbContext db)
    {
        db.Users.Add(new User { Id = 7, BranchId = 1, Name = "Asesor", Email = "local@example.invalid", Role = UserRole.Cashier });
        db.ProductCategories.Add(new ProductCategory { Id = 30, BranchId = 2, Name = "Arroces" });
        db.Products.Add(new Product { Id = 31, CategoryId = 30, Name = "Arroz", Price = 10000, Active = true });
        db.Banks.Add(new Bank { Id = 41, BranchId = 2, Name = "Banco destino" });
        await db.SaveChangesAsync();
    }

    internal static Mock<ISender> CommercialSender(SenorArroz.Infrastructure.Data.ApplicationDbContext db, IClock clock, int actor = 7)
    {
        var mapper = new MapperConfiguration(config => config.AddMaps(typeof(CreateOrderCommand).Assembly), NullLoggerFactory.Instance).CreateMapper();
        var handler = new CreateOrderHandler(new OrderRepository(db, clock), db, mapper,
            Mock.Of<ICurrentUser>(x => x.Id == actor && x.Role == "Cashier" && x.BranchId == 1), Mock.Of<IOrderNotificationService>(), clock,
            branchContext: Mock.Of<IBranchContext>(x => x.EffectiveBranchId == 1));
        var sender = new Mock<ISender>();
        sender.Setup(x => x.Send(It.IsAny<CreateOrderCommand>(), It.IsAny<CancellationToken>()))
            .Returns((CreateOrderCommand command, CancellationToken ct) => handler.Handle(command, ct));
        return sender;
    }
}

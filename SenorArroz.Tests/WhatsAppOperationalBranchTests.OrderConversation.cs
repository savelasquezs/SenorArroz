using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SenorArroz.API.Services;
using SenorArroz.Domain.Services;
using SenorArroz.Application.Options;
using SenorArroz.Infrastructure.Repositories;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Orders.Services;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public sealed partial class WhatsAppOperationalBranchTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task Reservation_confirmation_uses_the_branch_line_today_and_deduplicates_each_order(
        bool hasExtras, bool hasLinkedUserId, bool hasConflictingPhone)
    {
        await using var db = CreateDb();
        await VerifyReservationConfirmationAsync(db, hasExtras, hasLinkedUserId, hasConflictingPhone);
    }

    internal static async Task VerifyReservationConfirmationAsync(ApplicationDbContext db,
        bool hasExtras, bool hasLinkedUserId, bool hasConflictingPhone)
    {
        await SeedCentralConversationAsync(db, 1, 7);
        const string numberId = "4008724282488249";
        const string templateName = "confirmacion_reserva_del_dia";
        const string localCustomerPhone = "3001234567";
        const string customerPhone = "573001234567";
        var now = new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc);
        var delivery = new DateTime(2026, 12, 8, 17, 30, 0, DateTimeKind.Utc);
        var date = new DateOnly(2026, 12, 8);
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { Id = 2, TenantId = 1, BranchId = 1,
            PhoneNumberId = numberId, BusinessAccountId = "account", AccessToken = "test-token",
            IsActive = true, IsVerified = true, CoexistenceEnabled = true });
        db.Customers.Add(new Customer { Id = 12, TenantId = 1, BranchId = 1, Name = "Cliente", Active = true, Phone1 = localCustomerPhone });
        db.Addresses.Add(new Address { Id = 20, TenantId = 1, CustomerId = 12, AddressText = "Dirección de prueba" });
        db.ProductCategories.Add(new ProductCategory { Id = 10, TenantId = 1, BranchId = 1, Name = "Productos" });
        var reservation = Reservation(25, 1, delivery);
        if (hasLinkedUserId)
        {
            reservation.WhatsAppConversationId = 21;
            db.CustomerPhones.Add(new CustomerPhone { TenantId = 1, CustomerId = 12, PhoneNormalized = localCustomerPhone, IsPrimary = true });
            db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 21, TenantId = 1, BranchId = 1,
                BranchLineId = 2, CustomerId = 12, WhatsAppUserId = "CO.reservation-customer" });
        }
        if (hasConflictingPhone)
            db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 22, TenantId = 1, BranchId = 1,
                BranchLineId = 2, PhoneNumber = customerPhone });
        AddProduct(10, "Arroz especial", 2);
        if (hasExtras)
        {
            AddProduct(11, "Gaseosa 1,5 L", 1);
            AddProduct(12, "Chicharrón", 2);
            AddProduct(13, "Agua", 1);
        }
        var cancelled = Reservation(26, 1, delivery);
        cancelled.Status = OrderStatus.Cancelled;
        var pickup = Reservation(27, 1, delivery);
        pickup.AddressId = null;
        pickup.OrderDetails.Add(new OrderDetail { Id = 17, TenantId = 1, ProductId = 10, Quantity = 1 });
        db.Orders.AddRange(reservation, cancelled, pickup, Reservation(28, 1, delivery.AddDays(1)), Reservation(29, 2, delivery));
        await db.SaveChangesAsync();

        var cloud = new Mock<IWhatsAppCloudClient>(MockBehavior.Strict);
        cloud.Setup(x => x.GetMessageTemplatesAsync("account", "test-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudTemplateSyncResult(true, [
                new("approved", templateName, "es_CO", "UTILITY", "APPROVED",
                    """[{"type":"BODY","text":"Productos:\n• {{1}}\n• {{2}}\n• {{3}}\nTotal con domicilio: {{4}}. Hoy a las {{5}}."}]""")], null));
        cloud.Setup(x => x.SendTemplateMessageAsync(numberId, "test-token", customerPhone, templateName,
            "es_CO", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudSendResult(true, "wamid.confirmation", null));
        var controller = CreateController(db, cloud: cloud.Object, clock: Mock.Of<IClock>(x => x.UtcNow == now));

        var batch = Read(await controller.GetReservationConfirmations(default));
        Assert.Equal(date, batch.Date);
        Assert.Equal(new[] { 25, 27 }, batch.OrderIds);
        Assert.Equal("skipped", Read(await controller.SendReservationConfirmation(27, new(date), default)).Status);
        Assert.Equal("skipped", Read(await controller.SendReservationConfirmation(29, new(date), default)).Status);
        var result = Read(await controller.SendReservationConfirmation(25, new(date), default));
        if (hasConflictingPhone)
        {
            Assert.Equal("failed", result.Status);
            Assert.Empty(db.WhatsAppMessages);
            cloud.Verify(x => x.SendTemplateMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            return;
        }
        Assert.Equal("sent", result.Status);
        Assert.Equal("alreadySent", Read(await controller.SendReservationConfirmation(25, new(date), default)).Status);

        var message = await db.WhatsAppMessages.Include(x => x.Conversation).SingleAsync();
        Assert.Equal(2, message.Conversation.BranchLineId);
        if (hasLinkedUserId)
        {
            Assert.Equal(21, message.ConversationId);
            Assert.Single(db.WhatsAppConversations.Where(x => x.BranchLineId == 2));
        }
        Assert.Equal("wamid.confirmation", message.WhatsAppMessageId);
        Assert.Contains(hasExtras ? "• 2 × Arroz especial\n• 1 × Gaseosa 1,5 L\n• 2 × Chicharrón · 1 × Agua"
            : "• 2 × Arroz especial\n• —\n• —", message.TextBody);
        Assert.Contains("$61.000", message.TextBody);
        Assert.Contains("12:30", message.TextBody);
        cloud.Verify(x => x.SendTemplateMessageAsync(numberId, "test-token", customerPhone, templateName,
            "es_CO", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once);

        var admin = CreateController(db, branchId: 2, role: "Superadmin", cloud: cloud.Object, clock: Mock.Of<IClock>(x => x.UtcNow == now));
        Assert.Equal(new[] { 25, 27, 29 }, Read(await admin.GetReservationConfirmations(default)).OrderIds);

        void AddProduct(int id, string name, int quantity)
        {
            var product = new Product { Id = id, TenantId = 1, CategoryId = 10, Name = name };
            db.Products.Add(product);
            reservation.OrderDetails.Add(new OrderDetail { Id = id, TenantId = 1, Product = product, ProductId = id, Quantity = quantity });
        }

        static Order Reservation(int id, int branch, DateTime date) => new()
        {
            Id = id, TenantId = 1, BranchId = branch, TakenById = 7, CustomerId = 12, AddressId = 20,
            Type = OrderType.Reservation, Status = OrderStatus.Taken, ReservedFor = date, Total = 61000, DeliveryFee = 6000
        };

        static T Read<T>(ActionResult<ApiResponse<T>> response) =>
            Assert.IsType<ApiResponse<T>>(Assert.IsType<OkObjectResult>(response.Result).Value).Data!;
    }

    [Fact]
    public async Task Reservation_buttons_verify_only_the_matching_current_reservation()
    {
        await using var db = CreateDb();
        await VerifyReservationButtonsAsync(db);
    }

    internal static async Task VerifyReservationButtonsAsync(ApplicationDbContext db)
    {
        await SeedCentralConversationAsync(db, 1, 7);
        if (!db.Database.IsRelational())
            db.Users.Add(new User { Id = 7, TenantId = 1, BranchId = 1, Role = UserRole.Cashier,
                Name = "Caja", Email = "cashier@demo.test", Phone = "3010000007" });
        const string line = "4008724282488249";
        const string template = "confirmacion_reserva_del_dia_v2";
        const string phone = "573001234567";
        var now = new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc);
        var clock = new Mock<IClock>();
        clock.SetupGet(x => x.UtcNow).Returns(() => now);
        var date = new DateOnly(2026, 12, 8);
        db.WhatsAppBranchSettings.Add(new() { Id = 2, TenantId = 1, BranchId = 1, PhoneNumberId = line,
            BusinessAccountId = "account", AccessToken = "token", IsActive = true, IsVerified = true, CoexistenceEnabled = true });
        db.Customers.Add(new() { Id = 12, TenantId = 1, BranchId = 1, Name = "Cliente", Phone1 = "3001234567" });
        db.Addresses.Add(new() { Id = 20, TenantId = 1, CustomerId = 12, AddressText = "Dirección de prueba" });
        db.ProductCategories.Add(new() { Id = 10, TenantId = 1, BranchId = 1, Name = "Productos" });
        db.Products.Add(new() { Id = 10, TenantId = 1, CategoryId = 10, Name = "Arroz especial" });
        foreach (var id in new[] { 25, 30, 31 })
            db.Orders.Add(new() { Id = id, TenantId = 1, BranchId = 1, TakenById = 7, CustomerId = 12, AddressId = id == 25 ? 20 : null,
                Type = OrderType.Reservation, Status = OrderStatus.Taken, ReservedFor = now.AddMinutes(-30), Total = 61000,
                OrderDetails = [new() { TenantId = 1, ProductId = 10, Quantity = 2 }] });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var cloud = new Mock<IWhatsAppCloudClient>(MockBehavior.Strict);
        var body = new { type = "BODY", text = "Productos:\n{{1}}\n{{2}}\n{{3}}\nEn total serían {{4}}. Está programada para {{5}} a las {{6}}.\nSelecciona una opción" };
        var buttons = new { type = "BUTTONS", buttons = new[] {
            new { type = "QUICK_REPLY", text = "Sí, está bien" }, new { type = "QUICK_REPLY", text = "No, quiero modificar" }
        } };
        var components = JsonSerializer.Serialize(new object[] { body, buttons });
        cloud.Setup(x => x.GetMessageTemplatesAsync("account", "token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatsAppCloudTemplateSyncResult(true, [new("approved", template, "es_CO", "UTILITY", "APPROVED", components)], null));
        var sends = new List<IReadOnlyList<string>>();
        cloud.Setup(x => x.SendReplyTemplateMessageAsync(line, "token", phone, template, "es_CO",
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string _, string _, IReadOnlyList<string> parameters,
                IReadOnlyList<string> replies, CancellationToken _) =>
            {
                Assert.Equal("2 × Arroz especial", parameters[0]);
                Assert.Equal(6, parameters.Count);
                Assert.Equal(sends.Count == 0 ? "$61.000 con el domicilio incluido" : "$61.000", parameters[3]);
                Assert.Equal(sends.Count == 0 ? "entregar" : "recoger en la sede Centro", parameters[4]);
                Assert.Contains("7:30", parameters[5]);
                Assert.Equal(2, replies.Count);
                sends.Add(replies);
                return sends.Count == 3
                    ? new WhatsAppCloudSendResult(false, null, "Meta WhatsApp timeout: test")
                    : new WhatsAppCloudSendResult(true, $"wamid.prompt{sends.Count}", null);
            });

        var controller = CreateController(db, cloud: cloud.Object, clock: clock.Object,
            cloudOptions: new WhatsAppCloudOptions { ReservationConfirmationButtonsEnabled = true });
        Assert.Equal("sent", await Send(25));
        Assert.Equal("sent", await Send(30));
        Assert.Equal("review", await Send(31));
        Assert.Equal("review", await Send(31));
        Assert.Equal(3, sends.Count);
        var notifications = new Mock<IOrderNotificationService>();
        var processor = new WhatsAppWebhookProcessor(db, clock.Object,
            cloud.Object, Mock.Of<IWhatsAppNotificationService>(), Mock.Of<IFirebaseGcsStorage>(),
            Options.Create(new FirebaseStorageOptions()), Options.Create(new WhatsAppAiOrchestratorOptions()),
            NullLogger<WhatsAppWebhookProcessor>.Instance, new WhatsAppAttentionService(), Mock.Of<IWhatsAppAiWorkQueue>(),
            Mock.Of<IWhatsAppAutomaticMessageSender>(), Mock.Of<IBranchBusinessHoursService>(), null!, null!,
            TestTenantContext.Default, orderNotifications: notifications.Object);

        var start = now;
        await Reply("wrong-context", 0, true, "wamid.prompt2", 1);
        await Reply("wrong-phone", 0, true, "wamid.prompt1", 2, "573001234568");
        Assert.Equal(ReservationVerification.AwaitingReply, await State(25));
        await Reply("yes", 0, true, "wamid.prompt1", 4);
        await Reply("change", 1, false, "wamid.prompt2", 5);
        await Reply("change", 1, false, "wamid.prompt2", 5);
        await Reply("old-yes", 1, true, "wamid.prompt2", 3);
        await Reply("accepted-after-timeout", 2, true, "wamid.recovered", 6);
        Assert.Equal(ReservationVerification.VerifiedWhatsApp, await State(25));
        Assert.Equal(ReservationVerification.ChangesRequested, await State(30));
        Assert.Equal(ReservationVerification.VerifiedWhatsApp, await State(31));
        notifications.Verify(n => n.NotifyOrderManagementChanged(25, 1, 1, It.IsAny<long>()), Times.Once);

        var pending = await new OrderRepository(db, clock.Object).SearchOrdersAsync(branchId: 1, type: OrderType.Reservation,
            pendingReservationVerification: true, page: 1, pageSize: 1);
        Assert.Equal(1, pending.TotalCount);
        Assert.Equal(30, Assert.Single(pending.Items).Id);

        var version = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 30)).ManagementVersion;
        var otherCashier = CreateController(db, branchId: 2, clock: clock.Object);
        Assert.IsType<NotFoundResult>(await otherCashier.VerifyReservationByPhone(30, new(version), default));
        Assert.IsType<ConflictObjectResult>(await controller.VerifyReservationByPhone(30, new(version + 1), default));
        Assert.IsType<NoContentResult>(await controller.VerifyReservationByPhone(30, new(version, 1), default));
        Assert.Equal(ReservationVerification.VerifiedPhone, await State(30));
        Assert.Equal(7, (await db.ReservationVerifications.AsNoTracking().SingleAsync(v => v.OrderId == 30)).VerifiedByUserId);

        if (db.Database.IsRelational())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE order_detail SET quantity = quantity + 1 WHERE order_id = 25");
            Assert.Equal(ReservationVerification.Reconfirm, await State(25));
            await Reply("stale-button", 0, true, "wamid.prompt1", 8);
            Assert.Equal(ReservationVerification.Reconfirm, await State(25));
        }

        async Task<string> Send(int id)
        {
            db.ChangeTracker.Clear();
            var result = await controller.SendReservationConfirmation(id, new(date), default);
            return Assert.IsType<ApiResponse<WhatsAppManualOperations.ReservationConfirmationResult>>(
                Assert.IsType<OkObjectResult>(result.Result).Value).Data!.Status;
        }

        async Task<string> State(int id) =>
            (await db.ReservationVerifications.AsNoTracking().SingleAsync(v => v.OrderId == id)).Status;

        async Task Reply(string id, int send, bool yes, string context, int seconds, string sender = phone)
        {
            now = now.AddSeconds(1);
            var payload = JsonSerializer.Serialize(new
            {
                entry = new[] { new { changes = new[] { new { field = "messages", value = new
                {
                    metadata = new { phone_number_id = line },
                    messages = new[] { new
                    {
                        from = sender, id, type = "button", context = new { id = context },
                        timestamp = new DateTimeOffset(start.AddSeconds(seconds)).ToUnixTimeSeconds().ToString(),
                        button = new { payload = sends[send][yes ? 0 : 1], text = yes ? "Sí, está bien" : "No, quiero modificar" }
                    } }
                } } } } }
            });
            db.ChangeTracker.Clear();
            await processor.ProcessAsync(new WhatsAppWebhookEvent(), payload, default);
        }
    }

    [Fact]
    public async Task Order_deliveryman_contact_prefers_matching_work_phone_and_requires_customer_chat()
    {
        await using var db = CreateDb();
        await VerifyOrderDeliverymanContactAsync(db);
    }

    internal static async Task VerifyOrderDeliverymanContactAsync(ApplicationDbContext db)
    {
        await SeedCentralConversationAsync(db, 1, 7);
        var now = new DateTime(2026, 11, 23, 15, 0, 0, DateTimeKind.Utc);
        var source = await db.WhatsAppConversations.SingleAsync();
        source.LastCustomerMessageAt = now.AddMinutes(-10);
        db.Users.AddRange(
            new User { Id = 20, BranchId = 2, Role = UserRole.Deliveryman, Name = "Ana", Email = "ana@demo.test", Phone = "3010000020" },
            new User { Id = 21, BranchId = 2, Role = UserRole.Deliveryman, Name = "Luis", Email = "luis@demo.test", Phone = "3010000021" });
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { Id = 4, BranchId = 1, PhoneNumberId = "other-demo-line",
            IsActive = true, IsVerified = true, CoexistenceEnabled = true });
        db.WhatsAppConversations.AddRange(
            new WhatsAppConversation { Id = 12, BranchId = 1, ChannelSettingId = 1, PhoneNumber = "3010000050" },
            new WhatsAppConversation { Id = 13, BranchId = 1, BranchLineId = 4, PhoneNumber = "573010000050" });
        var workSession = Session(50, 20, now.AddHours(-2));
        db.DeliveryWorkSessions.Add(workSession);
        db.DeliveryWorkPhones.Add(new DeliveryWorkPhone { BranchId = 2, Phone = "573010000050", DeviceInstallationId = "equipo" });
        db.DeliveryRoutes.Add(new DeliveryRoute { Id = 40, BranchId = 2, DeliverymanId = 20, WorkSessionId = 50,
            LastAssignmentAtUtc = now.AddMinutes(-20) });
        var order = new Order { Id = 25, BranchId = 2, OriginBranchId = 1, DeliveryManId = 20, DeliveryRouteId = 40,
            TakenById = 20, Status = OrderStatus.OnTheWay, Type = OrderType.Delivery, WhatsAppConversationId = source.Id };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        var controller = CreateController(db, clock: Mock.Of<IClock>(x => x.UtcNow == now),
            cloud: new Mock<IWhatsAppCloudClient>(MockBehavior.Strict).Object);
        var orders = OrderConversationOrders(db);

        var work = await Read();
        Assert.Equal(12, work.ConversationId);
        Assert.Contains("https://wa.me/573010000050", work.ShareText);
        Assert.IsType<NotFoundResult>((await controller.GetOrderDeliverymanContact(25, 12, orders, default)).Result);
        await Assert.ThrowsAsync<BranchAccessDeniedException>(() =>
            controller.GetOrderDeliverymanContact(25, source.Id, OrderConversationOrders(db, 3), default));

        source.LastCustomerMessageAt = now.AddHours(-25);
        await db.SaveChangesAsync();
        Assert.Equal(12, (await Read()).ConversationId);
        Assert.Null((await Read()).ShareText);

        source.LastCustomerMessageAt = now;
        workSession.Close(now.AddMinutes(-5), DeliveryWorkSessionEndReason.UserChange);
        db.DeliveryWorkSessions.Add(Session(51, 21, now.AddMinutes(-5)));
        await db.SaveChangesAsync();
        var personal = await Read();
        Assert.Null(personal.ConversationId);
        Assert.NotNull(personal.ChatUnavailableReason);
        Assert.Contains("https://wa.me/573010000020", personal.ShareText);
        Assert.Empty(await db.WhatsAppMessages.ToListAsync());

        order.Status = OrderStatus.Delivered;
        await db.SaveChangesAsync();
        var delivered = await Read();
        Assert.Null(delivered.ConversationId);
        Assert.Null(delivered.ShareText);

        async Task<WhatsAppDeliverymanContactDto> Read() =>
            Assert.IsType<ApiResponse<WhatsAppDeliverymanContactDto>>(Assert.IsType<OkObjectResult>(
                (await controller.GetOrderDeliverymanContact(25, source.Id, orders, default)).Result).Value).Data!;
        static DeliveryWorkSession Session(int id, int driverId, DateTime at) => new()
        {
            Id = id, BranchId = 2, DeliverymanId = driverId, DeviceInstallationId = "equipo", DevicePlatform = "android",
            StartedAt = at, AutoCloseAt = at.AddHours(8), LastCommunicationAt = at,
        };
    }

    [Theory]
    [InlineData("(300) 123-4567", "573001234567")]
    [InlineData("+57 300 123 4567", "3001234567")]
    [InlineData("+1 415 555 2671", "14155552671")]
    [InlineData(null, null)]
    [InlineData("6041234567", null)]
    public async Task Order_conversation_resolves_exact_contact(string? contactPhone, string? chatPhone)
    {
        await using var db = CreateDb();
        await SeedStarterLine(db);
        await SeedOrderContact(db, contactPhone, "@Cliente.Arroz");
        db.WhatsAppConversations.AddRange(
            new WhatsAppConversation { Id = 12, TenantId = 1, BranchId = 1, BranchLineId = 4,
                PhoneNumber = chatPhone, WhatsAppUsername = "@cliente.arroz", WhatsAppUserId = "CO.exact" },
            new WhatsAppConversation { Id = 13, TenantId = 1, BranchId = 1, BranchLineId = 4,
                PhoneNumber = chatPhone is null ? null : $"{chatPhone}8", WhatsAppUsername = "@cliente.arroz2",
                WhatsAppUserId = "CO.similar" });
        await db.SaveChangesAsync();

        var result = await CreateController(db).GetOrderConversation(25, OrderConversationOrders(db), default);

        Assert.Equal(new WhatsAppOrderConversationDto("existing", ConversationId: 12), ConversationLookupData(result));
    }

    [Fact]
    public async Task Order_conversation_prefers_the_link_and_reports_ambiguous_unlinked_matches()
    {
        await using var db = CreateDb();
        await SeedCentralConversationAsync(db, operationalBranchId: 1, assignedUserId: 7);
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { Id = 4, TenantId = 1, BranchId = 1,
            IsActive = true, IsVerified = true, CoexistenceEnabled = true });
        db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 12, TenantId = 1, BranchId = 1, BranchLineId = 4,
            PhoneNumber = "573000000000" });
        await SeedOrderContact(db, "3000000000");
        var controller = CreateController(db);
        var orders = OrderConversationOrders(db);

        var ambiguous = await controller.GetOrderConversation(25, orders, default);
        Assert.Equal(new WhatsAppOrderConversationDto("ambiguous"), ConversationLookupData(ambiguous));

        var order = await db.Orders.SingleAsync();
        order.WhatsAppConversationId = 11;
        await db.SaveChangesAsync();
        Assert.Equal(new WhatsAppOrderConversationDto("existing", ConversationId: 11),
            ConversationLookupData(await controller.GetOrderConversation(25, orders, default)));

        var linked = await db.WhatsAppConversations.SingleAsync(c => c.Id == 11);
        linked.OperationalBranchId = 2;
        linked.AssignedUserId = 8;
        await db.SaveChangesAsync();
        Assert.Equal(new WhatsAppOrderConversationDto("unavailable"),
            ConversationLookupData(await controller.GetOrderConversation(25, orders, default)));
    }

    [Fact]
    public async Task Order_conversation_offers_prefill_for_accessible_orders_without_sending()
    {
        await using var db = CreateDb();
        await SeedStarterLine(db);
        await SeedOrderContact(db, "300 123 4567");
        var order = await db.Orders.SingleAsync();
        order.BranchId = 2;
        order.OriginBranchId = 1;
        await db.SaveChangesAsync();
        var cloud = new Mock<IWhatsAppCloudClient>(MockBehavior.Strict);
        var controller = CreateController(db, cloud: cloud.Object);

        var result = await controller.GetOrderConversation(25, OrderConversationOrders(db), default);
        Assert.Equal(new WhatsAppOrderConversationDto("start", Phone: "+573001234567", BranchId: 1), ConversationLookupData(result));
        Assert.Empty(await db.WhatsAppConversations.ToListAsync());
        Assert.Empty(await db.WhatsAppMessages.ToListAsync());

        await Assert.ThrowsAsync<BranchAccessDeniedException>(() =>
            controller.GetOrderConversation(25, OrderConversationOrders(db, 3), default));
    }

    private static async Task SeedOrderContact(ApplicationDbContext db, string? phone, string? username = null)
    {
        db.Customers.Add(new Customer { Id = 12, TenantId = 1, BranchId = 1, Name = "Cliente", Phone1 = phone,
            WhatsAppUsername = username, Active = true });
        db.Orders.Add(new Order { Id = 25, TenantId = 1, BranchId = 1, TakenById = 7, CustomerId = 12,
            Type = OrderType.Delivery, Status = OrderStatus.Taken });
        await db.SaveChangesAsync();
    }

    private static OrderManagementService OrderConversationOrders(ApplicationDbContext db, int branchId = 1)
    {
        var user = Mock.Of<ICurrentUser>(u => u.Id == 7 && u.BranchId == branchId && u.Role == "Cashier" && u.TenantId == 1);
        var branch = new Mock<IBranchContext>();
        branch.SetupGet(x => x.EffectiveBranchId).Returns(branchId);
        branch.Setup(x => x.EnsureAccess(It.Is<int>(id => id != branchId))).Throws<BranchAccessDeniedException>();
        return new(db, user, branch.Object, Mock.Of<IClock>());
    }

    private static WhatsAppOrderConversationDto ConversationLookupData(ActionResult<ApiResponse<WhatsAppOrderConversationDto>> result) =>
        Assert.IsType<ApiResponse<WhatsAppOrderConversationDto>>(Assert.IsType<OkObjectResult>(result.Result).Value).Data!;
}

using AutoMapper;
using SenorArroz.Application.Features.AppPayments.Commands;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using SenorArroz.Application.Common.Behaviors;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Inventory.Services;
using SenorArroz.Application.Features.Orders.Commands;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Features.Orders.Queries;
using SenorArroz.Application.Features.Orders.Services;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;
using Testcontainers.PostgreSql;

namespace SenorArroz.Tests;

/// <summary>Real row locks, immutable provenance trigger and transaction ownership; no production database.</summary>
public sealed class RemoteOrderManagementPostgreSqlTests : IAsyncLifetime
{
    private PostgreSqlContainer? postgres;
    private string? serverConnectionString;
    private string? temporaryDatabaseName;
    private DbContextOptions<ApplicationDbContext> options = null!;
    private sealed record Actor(int BranchId = 1, string Role = "Cashier") : ICurrentUser
    {
        public int Id => 70;
        public int TenantId => 1;
        public bool IsAuthenticated => true;
    }
    private sealed class Clock : IClock { public DateTime UtcNow => new(2026, 10, 12, 17, 0, 0, DateTimeKind.Utc); }
    private sealed class Snapshot(long version) : IOrderMutationContext
    {
        public (int OrderId, long Version)? Expected => (10, version);
        public void Complete(int orderId, long newVersion) { }
    }
    private ApplicationDbContext Db() => new(options, currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
    public async Task InitializeAsync()
    {
        string connectionString;
        var sharedConnectionString = Environment.GetEnvironmentVariable("FLOW_POSTGRES_TEST_CONNECTION");
        if (!string.IsNullOrWhiteSpace(sharedConnectionString))
        {
            // Never initialize or reset the supplied database. Each test owns a fresh database.
            temporaryDatabaseName = $"remote_orders_test_{Guid.NewGuid():N}";
            var builder = new NpgsqlConnectionStringBuilder(sharedConnectionString) { Database = "postgres", Pooling = false };
            serverConnectionString = builder.ConnectionString;
            await using var server = new NpgsqlConnection(serverConnectionString);
            await server.OpenAsync();
            await new NpgsqlCommand($"CREATE DATABASE {temporaryDatabaseName}", server).ExecuteNonQueryAsync();
            builder.Database = temporaryDatabaseName;
            connectionString = builder.ConnectionString;
        }
        else
        {
            postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await postgres.StartAsync();
            connectionString = postgres.GetConnectionString();
        }
        options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options;
        await using var db = Db();
        await db.Database.EnsureCreatedAsync();
        var script = FindScript();
        // Running twice also validates additive/idempotent deployment instructions.
        await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(script));
        await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(script));
        db.Tenants.Add(new Tenant { Id = 1, Name = "Remote test", Slug = "remote-test" });
        db.Branches.AddRange(new Branch { Id = 1, Name = "Origen", Address = "A", Phone1 = "3000000000" },
            new Branch { Id = 2, Name = "Destino", Address = "B", Phone1 = "3000000001" });
        db.Users.Add(new User { Id = 70, BranchId = 1, Name = "Caja", Email = "remote@test.local", PasswordHash = "x", Role = UserRole.Cashier });
        db.Orders.Add(new Order { Id = 10, BranchId = 2, OriginBranchId = 1, TakenById = 70,
            Type = OrderType.Onsite, Status = OrderStatus.Taken, StatusTimes = "{}", ManagementVersion = 1 });
        await db.SaveChangesAsync();
    }
    public async Task DisposeAsync()
    {
        if (serverConnectionString is not null && temporaryDatabaseName is not null)
        {
            await using var server = new NpgsqlConnection(serverConnectionString);
            await server.OpenAsync();
            await new NpgsqlCommand($"DROP DATABASE IF EXISTS {temporaryDatabaseName} WITH (FORCE)", server).ExecuteNonQueryAsync();
        }
        if (postgres is not null) await postgres.DisposeAsync();
    }
    private static string FindScript()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "SenorArroz.Infrastructure", "Scripts", "add_remote_order_management.sql");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("Remote-order schema script not found");
    }
    private static OrderMutationBehavior<T, OrderDto> Pipeline<T>(ApplicationDbContext db, long version = 1) where T : notnull =>
        new(db, new Actor(), new TestBranchContext(1), Mock.Of<IOrderNotificationService>(),
            NullLogger<OrderMutationBehavior<T, OrderDto>>.Instance, new Snapshot(version), new Clock());
    private static IMapper Mapper()
    {
        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map(It.IsAny<UpdateOrderDto>(), It.IsAny<Order>()))
            .Returns((UpdateOrderDto input, Order target) => { target.Notes = input.Notes; return target; });
        mapper.Setup(m => m.Map<OrderDto>(It.IsAny<object>())).Returns((object source) =>
        {
            var order = (Order)source;
            return new OrderDto { Id = order.Id, BranchId = order.BranchId, OriginBranchId = order.OriginBranchId,
                ManagementVersion = order.ManagementVersion, Status = order.Status };
        });
        mapper.Setup(m => m.Map<OrderWithDetailsDto>(It.IsAny<object>()))
            .Returns((object source) => new OrderWithDetailsDto { Id = ((Order)source).Id, BranchId = ((Order)source).BranchId });
        mapper.Setup(m => m.Map<List<OrderDto>>(It.IsAny<object>()))
            .Returns((object source) => ((IEnumerable<Order>)source)
                .Select(order => new OrderDto { Id = order.Id, BranchId = order.BranchId }).ToList());
        return mapper.Object;
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Kitchen_ready_is_atomic_and_consumes_prints_and_notifies_once()
    {
        await using var db = Db();
        var product = new Product { Category = new ProductCategory { BranchId = 2, Name = "Bebidas" },
            Name = "Agua", Price = 3000, InventoryEnabled = true, InventoryControlMode = InventoryControlMode.Strict };
        var expense = new Expense { Category = new ExpenseCategory { Name = "Insumos" },
            Name = "Botella", TracksInventory = true, InventoryActive = true };
        db.AddRange(product, expense);
        await db.SaveChangesAsync();
        db.Add(new ProductExpenseRequirement { ProductId = product.Id, ExpenseId = expense.Id, BaseQuantity = 1 });
        db.Add(new InventoryBalance { BranchId = 2, ExpenseId = expense.Id, QuantityOnHand = 0 });
        db.Add(new OrderDetail { OrderId = 10, ProductId = product.Id, Quantity = 1, UnitPrice = 3000, Subtotal = 3000 });
        var order = await db.Orders.SingleAsync();
        order.Type = OrderType.Reservation;
        order.AddStatusTime(OrderStatus.Taken, new Clock().UtcNow.AddMinutes(-10));
        await db.SaveChangesAsync();
        var version = order.ManagementVersion;
        db.ChangeTracker.Clear();

        var print = new Mock<IPrintQueueService>();
        var notifications = new Mock<IOrderNotificationService>();
        async Task<OrderDto> MarkReady(long expected, int branchId = 2)
        {
            await using var context = Db();
            var actor = new Actor(branchId, "Kitchen");
            var branch = new TestBranchContext(branchId);
            var clock = new Clock();
            var mutation = new Snapshot(expected);
            var handler = new ChangeOrderStatusHandler(new OrderRepository(context, clock), context, Mapper(), actor,
                new OrderBusinessRulesService(clock), notifications.Object, Mock.Of<IDeliveryRouteWorkflowService>(),
                print.Object, Mock.Of<ILoyaltyCycleService>(), NullLogger<ChangeOrderStatusHandler>.Instance,
                inventory: new InventoryService(context, actor, TestTenantContext.Default, clock, branch),
                mutationContext: mutation);
            var pipeline = new OrderMutationBehavior<ChangeOrderStatusCommand, OrderDto>(context, actor, branch,
                notifications.Object, NullLogger<OrderMutationBehavior<ChangeOrderStatusCommand, OrderDto>>.Instance, mutation, clock);
            var command = new ChangeOrderStatusCommand { Id = 10, KitchenReady = true, StatusChange = new() { Status = OrderStatus.Ready } };
            return await pipeline.Handle(command, ct => handler.Handle(command, ct), default);
        }

        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => MarkReady(version, 1));
        await Assert.ThrowsAsync<BusinessException>(() => MarkReady(version));
        var failed = await db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(OrderStatus.Taken, failed.Status);
        Assert.Equal(OrderType.Reservation, failed.Type);
        Assert.Equal(version, failed.ManagementVersion);
        Assert.Single(failed.GetStatusTimes());
        Assert.Empty(print.Invocations);
        Assert.Empty(notifications.Invocations);

        await db.InventoryBalances.ExecuteUpdateAsync(s => s.SetProperty(b => b.QuantityOnHand, 2m));
        var result = await MarkReady(version);
        await Assert.ThrowsAsync<OrderConcurrencyException>(() => MarkReady(version));
        await Assert.ThrowsAsync<OrderConcurrencyException>(() => MarkReady(result.ManagementVersion));
        var saved = await db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(OrderStatus.Ready, saved.Status);
        Assert.Equal(OrderType.Onsite, saved.Type);
        Assert.Equal(saved.ManagementVersion, result.ManagementVersion);
        Assert.Equal(new[] { "inpreparation", "ready", "taken" }, saved.GetStatusTimes().Keys.Order().ToArray());
        Assert.Equal(1m, (await db.InventoryBalances.SingleAsync()).QuantityOnHand);
        Assert.Equal(1, await db.InventoryMovements.CountAsync(m => m.Type == InventoryMovementType.StrictConsumption));
        Assert.Equal(1, await db.EntityAuditLogs.CountAsync(l => l.EntityType == "order_management" && l.EntityId == 10));
        print.Verify(p => p.EnqueueAsync(2, PrintJobKind.Kitchen, It.Is<IReadOnlyList<int>>(ids => ids.Single() == 10),
            It.IsAny<CancellationToken>()), Times.Once);
        notifications.Verify(n => n.NotifyOrderManagementChanged(10, 2, 1, result.ManagementVersion), Times.Once);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Existing_orders_from_the_shared_line_are_readable_only_while_assistance_is_active()
    {
        await using var db = Db();
        db.Branches.Add(new Branch { Id = 3, Name = "Tercera", Address = "C", Phone1 = "3000000002" });
        db.WhatsAppBranchSettings.AddRange(
            new WhatsAppBranchSetting { Id = 41, BranchId = 2, PhoneNumberId = "shared", IsActive = true, IsVerified = true, CoexistenceEnabled = true },
            new WhatsAppBranchSetting { Id = 42, BranchId = 2, PhoneNumberId = "private", IsActive = true, IsVerified = true });
        db.WhatsAppConversations.AddRange(
            new WhatsAppConversation { Id = 61, BranchId = 2, BranchLineId = 41, PhoneNumber = "3000000011" },
            new WhatsAppConversation { Id = 62, BranchId = 2, BranchLineId = 42, PhoneNumber = "3000000012" });
        db.Customers.AddRange(new Customer { Id = 81, BranchId = 2, Name = "Cliente de la sucursal asistida" },
            new Customer { Id = 82, BranchId = 2, Name = "Otro cliente" });
        db.Orders.AddRange(ExistingOrder(11, 61), ExistingOrder(12, 62), ExistingOrder(13, null), ExistingOrder(14, null),
            ExistingOrder(15, 61, customerId: 82), ExistingOrder(16, null, branchId: 1));
        var agreement = new WhatsAppBranchAssistance { SourceBranchId = 2, ReceivingBranchId = 1, BranchLineId = 41, RequestedById = 70 };
        db.WhatsAppBranchAssistances.Add(agreement);
        db.WhatsAppCommerceSessions.Add(new WhatsAppCommerceSession
        {
            ConversationId = 61, BranchId = 2, OrderId = 14, Status = "completed",
            FlowTokenHash = "assisted-order", IdempotencyKey = "assisted-order", ExpiresAt = new Clock().UtcNow,
        });
        await db.SaveChangesAsync();

        var user = new Actor();
        var branch = new TestBranchContext();
        var orderRepository = new OrderRepository(db, new Clock());
        var getOrder = new GetOrderByIdHandler(orderRepository, Mapper(), user, branch, db);
        var getDetails = new GetOrderWithDetailsHandler(orderRepository, Mapper(), user, branch, db);
        var management = new OrderManagementService(db, user, branch, new Clock());
        var search = new SearchOrdersHandler(orderRepository, Mapper(), user, db, branch);
        var history = new SearchOrdersQuery
        {
            CustomerId = 81, IncludeAssistedOrders = true, PageSize = 2, SortBy = "id", SortOrder = "asc"
        };

        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => getDetails.Handle(new() { Id = 11 }, default));
        Assert.Equal(16, Assert.Single((await search.Handle(history, default)).Items).Id);

        agreement.Status = "active";
        await db.SaveChangesAsync();
        Assert.Equal(2, (await getOrder.Handle(new() { Id = 11 }, default))!.BranchId);
        Assert.Equal(11, (await getDetails.Handle(new() { Id = 11 }, default))!.Id);
        Assert.Equal(14, (await getDetails.Handle(new() { Id = 14 }, default))!.Id);
        var firstPage = await search.Handle(history, default);
        Assert.Equal(3, firstPage.TotalCount);
        Assert.Equal(new[] { 11, 14 }, firstPage.Items.Select(order => order.Id));
        history.Page = 2;
        Assert.Equal(16, Assert.Single((await search.Handle(history, default)).Items).Id);
        history.Page = 1;
        Assert.Equal(2, (await management.GetOptions(11, default)).BranchId);
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => getDetails.Handle(new() { Id = 12 }, default));
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => getDetails.Handle(new() { Id = 13 }, default));
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => management.RequireOrder(11, default));
        var thirdBranch = new GetOrderWithDetailsHandler(orderRepository, Mapper(), new Actor(3), new TestBranchContext(3), db);
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => thirdBranch.Handle(new() { Id = 11 }, default));
        var kitchen = new GetOrderWithDetailsHandler(orderRepository, Mapper(), new Actor(Role: "Kitchen"), branch, db);
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => kitchen.Handle(new() { Id = 11 }, default));
        var kitchenSearch = new SearchOrdersHandler(orderRepository, Mapper(), new Actor(Role: "Kitchen"), db, branch);
        Assert.Equal(16, Assert.Single((await kitchenSearch.Handle(history, default)).Items).Id);

        agreement.Status = "ended";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => getDetails.Handle(new() { Id = 11 }, default));
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => management.GetOptions(11, default));
        Assert.Equal(2, (await getOrder.Handle(new() { Id = 10 }, default))!.BranchId);
        Assert.Equal(16, Assert.Single((await search.Handle(history, default)).Items).Id);

        static Order ExistingOrder(int id, int? conversationId, int customerId = 81, int branchId = 2) => new()
        {
            Id = id, BranchId = branchId, OriginBranchId = branchId, WhatsAppConversationId = conversationId, CustomerId = customerId,
            TakenById = 70, Type = OrderType.Onsite, Status = OrderStatus.Delivered, StatusTimes = "{}"
        };
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Marking_an_assisted_origin_in_an_owned_chat_exposes_only_that_customers_history()
    {
        await using var db = Db();
        db.Branches.Add(new Branch { Id = 3, Name = "Tercera", Address = "C", Phone1 = "3000000002" });
        db.Customers.AddRange(new Customer { Id = 81, BranchId = 2, Name = "Cliente del chat" },
            new Customer { Id = 82, BranchId = 2, Name = "Otro cliente" });
        db.WhatsAppBranchSettings.AddRange(
            new WhatsAppBranchSetting { Id = 41, BranchId = 1, PhoneNumberId = "recipient", IsActive = true, IsVerified = true },
            new WhatsAppBranchSetting { Id = 42, BranchId = 2, PhoneNumberId = "source", IsActive = true, IsVerified = true });
        var chat = new WhatsAppConversation { Id = 61, TenantId = 1, BranchId = 1, BranchLineId = 41,
            CustomerId = 81, PhoneNumber = "3000000011", AttentionMode = WhatsAppAttentionMode.Human, AssignedUserId = 70 };
        db.WhatsAppConversations.Add(chat);
        var agreement = new WhatsAppBranchAssistance { SourceBranchId = 2, ReceivingBranchId = 1, BranchLineId = 42,
            RequestedById = 70, Status = "active", ReceiverDispatches = true };
        db.WhatsAppBranchAssistances.Add(agreement);
        var clock = new Clock();
        var draft = WhatsAppCommercialDraft.New(chat, clock.UtcNow);
        WhatsAppCommercialDraft.Write(draft, new() { BranchId = 1, CustomerId = 81 });
        db.WhatsAppCommerceSessions.Add(draft);
        db.Orders.AddRange(PreviousOrder(11, 81, 2), PreviousOrder(12, 82, 2), PreviousOrder(13, 81, 3));
        await db.SaveChangesAsync();

        var user = new Actor();
        var branch = new TestBranchContext();
        var repository = new OrderRepository(db, clock);
        var search = new SearchOrdersHandler(repository, Mapper(), user, db, branch);
        var details = new GetOrderWithDetailsHandler(repository, Mapper(), user, branch, db);
        var management = new OrderManagementService(db, user, branch, clock);
        var history = new SearchOrdersQuery { CustomerId = 81, IncludeAssistedOrders = true };
        Assert.Empty((await search.Handle(history, default)).Items);

        WhatsAppCommercialDraft.Write(draft, new() { BranchId = 1, CustomerId = 81, WhatsAppAssistanceSourceBranchId = 2 });
        await db.SaveChangesAsync();
        Assert.Equal(11, Assert.Single((await search.Handle(history, default)).Items).Id);
        Assert.Equal(11, (await details.Handle(new() { Id = 11 }, default))!.Id);
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => details.Handle(new() { Id = 12 }, default));
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => details.Handle(new() { Id = 13 }, default));
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => management.GetOptions(11, default));

        chat.AssignedUserId = null;
        chat.AttentionMode = WhatsAppAttentionMode.WaitingForHuman;
        await db.SaveChangesAsync();
        Assert.Empty((await search.Handle(history, default)).Items);
        chat.AssignedUserId = 70;
        chat.AttentionMode = WhatsAppAttentionMode.Human;
        agreement.Status = "ended";
        await db.SaveChangesAsync();
        Assert.Empty((await search.Handle(history, default)).Items);
        await Assert.ThrowsAsync<BranchScopeMismatchException>(() => details.Handle(new() { Id = 11 }, default));

        static Order PreviousOrder(int id, int customerId, int branchId) => new()
        {
            Id = id, BranchId = branchId, OriginBranchId = branchId, CustomerId = customerId,
            TakenById = 70, Type = OrderType.Onsite, Status = OrderStatus.Delivered, StatusTimes = "{}"
        };
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Editing_detached_reservation_order_after_a_cash_receipt_parent_is_tracked_succeeds()
    {
        await using var db = Db();
        var repository = new OrderRepository(db, new Clock());
        var detached = await repository.GetByIdWithDetailsAsync(10);
        Assert.NotNull(detached);
        var tracked = await db.ReloadOrderForManagementAsync(10);
        Assert.NotNull(tracked);
        Assert.NotSame(tracked, detached);

        detached!.Notes = "Ajuste tras limpiar abonos";
        await repository.UpdateAsync(detached);

        var saved = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 10);
        Assert.Equal("Ajuste tras limpiar abonos", saved.Notes);
    }

    private sealed class OrderLockCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT id FROM \"order\"", StringComparison.Ordinal)
                && command.CommandText.EndsWith("FOR UPDATE", StringComparison.Ordinal))
                Count++;
            return ValueTask.FromResult(result);
        }
    }

    private async Task SeedSettlementAsync()
    {
        await using var seed = Db();
        foreach (var id in new[] { 11, 12 })
            seed.Orders.Add(new Order { Id = id, BranchId = 2, TakenById = 70,
                Type = OrderType.Onsite, Status = OrderStatus.Taken, StatusTimes = "{}" });
        seed.Banks.Add(new Bank { Id = 80, BranchId = 2, Name = "Test bank", Active = true });
        seed.Apps.Add(new App { Id = 80, BankId = 80, Name = "Rappi", Active = true });
        seed.AppPayments.AddRange(
            new AppPayment { Id = 91, OrderId = 10, AppId = 80, Amount = 100 },
            new AppPayment { Id = 92, OrderId = 11, AppId = 80, Amount = 200 },
            new AppPayment { Id = 93, OrderId = 12, AppId = 80, Amount = 400 });
        await seed.SaveChangesAsync();
    }

    private static Task<bool> SettleAsync(ApplicationDbContext db, List<int> paymentIds,
        CancellationToken ct, Func<CancellationToken, Task>? afterLock = null)
    {
        var actor = new Actor(BranchId: 2);
        var branch = new TestBranchContext(2);
        var pipeline = new OrderMutationBehavior<SettleMultipleAppPaymentsCommand, bool>(db, actor, branch,
            Mock.Of<IOrderNotificationService>(), NullLogger<OrderMutationBehavior<SettleMultipleAppPaymentsCommand, bool>>.Instance);
        var handler = new SettleMultipleAppPaymentsHandler(db, actor, branch, new Clock());
        var request = new SettleMultipleAppPaymentsCommand { PaymentIds = paymentIds };
        return pipeline.Handle(request, async token =>
        {
            if (afterLock is not null) await afterLock(token);
            return await handler.Handle(request, token);
        }, ct);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Consolidated_settlement_locks_all_order_parents_in_one_command()
    {
        await SeedSettlementAsync();
        var counter = new OrderLockCounter();
        var countedOptions = new DbContextOptionsBuilder<ApplicationDbContext>(options)
            .AddInterceptors(counter).Options;
        await using var db = new ApplicationDbContext(countedOptions, currentTenant: TestTenantContext.Default,
            tenantExecutionContext: TestTenantContext.Default);

        Assert.True(await SettleAsync(db, [92, 91, 92], default, async ct =>
        {
            // Before the handler writes anything, only the unrelated order may be locked by a second session.
            await using var probe = Db();
            var available = await probe.Database.SqlQueryRaw<int>("""
                SELECT id FROM "order" WHERE tenant_id = 1 AND id IN (10, 11, 12)
                ORDER BY id FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);
            Assert.Equal(new[] { 12 }, available);
        }));
        Assert.Equal(1, counter.Count);
        await AssertSingleSettlementAsync();
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Overlapping_settlements_wait_and_reject_the_entire_second_batch()
    {
        await SeedSettlementAsync();
        await using var firstDb = Db();
        await using var secondDb = Db();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await secondDb.Database.OpenConnectionAsync(timeout.Token);
        var secondPid = ((NpgsqlConnection)secondDb.Database.GetDbConnection()).ProcessID;
        Task<bool>? second = null;

        Assert.True(await SettleAsync(firstDb, [92, 91], timeout.Token, async ct =>
        {
            second = SettleAsync(secondDb, [92, 93], ct);
            // Wait for PostgreSQL to confirm actual contention on order 11 before allowing the first write.
            while (!await firstDb.Database.SqlQuery<bool>(
                $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({secondPid})) AS \"Value\"").SingleAsync(ct))
            {
                Assert.False(second.IsCompleted, "The overlapping settlement did not wait for the shared order.");
                await Task.Delay(20, ct);
            }
        }));

        var error = await Assert.ThrowsAsync<BusinessException>(() => second!);
        Assert.Contains("ya fueron liquidados", error.Message);
        await AssertSingleSettlementAsync();
    }

    private async Task AssertSingleSettlementAsync()
    {
        await using var check = Db();
        var payments = await check.AppPayments.AsNoTracking().OrderBy(p => p.Id).ToListAsync();
        Assert.Equal(new[] { 91, 92 }, payments.Where(p => p.IsSetted).Select(p => p.Id));
        var pending = Assert.Single(payments, p => !p.IsSetted);
        Assert.Equal(93, pending.Id);
        Assert.Null(pending.ActualSettledAmount);
        Assert.Null(pending.SettlementVariance);
        var receipt = Assert.Single(await check.BankPayments.AsNoTracking().ToListAsync());
        Assert.Equal(300m, receipt.Amount);
        Assert.Equal("[91,92]", receipt.AppSettlementSourcePaymentIds);
        Assert.Equal(new[] { 10, 11 }, await check.EntityAuditLogs.Where(x => x.EntityType == "order_management")
            .OrderBy(x => x.EntityId).Select(x => x.EntityId).ToListAsync());
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Concurrent_source_edits_have_one_winner_and_one_conflict()
    {
        await using var firstDb = Db();
        await using var secondDb = Db();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Pipeline<UpdateOrderCommand>(firstDb).Handle(new() { Id = 10 }, async ct =>
        {
            locked.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var order = await firstDb.Orders.SingleAsync(o => o.Id == 10, ct);
            order.Notes = "First editor";
            await firstDb.SaveChangesAsync(ct);
            return new OrderDto { Id = 10 };
        }, default);
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var secondInvoked = false;
        var second = Pipeline<UpdateOrderCommand>(secondDb).Handle(new() { Id = 10 }, _ =>
        {
            secondInvoked = true;
            return Task.FromResult(new OrderDto { Id = 10 });
        }, default);
        release.SetResult();
        await first;
        await Assert.ThrowsAsync<OrderConcurrencyException>(() => second);
        Assert.False(secondInvoked);
        await using var check = Db();
        var persisted = await check.Orders.SingleAsync(o => o.Id == 10);
        Assert.Equal("First editor", persisted.Notes);
        Assert.Equal(1, persisted.OriginBranchId);
        Assert.Equal(2, persisted.BranchId);
        Assert.True(persisted.ManagementVersion > 1);
        Assert.Single(await check.EntityAuditLogs.Where(a => a.EntityType == "order_management").ToListAsync());
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Update_and_cancel_with_inventory_join_the_parent_transaction()
    {
        long version;
        await using (var db = Db())
        {
            var rules = new Mock<IOrderBusinessRulesService>();
            rules.Setup(r => r.CanUpdateOrder(It.IsAny<Order>(), "Cashier")).Returns(true);
            var handler = new UpdateOrderHandler(new OrderRepository(db, new Clock()), db, Mock.Of<IAddressRepository>(),
                new BankPaymentRepository(db), new ReservationDepositRepository(db), Mapper(), new Actor(), rules.Object,
                Mock.Of<IOrderNotificationService>(), new Clock(), Mock.Of<IInventoryService>());
            var request = new UpdateOrderCommand { Id = 10, Order = new UpdateOrderDto { Notes = "Remote edit" } };
            var response = await Pipeline<UpdateOrderCommand>(db).Handle(request, ct => handler.Handle(request, ct), default);
            version = response.ManagementVersion;
            Assert.True(version > 1);
            Assert.Null(db.Database.CurrentTransaction);
        }
        await using (var db = Db())
        {
            var handler = new CancelOrderHandler(new OrderRepository(db, new Clock()), new BankPaymentRepository(db),
                new AppPaymentRepository(db), new ReservationDepositRepository(db), Mapper(), new Actor(),
                Mock.Of<ILoyaltyCycleService>(), Mock.Of<IDeliveryRouteWorkflowService>(), new Clock(),
                Mock.Of<IOrderNotificationService>(), db, Mock.Of<IInventoryService>());
            var request = new CancelOrderCommand { Id = 10, Cancellation = new CancelOrderDto { Reason = "Customer request" } };
            var response = await Pipeline<CancelOrderCommand>(db, version).Handle(request, ct => handler.Handle(request, ct), default);
            Assert.Equal(OrderStatus.Cancelled, response.Status);
            Assert.True(response.ManagementVersion > version);
            Assert.Null(db.Database.CurrentTransaction);
        }
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Removing_order_line_succeeds_when_detail_delete_trigger_increments_parent_version()
    {
        await using var db = Db();
        var category = new ProductCategory { BranchId = 2, Name = "Menú" };
        db.ProductCategories.Add(category);
        await db.SaveChangesAsync();
        var rice = new Product { CategoryId = category.Id, Name = "Arroz", Price = 44_000 };
        var drink = new Product { CategoryId = category.Id, Name = "Bebida", Price = 6_000 };
        db.Products.AddRange(rice, drink);
        await db.SaveChangesAsync();
        db.Orders.Add(new Order
        {
            Id = 11, BranchId = 2, OriginBranchId = 1, TakenById = 70,
            Type = OrderType.Onsite, Status = OrderStatus.Taken, StatusTimes = "{}",
            Subtotal = 50_000, Total = 50_000,
            OrderDetails =
            [
                new() { ProductId = rice.Id, Quantity = 1, UnitPrice = 44_000, Subtotal = 44_000 },
                new() { ProductId = drink.Id, Quantity = 1, UnitPrice = 6_000, Subtotal = 6_000 }
            ]
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Mimics the production order_detail DELETE -> order totals/version trigger.
        await InstallDetailDeleteTriggerAsync(db);

        var repository = new OrderRepository(db, new Clock());
        var current = (await repository.GetByIdWithDetailsAsync(11))!;
        await using var otherDb = Db();
        var stale = (await new OrderRepository(otherDb, new Clock()).GetByIdWithDetailsAsync(11))!;
        current.OrderDetails.Remove(current.OrderDetails.Single(d => d.ProductId == drink.Id));
        current.Subtotal = 44_000;
        current.Total = 44_000;

        await repository.UpdateAsync(current);

        var saved = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 11));
        Assert.Equal(44_000, saved.Total);
        Assert.True(saved.ManagementVersion > stale.ManagementVersion);
        Assert.Equal(rice.Id, (await db.OrderDetails.AsNoTracking()
            .SingleAsync(d => d.OrderId == 11)).ProductId);

        stale.Notes = "edición atrasada";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            new OrderRepository(otherDb, new Clock()).UpdateAsync(stale));
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public Task Adding_order_lines_preserves_existing_and_new_lines_and_inventory()
        => VerifyLineEditAsync(keepRice: true, keepDrink: true, addDrink: true);

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public Task Updating_adding_and_removing_lines_preserves_totals_and_inventory()
        => VerifyLineEditAsync(keepRice: true, keepDrink: false, addDrink: true, riceQuantity: 2);

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public Task Replacing_all_lines_keeps_new_lines_instead_of_emptying_the_order()
        => VerifyLineEditAsync(keepRice: false, keepDrink: false, addDrink: true);

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public Task Removing_a_line_through_the_handler_preserves_version_and_releases_inventory()
        => VerifyLineEditAsync(keepRice: true, keepDrink: false, addDrink: false);

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public Task Failed_inventory_reservation_rolls_back_added_removed_lines_and_totals()
        => VerifyLineEditAsync(keepRice: true, keepDrink: false, addDrink: true, insufficientStock: true);

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public Task Removing_every_line_without_a_replacement_is_rejected_without_changes()
        => VerifyLineEditAsync(keepRice: false, keepDrink: false, addDrink: false);

    private async Task VerifyLineEditAsync(bool keepRice, bool keepDrink, bool addDrink,
        int riceQuantity = 1, bool insufficientStock = false)
    {
        await using var db = Db();
        var category = new ProductCategory { BranchId = 2, Name = "Menú" };
        var expenseCategory = new ExpenseCategory { Name = "Bebidas" };
        db.AddRange(category, expenseCategory);
        await db.SaveChangesAsync();
        var rice = new Product { CategoryId = category.Id, Name = "Arroz", Price = 44_000 };
        var oldDrink = new Product { CategoryId = category.Id, Name = "Bebida anterior", Price = 6_000,
            InventoryEnabled = true, InventoryControlMode = InventoryControlMode.Strict };
        var newDrink = new Product { CategoryId = category.Id, Name = "Bebida nueva", Price = 7_000,
            InventoryEnabled = true, InventoryControlMode = InventoryControlMode.Strict };
        var oldExpense = new Expense { CategoryId = expenseCategory.Id, Name = "Botella anterior", TracksInventory = true, InventoryActive = true };
        var newExpense = new Expense { CategoryId = expenseCategory.Id, Name = "Botella nueva", TracksInventory = true, InventoryActive = true };
        db.AddRange(rice, oldDrink, newDrink, oldExpense, newExpense);
        await db.SaveChangesAsync();
        db.AddRange(
            new ProductExpenseRequirement { ProductId = oldDrink.Id, ExpenseId = oldExpense.Id, BaseQuantity = 1 },
            new ProductExpenseRequirement { ProductId = newDrink.Id, ExpenseId = newExpense.Id, BaseQuantity = 1 },
            new InventoryBalance { BranchId = 2, ExpenseId = oldExpense.Id, QuantityOnHand = 10 },
            new InventoryBalance { BranchId = 2, ExpenseId = newExpense.Id, QuantityOnHand = insufficientStock ? 1 : 10 });
        var order = await db.Orders.SingleAsync(o => o.Id == 10);
        order.DeliveryFee = 3_000;
        order.OrderDetails =
        [
            new() { ProductId = rice.Id, Quantity = 1, UnitPrice = rice.Price, Subtotal = rice.Price },
            new() { ProductId = oldDrink.Id, Quantity = 1, UnitPrice = oldDrink.Price, Subtotal = oldDrink.Price }
        ];
        OrderTotalsHelper.RecalculateFromOrderDetails(order);
        await db.SaveChangesAsync();
        var inventory = new InventoryService(db, new Actor(), TestTenantContext.Default, new Clock(), new TestBranchContext(1));
        await inventory.SnapshotAndReserveAsync(order, false, "seed:reservation", default);
        db.ChangeTracker.Clear();
        await InstallDetailDeleteTriggerAsync(db);

        var repository = new OrderRepository(db, new Clock());
        var before = (await repository.GetByIdWithDetailsAsync(10))!;
        var originalLines = before.OrderDetails.OrderBy(d => d.Id).ToArray();
        var incoming = new List<UpdateOrderDetailDto>();
        if (keepRice)
            incoming.Add(new() { Id = originalLines.Single(d => d.ProductId == rice.Id).Id,
                ProductId = rice.Id, Quantity = riceQuantity, UnitPrice = rice.Price });
        if (keepDrink)
            incoming.Add(new() { Id = originalLines.Single(d => d.ProductId == oldDrink.Id).Id,
                ProductId = oldDrink.Id, Quantity = 1, UnitPrice = oldDrink.Price });
        if (addDrink)
            incoming.Add(new() { ProductId = newDrink.Id, Quantity = 2, UnitPrice = newDrink.Price });

        var mapper = new MapperConfiguration(cfg => cfg.AddMaps(typeof(UpdateOrderCommand).Assembly), NullLoggerFactory.Instance).CreateMapper();
        var handler = new UpdateOrderHandler(repository, db, Mock.Of<IAddressRepository>(),
            new BankPaymentRepository(db), new ReservationDepositRepository(db), mapper, new Actor(),
            new OrderBusinessRulesService(new Clock()), Mock.Of<IOrderNotificationService>(), new Clock(), inventory);
        var request = new UpdateOrderCommand { Id = 10, Order = new UpdateOrderDto { OrderDetails = incoming } };
        var shouldReject = insufficientStock || incoming.Count == 0;
        OrderDto? response = null;
        if (shouldReject)
        {
            var error = await Assert.ThrowsAsync<BusinessException>(() => Pipeline<UpdateOrderCommand>(db, before.ManagementVersion)
                .Handle(request, ct => handler.Handle(request, ct), default));
            Assert.Contains(insufficientStock ? "inventario suficiente" : "al menos un producto", error.Message);
        }
        else
        {
            response = await Pipeline<UpdateOrderCommand>(db, before.ManagementVersion)
                .Handle(request, ct => handler.Handle(request, ct), default);
        }
        Assert.Null(db.Database.CurrentTransaction);

        // A fresh context ensures tracking cannot hide rows deleted by ExecuteDeleteAsync.
        await using var check = Db();
        var saved = (await new OrderRepository(check, new Clock()).GetByIdWithDetailsAsync(10))!;
        var expectedLines = shouldReject
            ? originalLines.Select(d => (d.ProductId, d.Quantity, d.UnitPrice)).OrderBy(d => d.ProductId).ToArray()
            : incoming.Select(d => (d.ProductId, d.Quantity, d.UnitPrice)).OrderBy(d => d.ProductId).ToArray();
        Assert.Equal(expectedLines, saved.OrderDetails.Select(d => (d.ProductId, d.Quantity, d.UnitPrice)).OrderBy(d => d.ProductId).ToArray());
        Assert.All(saved.OrderDetails, d => Assert.True(d.Id > 0));
        Assert.Equal(expectedLines.Sum(d => d.Quantity * d.UnitPrice), saved.Subtotal);
        Assert.Equal(saved.Subtotal + 3_000, saved.Total);
        Assert.Equal(0, saved.DiscountTotal);
        Assert.Equal(1, saved.TenantId);
        Assert.Equal(2, saved.BranchId);
        Assert.Equal(1, saved.OriginBranchId);
        foreach (var original in originalLines)
        {
            var retained = shouldReject || incoming.Any(d => d.Id == original.Id);
            Assert.Equal(retained, saved.OrderDetails.Any(d => d.Id == original.Id));
        }
        if (addDrink && !shouldReject)
            Assert.DoesNotContain(saved.OrderDetails.Single(d => d.ProductId == newDrink.Id).Id, originalLines.Select(d => d.Id));

        var allocations = await check.OrderInventoryAllocations.Where(a => a.OrderId == 10).ToArrayAsync();
        var expectedAllocations = expectedLines.Where(d => d.ProductId != rice.Id).OrderBy(d => d.ProductId).ToArray();
        Assert.Equal(expectedAllocations.Select(d => (d.ProductId, (decimal)d.Quantity)),
            allocations.OrderBy(a => a.ProductId).Select(a => (a.ProductId, a.ReservedQuantity)));
        var balances = await check.InventoryBalances.Where(b => b.BranchId == 2).ToDictionaryAsync(b => b.ExpenseId);
        Assert.Equal(expectedAllocations.Where(d => d.ProductId == oldDrink.Id).Sum(d => d.Quantity), balances[oldExpense.Id].QuantityReserved);
        Assert.Equal(expectedAllocations.Where(d => d.ProductId == newDrink.Id).Sum(d => d.Quantity), balances[newExpense.Id].QuantityReserved);
        Assert.Equal(10, balances[oldExpense.Id].QuantityOnHand);
        Assert.Equal(insufficientStock ? 1 : 10, balances[newExpense.Id].QuantityOnHand);

        if (shouldReject)
        {
            Assert.Equal(before.ManagementVersion, saved.ManagementVersion);
            Assert.Empty(await check.EntityAuditLogs.Where(a => a.EntityType == "order_management").ToArrayAsync());
            return;
        }
        Assert.Equal(saved.Total, response!.Total);
        Assert.Equal(saved.ManagementVersion, response.ManagementVersion);
        Assert.True(saved.ManagementVersion > before.ManagementVersion);
        Assert.Single(await check.EntityAuditLogs.Where(a => a.EntityType == "order_management").ToArrayAsync());
        await using var staleDb = Db();
        var staleHandlerInvoked = false;
        await Assert.ThrowsAsync<OrderConcurrencyException>(() => Pipeline<UpdateOrderCommand>(staleDb, before.ManagementVersion)
            .Handle(request, _ => { staleHandlerInvoked = true; return Task.FromResult(new OrderDto()); }, default));
        Assert.False(staleHandlerInvoked);
    }

    private static Task InstallDetailDeleteTriggerAsync(ApplicationDbContext db) => db.Database.ExecuteSqlRawAsync("""
        CREATE FUNCTION test_order_line_deleted_update_parent() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            UPDATE public."order" SET
                subtotal = (SELECT COALESCE(SUM(subtotal), 0) FROM public.order_detail WHERE order_id = OLD.order_id),
                total = (SELECT COALESCE(SUM(subtotal), 0) FROM public.order_detail WHERE order_id = OLD.order_id)
                  + COALESCE(delivery_fee, 0)
            WHERE id = OLD.order_id;
            RETURN OLD;
        END $body$;
        CREATE TRIGGER test_order_line_deleted_update_parent
            AFTER DELETE ON public.order_detail FOR EACH ROW
            EXECUTE FUNCTION test_order_line_deleted_update_parent();
        """);


    private sealed record SuperadminActor : ICurrentUser
    {
        public int Id => 70;
        public int TenantId => 1;
        public int BranchId => 1;
        public string Role => "Superadmin";
        public bool IsAuthenticated => true;
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Ready_order_transfer_changes_only_dispatch_branch_and_preserves_consumed_inventory()
    {
        await using var db = Db();
        var catalog = new ProductCategory { BranchId = 2, Name = "Menú" };
        var expenseCategory = new ExpenseCategory { Name = "Insumos" };
        var bank = new Bank { BranchId = 2, Name = "Banco origen" };
        db.AddRange(catalog, expenseCategory, bank);
        await db.SaveChangesAsync();

        var product = new Product { CategoryId = catalog.Id, Name = "Arroz", Price = 30_000,
            InventoryEnabled = true, InventoryControlMode = InventoryControlMode.Strict };
        var expense = new Expense { CategoryId = expenseCategory.Id, Name = "Arroz crudo",
            TracksInventory = true, InventoryActive = true };
        db.AddRange(product, expense);
        await db.SaveChangesAsync();
        db.Add(new ProductExpenseRequirement { ProductId = product.Id, ExpenseId = expense.Id, BaseQuantity = 1 });
        db.Add(new InventoryBalance { BranchId = 2, ExpenseId = expense.Id, QuantityOnHand = 10 });

        var order = await db.Orders.SingleAsync(o => o.Id == 10);
        order.OrderDetails = [new OrderDetail { ProductId = product.Id, Quantity = 1,
            UnitPrice = 30_000, Subtotal = 30_000 }];
        order.Subtotal = 30_000;
        order.Total = 30_000;
        db.BankPayments.Add(new BankPayment { OrderId = order.Id, BankId = bank.Id,
            Amount = 30_000, IsVerified = true });
        await db.SaveChangesAsync();
        var inventory = new InventoryService(db, new Actor(), TestTenantContext.Default,
            new Clock(), new TestBranchContext(1));
        await inventory.SnapshotAndReserveAsync(order, false, "transfer:test:reserve", default);
        await inventory.ConsumeOrderAsync(order, "transfer:test:consume", default);
        order.Status = OrderStatus.Ready;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var version = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 10)).ManagementVersion;
        var allocationsBefore = await db.OrderInventoryAllocations.AsNoTracking()
            .Where(a => a.OrderId == 10).Select(a => new { a.Id, a.ProductId,
                a.ReservedQuantity, a.ConsumedQuantity }).ToArrayAsync();
        var movementsBefore = await db.InventoryMovements.AsNoTracking()
            .Where(m => m.OrderId == 10).Select(m => new { m.Id, m.BranchId,
                m.ExpenseId, m.OnHandDelta, m.ReservedDelta }).ToArrayAsync();
        var balanceBefore = await db.InventoryBalances.AsNoTracking()
            .Where(b => b.BranchId == 2 && b.ExpenseId == expense.Id)
            .Select(b => new { b.QuantityOnHand, b.QuantityReserved }).SingleAsync();

        var actor = new SuperadminActor();
        var branch = new TestBranchContext(1);
        var mutation = new Snapshot(version);
        var notifications = new Mock<IOrderNotificationService>();
        notifications.Setup(n => n.NotifyOrderTransferred(10, 2, 1, false)).Returns(Task.CompletedTask);
        notifications.Setup(n => n.NotifyOrderManagementChanged(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>()))
            .Returns(Task.CompletedTask);

        var handler = new TransferOrderBranchHandler(db, new OrderRepository(db, new Clock()),
            actor, branch, mutation, notifications.Object, Mapper(), new Clock(), Mock.Of<IDeliveryRouteWorkflowService>());
        var pipeline = new OrderMutationBehavior<TransferOrderBranchCommand, OrderDto>(
            db, actor, branch, notifications.Object,
            NullLogger<OrderMutationBehavior<TransferOrderBranchCommand, OrderDto>>.Instance,
            mutation, new Clock());
        var transfer = new TransferOrderBranchCommand { Id = 10, TargetBranchId = 1 };
        var result = await pipeline.Handle(transfer, ct => handler.Handle(transfer, ct), default);
        Assert.Equal(1, result.BranchId);
        Assert.Null(db.Database.CurrentTransaction);

        await using var check = Db();
        var saved = await check.Orders.AsNoTracking().SingleAsync(o => o.Id == 10);
        var payment = await check.BankPayments.Include(p => p.Bank)
            .AsNoTracking().SingleAsync(p => p.OrderId == 10);
        var line = await check.OrderDetails.AsNoTracking().SingleAsync(d => d.OrderId == 10);
        Assert.Equal(1, saved.BranchId);
        Assert.Equal(1, saved.OriginBranchId);
        Assert.Equal(OrderStatus.Ready, saved.Status);
        Assert.Equal(30_000, saved.Total);
        Assert.True(saved.ManagementVersion > version);
        Assert.Equal(bank.Id, payment.BankId);
        Assert.Equal(2, payment.Bank.BranchId);
        Assert.True(payment.IsVerified);
        Assert.Equal(product.Id, line.ProductId);
        Assert.Equal(allocationsBefore, await check.OrderInventoryAllocations.AsNoTracking()
            .Where(a => a.OrderId == 10).Select(a => new { a.Id, a.ProductId,
                a.ReservedQuantity, a.ConsumedQuantity }).ToArrayAsync());
        Assert.Equal(movementsBefore, await check.InventoryMovements.AsNoTracking()
            .Where(m => m.OrderId == 10).Select(m => new { m.Id, m.BranchId,
                m.ExpenseId, m.OnHandDelta, m.ReservedDelta }).ToArrayAsync());
        Assert.Equal(balanceBefore, await check.InventoryBalances.AsNoTracking()
            .Where(b => b.BranchId == 2 && b.ExpenseId == expense.Id)
            .Select(b => new { b.QuantityOnHand, b.QuantityReserved }).SingleAsync());
        Assert.Single(await check.EntityAuditLogs.Where(a => a.EntityType == "order_management").ToArrayAsync());
    }


    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Pending_transfer_can_reassign_one_bank_payment_without_recreating_money()
    {
        await using var db = Db();
        var sourceBank = new Bank { BranchId = 2, Name = "Origen banco" };
        var destinationBank = new Bank { BranchId = 1, Name = "Destino banco" };
        db.Banks.AddRange(sourceBank, destinationBank);
        await db.SaveChangesAsync();
        var moved = new BankPayment { OrderId = 10, BankId = sourceBank.Id,
            Amount = 20_000, IsVerified = true, VerifiedAt = new Clock().UtcNow };
        var retained = new BankPayment { OrderId = 10, BankId = sourceBank.Id, Amount = 5_000 };
        db.BankPayments.AddRange(moved, retained);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var actor = new SuperadminActor();
        var branch = new TestBranchContext(1);
        var version = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 10)).ManagementVersion;
        var mutation = new Snapshot(version);
        var notifications = new Mock<IOrderNotificationService>();
        notifications.Setup(n => n.NotifyOrderTransferred(10, 2, 1, true))
            .Returns(Task.CompletedTask);
        notifications.Setup(n => n.NotifyOrderManagementChanged(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>()))
            .Returns(Task.CompletedTask);

        var handler = new TransferOrderBranchHandler(db, new OrderRepository(db, new Clock()),
            actor, branch, mutation, notifications.Object, Mapper(), new Clock(), Mock.Of<IDeliveryRouteWorkflowService>());
        var pipeline = new OrderMutationBehavior<TransferOrderBranchCommand, OrderDto>(
            db, actor, branch, notifications.Object,
            NullLogger<OrderMutationBehavior<TransferOrderBranchCommand, OrderDto>>.Instance,
            mutation, new Clock());
        var request = new TransferOrderBranchCommand { Id = 10, TargetBranchId = 1,
            BankPaymentChanges = [new(moved.Id, destinationBank.Id)] };
        await pipeline.Handle(request, ct => handler.Handle(request, ct), default);

        await using var check = Db();
        var order = await check.Orders.AsNoTracking().SingleAsync(o => o.Id == 10);
        var actualMoved = await check.BankPayments.AsNoTracking().SingleAsync(p => p.Id == moved.Id);
        var actualRetained = await check.BankPayments.AsNoTracking().SingleAsync(p => p.Id == retained.Id);
        Assert.Equal(1, order.BranchId);
        Assert.Equal(1, order.OriginBranchId);
        Assert.Equal(OrderStatus.Taken, order.Status);
        Assert.True(order.ManagementVersion > version);
        Assert.Equal(destinationBank.Id, actualMoved.BankId);
        Assert.Equal(20_000, actualMoved.Amount);
        Assert.False(actualMoved.IsVerified);
        Assert.Null(actualMoved.VerifiedAt);
        Assert.Equal(sourceBank.Id, actualRetained.BankId);
        Assert.Equal(5_000, actualRetained.Amount);
        // A retained payment belongs financially to its original bank. Superadmin
        // must still be able to verify it after the dispatch branch has changed.
        var verification = new SenorArroz.Application.Features.BankPayments.Commands.VerifyBankPaymentHandler(
            new BankPaymentRepository(check), actor, branch);
        Assert.True(await verification.Handle(
            new SenorArroz.Application.Features.BankPayments.Commands.VerifyBankPaymentCommand
            { Id = retained.Id }, default));
        Assert.True((await check.BankPayments.AsNoTracking()
            .SingleAsync(p => p.Id == retained.Id)).IsVerified);
        var logs = await check.EntityAuditLogs.AsNoTracking().ToListAsync();
        Assert.Single(logs.Where(x => x.EntityType == "order_management"));
        var bankAudit = Assert.Single(logs.Where(x => x.EntityType == "order_bank_reassignment"));
        Assert.Contains("manualBankTransferRequired", bankAudit.MetadataJson);
        Assert.Null(check.Database.CurrentTransaction);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Reassigning_a_payment_from_a_closed_bank_period_is_rejected_atomically()
    {
        await using var db = Db();
        var source = new Bank { BranchId = 2, Name = "Origen banco" };
        var destination = new Bank { BranchId = 1, Name = "Destino banco" };
        db.Banks.AddRange(source, destination);
        await db.SaveChangesAsync();
        var payment = new BankPayment { OrderId = 10, BankId = source.Id,
            Amount = 15_000, IsVerified = true };
        db.BankPayments.Add(payment);
        await db.SaveChangesAsync();
        db.CashRegisterClosures.Add(new CashRegisterClosure
        {
            BranchId = 2, CreatedById = 70, ClosedAt = payment.CreatedAt.AddMinutes(1)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var actor = new SuperadminActor();
        var branch = new TestBranchContext(1);
        var version = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 10)).ManagementVersion;
        var mutation = new Snapshot(version);
        var request = new TransferOrderBranchCommand { Id = 10, TargetBranchId = 1,
            BankPaymentChanges = [new(payment.Id, destination.Id)] };
        var handler = new TransferOrderBranchHandler(db, new OrderRepository(db, new Clock()), actor,
            branch, mutation, Mock.Of<IOrderNotificationService>(), Mapper(), new Clock(),
            Mock.Of<IDeliveryRouteWorkflowService>());
        var pipeline = new OrderMutationBehavior<TransferOrderBranchCommand, OrderDto>(
            db, actor, branch, Mock.Of<IOrderNotificationService>(),
            NullLogger<OrderMutationBehavior<TransferOrderBranchCommand, OrderDto>>.Instance,
            mutation, new Clock());
        var error = await Assert.ThrowsAsync<BusinessException>(() =>
            pipeline.Handle(request, ct => handler.Handle(request, ct), default));
        Assert.Contains("cierre de caja", error.Message);

        await using var check = Db();
        Assert.Equal(2, (await check.Orders.AsNoTracking().SingleAsync(o => o.Id == 10)).BranchId);
        var after = await check.BankPayments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(source.Id, after.BankId);
        Assert.True(after.IsVerified);
        Assert.Empty(await check.EntityAuditLogs.Where(x => x.EntityType == "order_bank_reassignment").ToListAsync());
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Direct_SQL_updates_increment_version_and_cannot_rewrite_provenance()
    {
        await using var db = Db();
        await db.Database.ExecuteSqlRawAsync("UPDATE \"order\" SET notes = 'External update' WHERE id = 10");
        Assert.Equal(2, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == 10)).ManagementVersion);
        var exception = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            "UPDATE \"order\" SET origin_branch_id = 2 WHERE id = 10"));
        Assert.Equal("23514", exception.SqlState);
    }
}

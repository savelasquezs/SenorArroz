using SenorArroz.Application.Common.Services;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Shared.Constants;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Moq;
using SenorArroz.API.Controllers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Features.Orders.Queries;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Tests;

public class OrderBusinessRulesServiceTests
{
    [Fact]
    public void IsSameDay_true_when_order_and_now_share_colombia_calendar_day()
    {
        var utcNow = new DateTime(2026, 4, 15, 4, 30, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 14, 20, 0, 0, DateTimeKind.Utc);
        var clock = new FakeClock(utcNow);
        var sut = new OrderBusinessRulesService(clock);
        Assert.True(sut.IsSameDay(created));
    }

    [Fact]
    public void IsSameDay_false_for_previous_colombia_day()
    {
        var utcNow = new DateTime(2026, 4, 15, 4, 30, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 13, 10, 0, 0, DateTimeKind.Utc);
        var clock = new FakeClock(utcNow);
        var sut = new OrderBusinessRulesService(clock);
        Assert.False(sut.IsSameDay(created));
    }

    [Fact]
    public void CanModifyPayments_uses_colombia_same_day_not_utc_midnight()
    {
        var utcNow = new DateTime(2026, 4, 15, 4, 30, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 14, 20, 0, 0, DateTimeKind.Utc);
        var order = new Order { Status = OrderStatus.Delivered, CreatedAt = created };
        var clock = new FakeClock(utcNow);
        var sut = new OrderBusinessRulesService(clock);
        Assert.True(sut.CanModifyPayments(order, Roles.Cashier));
    }

    [Fact]
    public void CanModifyPayments_true_when_prepareAt_is_colombia_today_even_if_created_days_ago()
    {
        var utcNow = new DateTime(2026, 4, 15, 15, 0, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 10, 12, 0, 0, DateTimeKind.Utc);
        var prepareAt = new DateTime(2026, 4, 15, 20, 0, 0, DateTimeKind.Utc);
        var order = new Order
        {
            Status = OrderStatus.Taken,
            CreatedAt = created,
            PrepareAt = prepareAt,
        };
        var clock = new FakeClock(utcNow);
        var sut = new OrderBusinessRulesService(clock);
        Assert.True(sut.CanModifyPayments(order, Roles.Cashier));
        Assert.True(sut.CanModifyPayments(order, Roles.Admin));
    }

    [Fact]
    public void CanModifyPayments_false_for_admin_when_neither_created_nor_prepareAt_is_colombia_today()
    {
        var utcNow = new DateTime(2026, 4, 15, 15, 0, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 10, 12, 0, 0, DateTimeKind.Utc);
        var prepareAt = new DateTime(2026, 4, 14, 20, 0, 0, DateTimeKind.Utc);
        var order = new Order
        {
            Status = OrderStatus.Taken,
            CreatedAt = created,
            PrepareAt = prepareAt,
        };
        var clock = new FakeClock(utcNow);
        var sut = new OrderBusinessRulesService(clock);
        Assert.False(sut.CanModifyPayments(order, Roles.Admin));
        Assert.False(sut.CanModifyPayments(order, Roles.Cashier));
        Assert.True(sut.CanModifyPayments(order, Roles.Superadmin));
    }

    [Fact]
    public void CanUpdateOrder_allows_superadmin_for_delivered_order_from_previous_colombia_day()
    {
        var utcNow = new DateTime(2026, 4, 15, 15, 0, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 10, 12, 0, 0, DateTimeKind.Utc);
        var order = new Order { Status = OrderStatus.Delivered, CreatedAt = created };
        var sut = new OrderBusinessRulesService(new FakeClock(utcNow));

        Assert.True(sut.CanUpdateOrder(order, Roles.Superadmin));
        Assert.False(sut.CanUpdateOrder(order, Roles.Admin));
        Assert.False(sut.CanUpdateOrder(order, Roles.Cashier));
    }

    [Fact]
    public void CanUpdateOrderProducts_allows_superadmin_for_delivered_order_from_previous_colombia_day()
    {
        var utcNow = new DateTime(2026, 4, 15, 15, 0, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 4, 10, 12, 0, 0, DateTimeKind.Utc);
        var order = new Order { Status = OrderStatus.Delivered, CreatedAt = created };
        var sut = new OrderBusinessRulesService(new FakeClock(utcNow));

        Assert.True(sut.CanUpdateOrderProducts(order, Roles.Superadmin));
        Assert.False(sut.CanUpdateOrderProducts(order, Roles.Admin));
        Assert.False(sut.CanUpdateOrderProducts(order, Roles.Cashier));
    }

    [Theory]
    [InlineData(Roles.Admin)]
    [InlineData(Roles.Superadmin)]
    public void IsStatusTransitionValid_allows_admins_to_change_between_all_statuses(string role)
    {
        var sut = new OrderBusinessRulesService(new FakeClock(DateTime.UtcNow));
        var statuses = Enum.GetValues<OrderStatus>().Where(x => x != OrderStatus.AwaitingPayment);

        foreach (var current in statuses)
        foreach (var target in statuses)
        {
            var order = new Order { Status = current };
            Assert.True(
                sut.IsStatusTransitionValid(order, target, role),
                $"Expected {role} to change status from {current} to {target}");
        }
    }

    [Theory]
    [InlineData(Roles.Admin)]
    [InlineData(Roles.Superadmin)]
    [InlineData(Roles.Cashier)]
    public void IsStatusTransitionValid_blocks_manual_payment_state_transitions(string role)
    {
        var sut = new OrderBusinessRulesService(new FakeClock(DateTime.UtcNow));

        Assert.False(sut.IsStatusTransitionValid(new Order { Status = OrderStatus.AwaitingPayment }, OrderStatus.Taken, role));
        Assert.False(sut.IsStatusTransitionValid(new Order { Status = OrderStatus.Taken }, OrderStatus.AwaitingPayment, role));
    }

    [Theory]
    [InlineData(Roles.Kitchen)]
    [InlineData(Roles.Deliveryman)]
    public void IsStatusTransitionValid_blocks_operational_roles_from_returning_ready_to_in_preparation(string role)
    {
        var sut = new OrderBusinessRulesService(new FakeClock(DateTime.UtcNow));
        var order = new Order { Status = OrderStatus.Ready };

        Assert.False(sut.IsStatusTransitionValid(order, OrderStatus.InPreparation, role));
    }

    [Theory]
    [InlineData(OrderStatus.InPreparation, OrderStatus.Taken, true)]
    [InlineData(OrderStatus.Ready, OrderStatus.InPreparation, true)]
    [InlineData(OrderStatus.OnTheWay, OrderStatus.Ready, true)]
    [InlineData(OrderStatus.OnTheWay, OrderStatus.Taken, true)]
    [InlineData(OrderStatus.Delivered, OrderStatus.OnTheWay, false)]
    [InlineData(OrderStatus.Delivered, OrderStatus.Ready, false)]
    [InlineData(OrderStatus.Ready, OrderStatus.Taken, false, "rappi")]
    public void Cashier_can_correct_active_orders(OrderStatus from, OrderStatus to, bool allowed, string? provider = null)
    {
        var sut = new OrderBusinessRulesService(new FakeClock(DateTime.UtcNow));
        var order = new Order { Status = from, ExternalFulfillmentProvider = provider };
        Assert.Equal(allowed, sut.IsStatusTransitionValid(order, to, Roles.Cashier));
        Assert.Equal(allowed, OrderBusinessRulesService.GetAllowedStatusTransitions(from, order.Type, provider, Roles.Cashier).Contains(to));
    }

    [Theory]
    [InlineData(Roles.Cashier, OrderStatus.Ready, null, null, OrderStatus.InPreparation, true)]
    [InlineData(Roles.Cashier, OrderStatus.Delivered, null, null, OrderStatus.OnTheWay, false)]
    [InlineData(Roles.Cashier, OrderStatus.Ready, "rappi", null, OrderStatus.OnTheWay, false)]
    [InlineData(Roles.Admin, OrderStatus.Ready, "rappi", null, OrderStatus.Cancelled, false)]
    [InlineData(Roles.Kitchen, OrderStatus.Ready, null, null, OrderStatus.InPreparation, false)]
    [InlineData(Roles.Deliveryman, OrderStatus.OnTheWay, null, 4, OrderStatus.Delivered, true)]
    [InlineData(Roles.Deliveryman, OrderStatus.OnTheWay, null, 5, OrderStatus.Delivered, false)]
    public async Task Order_detail_lists_only_transitions_available_to_the_session(
        string role, OrderStatus current, string? provider, int? deliveryManId, OrderStatus target, bool allowed)
    {
        var actor = new Mock<ICurrentUser>();
        actor.SetupGet(user => user.Role).Returns(role);
        actor.SetupGet(user => user.Id).Returns(4);
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<GetOrderWithDetailsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderWithDetailsDto { Id = 1, BranchId = 1, Status = current, Type = OrderType.Delivery,
                DeliveryManId = deliveryManId, ExternalFulfillmentProvider = provider });
        var controller = new OrdersController(mediator.Object, new FakeClock(DateTime.UtcNow), Mock.Of<IUserRepository>(),
            actor.Object, new TestBranchContext(), TestTenantContext.Default, null!);

        var result = await controller.GetOrderWithDetails(1);

        var body = Assert.IsType<OrderWithDetailsDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.NotNull(body.AllowedStatusTransitions);
        Assert.DoesNotContain(current, body.AllowedStatusTransitions);
        Assert.Equal(allowed, body.AllowedStatusTransitions.Contains(target));
    }

    [Theory]
    [InlineData(Roles.Cashier)]
    [InlineData(Roles.Kitchen)]
    [InlineData(Roles.Deliveryman)]
    public void IsStatusTransitionValid_blocks_non_admins_from_uncancelling(string role)
    {
        var sut = new OrderBusinessRulesService(new FakeClock(DateTime.UtcNow));
        var order = new Order { Status = OrderStatus.Cancelled };

        Assert.False(sut.IsStatusTransitionValid(order, OrderStatus.Ready, role));
    }

}

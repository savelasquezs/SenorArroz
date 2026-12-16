using AutoMapper;
using SenorArroz.Application.Common.Printing;
using SenorArroz.Application.Features.ReservationDeposits.DTOs;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Application.Mappings;

public class OrderMappingProfile : Profile
{
    public OrderMappingProfile()
    {
        CreateMap<ReservationDeposit, ReservationDepositDto>()
            .ForMember(d => d.BankName, o => o.MapFrom(s => s.Bank != null ? s.Bank.Name : null))
            .ForMember(d => d.AppName, o => o.MapFrom(s => s.App != null ? s.App.Name : null))
            .ForMember(d => d.ReceivedByName, o => o.MapFrom(s => s.ReceivedBy != null ? s.ReceivedBy.Name : string.Empty));

        // Order -> OrderDto
        CreateMap<Order, OrderDto>()
            .ForMember(d => d.ReservationVerification, o => o.MapFrom(s => s.ReservationVerification == null ? null
                : new ReservationVerificationDto(
                    s.ReservationVerification.Status == ReservationVerification.AwaitingReply
                        && s.ReservationVerification.OutboundMessage != null
                        && s.ReservationVerification.OutboundMessage.Status == SenorArroz.Domain.Enums.WhatsAppMessageStatus.Failed
                        ? ReservationVerification.ReviewSend : s.ReservationVerification.Status,
                    s.ReservationVerification.RespondedAt, s.ReservationVerification.Revision)))
            .ForMember(dest => dest.BranchName, opt => opt.MapFrom(src => src.Branch.Name))
            .ForMember(dest => dest.TakenByName, opt => opt.MapFrom(src => src.TakenBy.Name))
            .ForMember(dest => dest.CustomerName, opt => opt.MapFrom(src => src.Customer != null ? src.Customer.Name : null))
            .ForMember(dest => dest.CustomerPhone, opt => opt.MapFrom(src => src.Customer != null ? src.Customer.Phone1 : null))
            .ForMember(dest => dest.CustomerWhatsAppUsername, opt => opt.MapFrom(src => src.Customer != null ? src.Customer.WhatsAppUsername : null))
            .ForMember(dest => dest.HasWhatsAppConversation, opt => opt.MapFrom(src => src.WhatsAppConversationId.HasValue))
            .ForMember(dest => dest.AddressVersion, opt => opt.MapFrom(src => src.Address != null ? src.Address.UpdatedAt.Ticks.ToString() : null))
            .ForMember(dest => dest.AddressDescription, opt => opt.MapFrom(src => src.Address != null ? src.Address.AddressText : null))
            .ForMember(dest => dest.AddressAdditionalInfo, opt => opt.MapFrom(src => src.Address != null ? src.Address.AdditionalInfo : null))
            .ForMember(dest => dest.NeighborhoodId, opt => opt.MapFrom(src => src.Address != null && src.Address.Neighborhood != null ? src.Address.Neighborhood.Id : (int?)null))
            .ForMember(dest => dest.NeighborhoodName, opt => opt.MapFrom(src => src.Address != null && src.Address.Neighborhood != null ? src.Address.Neighborhood.Name : null))
            .ForMember(dest => dest.Latitude, opt => opt.MapFrom(src => src.Address != null ? src.Address.Latitude : null))
            .ForMember(dest => dest.Longitude, opt => opt.MapFrom(src => src.Address != null ? src.Address.Longitude : null))
            .ForMember(dest => dest.LoyaltyRuleName, opt => opt.MapFrom(src =>
                !string.IsNullOrWhiteSpace(src.AppliedBenefitLabel)
                    ? src.AppliedBenefitLabel
                    : !string.IsNullOrWhiteSpace(src.LoyaltyRewardSnapshot)
                    ? src.LoyaltyRewardSnapshot
                    : src.LoyaltyCycleStep != null
                        ? src.LoyaltyCycleStep.RewardLabel
                        : null))
            .ForMember(dest => dest.DeliveryManName, opt => opt.MapFrom(src => src.DeliveryMan != null ? src.DeliveryMan.Name : null))
            .ForMember(dest => dest.PickupDrinks, opt => opt.MapFrom(src =>
                src.DeliveryManId.HasValue
                    ? src.OrderDetails.Where(line => line.Quantity > 0 && line.Product != null
                        && line.Product.Category != null
                        && (line.Product.Category.StorefrontRole == "beverage"
                            || line.Product.Category.Name.Trim().ToLower() == "gaseosas"))
                        .Select(line => new PickupDrinkDto(line.Product.Name, line.Quantity)).ToList()
                    : new List<PickupDrinkDto>()))
            .ForMember(dest => dest.TypeDisplayName, opt => opt.MapFrom(src => GetTypeDisplayName(src.Type)))
            .ForMember(dest => dest.StatusDisplayName, opt => opt.MapFrom(src => GetStatusDisplayName(src.Status)))
            .ForMember(dest => dest.AllowedStatusTransitions, opt => opt.Ignore())
            .ForMember(dest => dest.StatusTimes, opt => opt.MapFrom(src => src.GetStatusTimes()))
            .ForMember(dest => dest.DeliveryRoutePlanningWarnings, opt => opt.MapFrom(src =>
                src.DeliveryRoute != null ? src.DeliveryRoute.PlanningWarnings : null))
            .ForMember(dest => dest.DeliveryRouteStopSequence, opt => opt.MapFrom(src =>
                src.DeliveryRouteStop != null ? (int?)src.DeliveryRouteStop.StopSequence : null))
            .ForMember(dest => dest.DeliveryRouteStartedAtUtc, opt => opt.MapFrom(src =>
                src.DeliveryRoute != null ? src.DeliveryRoute.RouteStartedAtUtc : null))
            .ForMember(dest => dest.DeliveryRouteCompletedAtUtc, opt => opt.MapFrom(src =>
                src.DeliveryRoute != null ? src.DeliveryRoute.CompletedAtUtc : null))
            .ForMember(dest => dest.DeliveryRouteMetaDurationSeconds, opt => opt.MapFrom(src =>
                src.DeliveryRoute != null ? src.DeliveryRoute.MetaDurationSeconds : null))
            .ForMember(dest => dest.DeliveryRouteActualDurationSeconds, opt => opt.MapFrom(src =>
                src.DeliveryRoute != null ? src.DeliveryRoute.ActualDurationSeconds : null))
            .ForMember(dest => dest.WasAutomaticallyDelivered, opt => opt.MapFrom(src =>
                src.DeliveryRouteStop != null && src.DeliveryRouteStop.AutoDeliveredAtUtc.HasValue))
            .ForMember(dest => dest.BankPayments, opt => opt.MapFrom(src => src.BankPayments))
            .ForMember(dest => dest.AppPayments, opt => opt.MapFrom(src => src.AppPayments))
            .ForMember(dest => dest.TotalDeposited, opt => opt.MapFrom(src => src.Deposits.Sum(d => d.Amount)))
            .ForMember(dest => dest.ReservationDeposits, opt => opt.MapFrom(src => src.Deposits))
            // Populated exclusively by the kitchen list handler after a scoped paged read.
            .ForMember(dest => dest.KitchenDetails, opt => opt.Ignore())
            .ForMember(dest => dest.SummaryLines, opt => opt.MapFrom(src =>
                src.OrderDetails
                    .OrderBy(d => d.Id)
                    .Select(d => new OrderLineSummaryDto
                    {
                        ProductName = KitchenProductNameFormatter.Format(d.Product != null ? d.Product.Name : string.Empty),
                        Quantity = d.Quantity
                    })
                    .ToList()));

        // Order -> OrderWithDetailsDto
        CreateMap<Order, OrderWithDetailsDto>()
            .IncludeBase<Order, OrderDto>()
            .ForMember(dest => dest.OrderDetails, opt => opt.MapFrom(src => src.OrderDetails))
            .ForMember(dest => dest.BankPayments, opt => opt.MapFrom(src => src.BankPayments))
            .ForMember(dest => dest.AppPayments, opt => opt.MapFrom(src => src.AppPayments));

        // OrderDetail -> OrderDetailDto (Product puede ser null si Include no cargó o FK huérfano)
        CreateMap<OrderDetail, OrderDetailDto>()
            .ForMember(dest => dest.ProductName, opt => opt.MapFrom(src =>
                src.Product != null ? src.Product.Name : $"Producto #{src.ProductId}"))
            .ForMember(dest => dest.ProductDescription, opt => opt.MapFrom(src =>
                src.Product != null ? src.Product.Name : null))
            .ForMember(dest => dest.ProductCategoryId, opt => opt.MapFrom(src =>
                src.Product != null ? (int?)src.Product.CategoryId : null))
            .ForMember(dest => dest.ProductCategoryName, opt => opt.MapFrom(src =>
                src.Product != null && src.Product.Category != null
                    ? src.Product.Category.Name
                    : null));

        // CreateOrderDto -> Order
        CreateMap<CreateOrderDto, Order>()
            .ForMember(d => d.ReservationVerification, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppAssistanceSourceBranchId, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppAssistanceSurcharge, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryCompletionSource, opt => opt.Ignore())
            .ForMember(dest => dest.OriginBranchId, opt => opt.Ignore())
            .ForMember(dest => dest.ManagementVersion, opt => opt.Ignore())
            .ForMember(dest => dest.TenantId, opt => opt.Ignore())
            .ForMember(dest => dest.StorefrontIdempotencyKey, opt => opt.Ignore())
            .ForMember(dest => dest.PosCreationKey, opt => opt.Ignore())
            .ForMember(dest => dest.PosCreationFingerprint, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppConversationId, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppConversation, opt => opt.Ignore())
            .ForMember(dest => dest.Id, opt => opt.Ignore())
            .ForMember(dest => dest.Status, opt => opt.Ignore())
            .ForMember(dest => dest.StatusTimes, opt => opt.Ignore())
            .ForMember(dest => dest.PreparedNotifiedAt, opt => opt.Ignore())
            .ForMember(dest => dest.CancelledReason, opt => opt.Ignore())
            .ForMember(dest => dest.CreatedAt, opt => opt.Ignore())
            .ForMember(dest => dest.UpdatedAt, opt => opt.Ignore())
            .ForMember(dest => dest.Branch, opt => opt.Ignore())
            .ForMember(dest => dest.TakenBy, opt => opt.Ignore())
            .ForMember(dest => dest.Customer, opt => opt.Ignore())
            .ForMember(dest => dest.Address, opt => opt.Ignore())
            .ForMember(dest => dest.LoyaltyCycleStep, opt => opt.Ignore())
            .ForMember(dest => dest.LoyaltyCycleStepId, opt => opt.Ignore())
            .ForMember(dest => dest.LoyaltyRewardSnapshot, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryMan, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryManId, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryRouteId, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryRoute, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryRouteStop, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryAppConnectionId, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryAppConnection, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalOrderId, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalStoreName, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalCustomerPhone, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalDeliveryAddress, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalTotalDiscounts, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalDiscountByRappi, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalDiscountByPartner, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalCharges, opt => opt.Ignore())
            .ForMember(dest => dest.OrderSource, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalFulfillmentProvider, opt => opt.Ignore())
            .ForMember(dest => dest.ManualBenefitGrantedByUserId, opt => opt.Ignore())
            .ForMember(dest => dest.ManualBenefitGrantedByUserName, opt => opt.Ignore())
            .ForMember(dest => dest.ManualBenefitGrantedAt, opt => opt.Ignore())
            .ForMember(dest => dest.OrderDetails, opt => opt.Ignore())
            .ForMember(dest => dest.InventoryIssue, opt => opt.Ignore())
            .ForMember(dest => dest.InventoryAllocations, opt => opt.Ignore())
            .ForMember(dest => dest.BankPayments, opt => opt.Ignore())
            .ForMember(dest => dest.AppPayments, opt => opt.Ignore())
            .ForMember(dest => dest.WompiPaymentAttempts, opt => opt.Ignore())
            .ForMember(dest => dest.Deposits, opt => opt.Ignore())
            .ForMember(dest => dest.PaidInStoreCash, opt => opt.Ignore())
            .ForMember(dest => dest.PaidInStoreCashAt, opt => opt.Ignore())
            .ForMember(dest => dest.PaidInStoreCashAmount, opt => opt.Ignore());

        // CreateOrderDetailDto -> OrderDetail
        CreateMap<CreateOrderDetailDto, OrderDetail>()
            .ForMember(dest => dest.TenantId, opt => opt.Ignore())
            .ForMember(dest => dest.Id, opt => opt.Ignore())
            .ForMember(dest => dest.OrderId, opt => opt.Ignore())
            .ForMember(dest => dest.Subtotal, opt => opt.Ignore())
            .ForMember(dest => dest.CreatedAt, opt => opt.Ignore())
            .ForMember(dest => dest.UpdatedAt, opt => opt.Ignore())
            .ForMember(dest => dest.Order, opt => opt.Ignore())
            .ForMember(dest => dest.Product, opt => opt.Ignore());

        // UpdateOrderDto -> Order (para actualizaciones)
        CreateMap<UpdateOrderDto, Order>()
            .ForMember(d => d.ReservationVerification, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppAssistanceSourceBranchId, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppAssistanceSurcharge, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryCompletionSource, opt => opt.Ignore())
            .ForMember(dest => dest.OriginBranchId, opt => opt.Ignore())
            .ForMember(dest => dest.ManagementVersion, opt => opt.Ignore())
            .ForMember(dest => dest.TenantId, opt => opt.Ignore())
            .ForMember(dest => dest.StorefrontIdempotencyKey, opt => opt.Ignore())
            .ForMember(dest => dest.PosCreationKey, opt => opt.Ignore())
            .ForMember(dest => dest.PosCreationFingerprint, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppConversationId, opt => opt.Ignore())
            .ForMember(dest => dest.WhatsAppConversation, opt => opt.Ignore())
            .ForMember(dest => dest.OrderDetails, opt => opt.Ignore())
            .ForMember(dest => dest.InventoryIssue, opt => opt.Ignore())
            .ForMember(dest => dest.InventoryAllocations, opt => opt.Ignore())
            .ForMember(dest => dest.BranchId, opt => opt.Ignore())
            .ForMember(dest => dest.TakenById, opt => opt.Ignore())
            .ForMember(dest => dest.LoyaltyCycleStepId, opt => opt.Ignore())
            .ForMember(dest => dest.LoyaltyRewardSnapshot, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryRouteId, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryManId, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryAppConnectionId, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalOrderId, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalStoreName, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalCustomerPhone, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalDeliveryAddress, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalTotalDiscounts, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalDiscountByRappi, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalDiscountByPartner, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalCharges, opt => opt.Ignore())
            .ForMember(dest => dest.OrderSource, opt => opt.Ignore())
            .ForMember(dest => dest.ExternalFulfillmentProvider, opt => opt.Ignore())
            .ForMember(dest => dest.PreparedNotifiedAt, opt => opt.Ignore())
            .ForMember(dest => dest.Status, opt => opt.Ignore())
            .ForMember(dest => dest.StatusTimes, opt => opt.Ignore())
            .ForMember(dest => dest.ManualBenefitGrantedByUserId, opt => opt.Ignore())
            .ForMember(dest => dest.ManualBenefitGrantedByUserName, opt => opt.Ignore())
            .ForMember(dest => dest.ManualBenefitGrantedAt, opt => opt.Ignore())
            .ForMember(dest => dest.CancelledReason, opt => opt.Ignore())
            .ForMember(dest => dest.PaidInStoreCash, opt => opt.Ignore())
            .ForMember(dest => dest.PaidInStoreCashAt, opt => opt.Ignore())
            .ForMember(dest => dest.PaidInStoreCashAmount, opt => opt.Ignore())
            .ForMember(dest => dest.Branch, opt => opt.Ignore())
            .ForMember(dest => dest.TakenBy, opt => opt.Ignore())
            .ForMember(dest => dest.Customer, opt => opt.Ignore())
            .ForMember(dest => dest.Address, opt => opt.Ignore())
            .ForMember(dest => dest.LoyaltyCycleStep, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryMan, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryRoute, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryRouteStop, opt => opt.Ignore())
            .ForMember(dest => dest.DeliveryAppConnection, opt => opt.Ignore())
            .ForMember(dest => dest.BankPayments, opt => opt.Ignore())
            .ForMember(dest => dest.AppPayments, opt => opt.Ignore())
            .ForMember(dest => dest.WompiPaymentAttempts, opt => opt.Ignore())
            .ForMember(dest => dest.Deposits, opt => opt.Ignore())
            .ForMember(dest => dest.Id, opt => opt.Ignore())
            .ForMember(dest => dest.CreatedAt, opt => opt.Ignore())
            .ForMember(dest => dest.UpdatedAt, opt => opt.Ignore())
            .ForAllMembers(opt => opt.Condition((src, dest, srcMember) => srcMember != null));

        // UpdateOrderDetailDto -> OrderDetail (para actualizaciones)
        CreateMap<UpdateOrderDetailDto, OrderDetail>()
            .ForMember(dest => dest.TenantId, opt => opt.Ignore())
            .ForMember(dest => dest.OrderId, opt => opt.Ignore())
            .ForMember(dest => dest.Subtotal, opt => opt.Ignore())
            .ForMember(dest => dest.Order, opt => opt.Ignore())
            .ForMember(dest => dest.Product, opt => opt.Ignore())
            .ForMember(dest => dest.CreatedAt, opt => opt.Ignore())
            .ForMember(dest => dest.UpdatedAt, opt => opt.Ignore())
            .ForAllMembers(opt => opt.Condition((src, dest, srcMember) => srcMember != null));
    }

    private static string GetTypeDisplayName(Domain.Enums.OrderType? type)
    {
        return type switch
        {
            Domain.Enums.OrderType.Onsite => "En el local",
            Domain.Enums.OrderType.Delivery => "Domicilio",
            Domain.Enums.OrderType.Reservation => "Reserva",
            _ => "No especificado"
        };
    }

    private static string GetStatusDisplayName(Domain.Enums.OrderStatus status)
    {
        return status switch
        {
            Domain.Enums.OrderStatus.AwaitingPayment => "Esperando pago",
            Domain.Enums.OrderStatus.Taken => "Tomado",
            Domain.Enums.OrderStatus.InPreparation => "En preparación",
            Domain.Enums.OrderStatus.Ready => "Listo",
            Domain.Enums.OrderStatus.OnTheWay => "En camino",
            Domain.Enums.OrderStatus.Delivered => "Entregado",
            Domain.Enums.OrderStatus.Cancelled => "Cancelado",
            _ => "Desconocido"
        };
    }
}

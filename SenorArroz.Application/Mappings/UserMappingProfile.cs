// SenorArroz.Application/Mappings/UserMappingProfile.cs
using AutoMapper;
using SenorArroz.Application.Features.Users.DTOs;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Application.Mappings
{
    public class UserMappingProfile : Profile
    {
        public UserMappingProfile()
        {
            // User -> UserDto (para responses)
            CreateMap<User, UserDto>()
                .ForMember(dest => dest.BranchName,
                           opt => opt.MapFrom(src => src.Branch != null ? src.Branch.Name : string.Empty))
                .ForMember(dest => dest.PayrollExpenseName,
                           opt => opt.MapFrom(src => src.PayrollExpense != null ? src.PayrollExpense.Name : null));

            // CreateUserDto -> User (para crear)
            CreateMap<CreateUserDto, User>()
                .ForMember(dest => dest.DeliveryLoginBlockedAtUtc, opt => opt.Ignore())
                .ForMember(dest => dest.DeliveryContextVersion, opt => opt.Ignore())
                .ForMember(dest => dest.LastDeliveryTakeId, opt => opt.Ignore())
                .ForMember(dest => dest.Id, opt => opt.Ignore())
                .ForMember(dest => dest.CreatedAt, opt => opt.Ignore())
                .ForMember(dest => dest.UpdatedAt, opt => opt.Ignore())
                .ForMember(dest => dest.Branch, opt => opt.Ignore())
                .ForMember(dest => dest.TenantId, opt => opt.Ignore())
                .ForMember(dest => dest.Tenant, opt => opt.Ignore())
                .ForMember(dest => dest.PasswordHash, opt => opt.Ignore())
                .ForMember(dest => dest.PayrollExpense, opt => opt.Ignore())
                .ForMember(dest => dest.ProfileImageUrl, opt => opt.Ignore())
                .ForMember(dest => dest.ActiveSessionId, opt => opt.Ignore())
                .ForMember(dest => dest.ActiveDeliverySessionId, opt => opt.Ignore())
                .ForMember(dest => dest.AccountType, opt => opt.Ignore())
                .ForMember(dest => dest.WebAccessEnabled, opt => opt.Ignore())
                .ForMember(dest => dest.DeliveryAppEnabled, opt => opt.Ignore())
                .ForMember(dest => dest.TakenOrders, opt => opt.Ignore())
                .ForMember(dest => dest.DeliveryOrders, opt => opt.Ignore())
                .ForMember(dest => dest.CreatedExpenseHeaders, opt => opt.Ignore())
                .ForMember(dest => dest.CreatedDailyPromotions, opt => opt.Ignore())
                .ForMember(dest => dest.RefreshTokens, opt => opt.Ignore())
                .ForMember(dest => dest.PasswordResetTokens, opt => opt.Ignore())
                .ForMember(dest => dest.DeviceTokens, opt => opt.Ignore())
                .ForMember(dest => dest.Active, opt => opt.MapFrom(src => true));

            // UpdateUserDto -> User (para actualizar)
            CreateMap<UpdateUserDto, User>()
                .ForMember(dest => dest.DeliveryLoginBlockedAtUtc, opt => opt.Ignore())
                .ForMember(dest => dest.DeliveryContextVersion, opt => opt.Ignore())
                .ForMember(dest => dest.LastDeliveryTakeId, opt => opt.Ignore())
                .ForMember(dest => dest.Id, opt => opt.Ignore())
                .ForMember(dest => dest.CreatedAt, opt => opt.Ignore())
                .ForMember(dest => dest.UpdatedAt, opt => opt.Ignore())
                .ForMember(dest => dest.Branch, opt => opt.Ignore())
                .ForMember(dest => dest.TenantId, opt => opt.Ignore())
                .ForMember(dest => dest.Tenant, opt => opt.Ignore())
                .ForMember(dest => dest.BranchId, opt => opt.Ignore())
                .ForMember(dest => dest.PasswordHash, opt => opt.Ignore())
                .ForMember(dest => dest.PayrollExpense, opt => opt.Ignore())
                .ForMember(dest => dest.ProfileImageUrl, opt => opt.Ignore())
                .ForMember(dest => dest.ActiveSessionId, opt => opt.Ignore())
                .ForMember(dest => dest.ActiveDeliverySessionId, opt => opt.Ignore())
                .ForMember(dest => dest.AccountType, opt => opt.Ignore())
                .ForMember(dest => dest.WebAccessEnabled, opt => opt.Ignore())
                .ForMember(dest => dest.DeliveryAppEnabled, opt => opt.Ignore())
                .ForMember(dest => dest.TakenOrders, opt => opt.Ignore())
                .ForMember(dest => dest.DeliveryOrders, opt => opt.Ignore())
                .ForMember(dest => dest.CreatedExpenseHeaders, opt => opt.Ignore())
                .ForMember(dest => dest.CreatedDailyPromotions, opt => opt.Ignore())
                .ForMember(dest => dest.RefreshTokens, opt => opt.Ignore())
                .ForMember(dest => dest.PasswordResetTokens, opt => opt.Ignore())
                .ForMember(dest => dest.DeviceTokens, opt => opt.Ignore());
        }
    }
}

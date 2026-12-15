using MediatR;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Auth.DTOs;


namespace SenorArroz.Application.Features.Auth.Commands
{
    public class LoginCommand : IRequest<AuthResponseDto>
    {
        public string Email { get; set; } = string.Empty;
        public string? Password { get; set; }
        public bool SupportsMfa { get; set; }
        public Guid? MfaId { get; set; }
        public Guid? MfaCodeId { get; set; }
        public string? MfaChannel { get; set; }
        public string? MfaCode { get; set; }
        public string? RecoveryCode { get; set; }
        public bool TrustDevice { get; set; }
        public string? TrustedDeviceToken { get; set; }
        public string? DeviceInstallationId { get; set; }
        public string IpAddress { get; set; } = string.Empty;
        public DeliveryAppClientVersion? DeliveryAppVersion { get; set; }
        public bool IsWebClient { get; set; }
    }
}

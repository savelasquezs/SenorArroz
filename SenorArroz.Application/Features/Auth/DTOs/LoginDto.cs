using System.ComponentModel.DataAnnotations;

namespace SenorArroz.Application.Features.Auth.DTOs
{
    public class LoginDto
    {
        [Required(ErrorMessage = "El email es requerido")]
        [EmailAddress(ErrorMessage = "El formato del email no es válido")]
        public string Email { get; set; } = string.Empty;

        [MinLength(6, ErrorMessage = "La contraseña debe tener al menos 6 caracteres")]
        public string? Password { get; set; }

        public bool SupportsMfa { get; set; }
        public Guid? MfaId { get; set; }
        public Guid? MfaCodeId { get; set; }
        [MaxLength(16)] public string? MfaChannel { get; set; }
        [MaxLength(6)] public string? MfaCode { get; set; }
        [MaxLength(24)] public string? RecoveryCode { get; set; }
        public bool TrustDevice { get; set; }
        public string? TrustedDeviceToken { get; set; }

        [MaxLength(64, ErrorMessage = "El identificador del dispositivo no puede superar 64 caracteres")]
        public string? DeviceInstallationId { get; set; }
    }
}

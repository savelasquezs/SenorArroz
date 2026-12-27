using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

/// <summary>Token FCM registrado por el domiciliario para recibir push notifications.</summary>
public class UserDeviceToken : TenantOwnedEntity
{
    public int UserId { get; set; }

    /// <summary>Token FCM emitido por Firebase en el dispositivo.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>"android" o "ios"</summary>
    public string Platform { get; set; } = "android";

    /// <summary>Fecha del último registro/refresh del token.</summary>
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    public string? PhoneCheckHash { get; set; }
    public string? PhoneCheckDevice { get; set; }
    public DateTime? PhoneCheckUntil { get; set; }

    // Navigation
    public virtual Tenant Tenant { get; set; } = null!;
    public virtual User User { get; set; } = null!;
}

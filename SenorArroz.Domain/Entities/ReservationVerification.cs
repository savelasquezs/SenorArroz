using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

public class ReservationVerification : ITenantOwned
{
    public const string Reconfirm = "reconfirm";
    public const string AwaitingReply = "awaitingReply";
    public const string ReviewSend = "reviewSend";
    public const string ChangesRequested = "changesRequested";
    public const string VerifiedWhatsApp = "verifiedWhatsApp";
    public const string VerifiedPhone = "verifiedPhone";

    public int TenantId { get; set; }
    public int OrderId { get; set; }
    public long Revision { get; set; } = 1;
    public string Status { get; set; } = ReviewSend;
    public int? OutboundMessageId { get; set; }
    public DateTime? RespondedAt { get; set; }
    public int? VerifiedByUserId { get; set; }
    public virtual WhatsAppMessage? OutboundMessage { get; set; }
}

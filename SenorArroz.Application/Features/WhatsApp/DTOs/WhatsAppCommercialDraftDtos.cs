using System.Text.Json;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Application.Features.WhatsApp.DTOs;

public sealed class WhatsAppDraftWriteDto
{
    public int SessionId { get; set; }
    public int ExpectedVersion { get; set; }
    public long AttentionVersion { get; set; }
    public CreateOrderDto Order { get; set; } = new();
    public JsonElement? Editor { get; set; }
    public string CommercialStatus { get; set; } = "in_progress";
    public string? ReviewedFingerprint { get; set; }
    public string? Note { get; set; }
    public WhatsAppProductChoiceSourceDto? ProductChoiceSource { get; set; }
    public bool FromCatalogShortcut { get; set; }
    public int? TakenOrderId { get; set; }
}

public sealed record WhatsAppProductChoiceSourceDto(int MessageId, int ChoiceIndex, int ProductId, int[]? OptionProductIds = null);
public sealed record WhatsAppDraftAddressRequest(int SessionId, int ExpectedVersion, long AttentionVersion,
    int? ComplementMessageId = null, string? Complement = null);
public sealed record WhatsAppDraftAddressSuggestion(WhatsAppCommercialDraftDto? Draft, bool CanAskComplement,
    string? Complement, int? ComplementMessageId, int? MessageId = null);
public sealed record WhatsAppInternalNote(int UserId, string Text, DateTime CreatedAt);
public sealed record WhatsAppProductChoiceGroupDto(int Id, string Name, bool IsRice, string? Shortcut);
public sealed record WhatsAppProductSuggestionsRequest(int[] MessageIds);
public sealed record WhatsAppProductSuggestionActivityRequest(string Action, string[] SuggestionIds);
public sealed record WhatsAppProductSuggestionOptionDto(int ProductId, string Name);
public sealed record WhatsAppTakenOrderChoiceDto(int OrderId, int Total);
public sealed record WhatsAppProductSuggestionDto(string Kind, int? ProductId, string? Name, int Quantity,
    int? UnitPrice, bool Available, string? Reply, int? ChoiceGroupId = null, int? ChoiceIndex = null, string? AuditId = null,
    IReadOnlyList<WhatsAppProductSuggestionOptionDto>? ChoiceOptions = null, string? KitchenNote = null,
    WhatsAppProductSuggestions.ReservationSchedule? ReservationSchedule = null);
public sealed record WhatsAppMessageProductSuggestionsDto(int MessageId, IReadOnlyList<WhatsAppProductSuggestionDto> Suggestions);
public sealed record WhatsAppProductSuggestionsDto(int BranchId, IReadOnlyList<WhatsAppMessageProductSuggestionsDto> Messages);
public sealed record WhatsAppCommercialDraftDto(int SessionId, Guid AttemptId, int ConversationId,
    int Version, string Status, string CommercialStatus, CreateOrderDto Order, JsonElement? Editor,
    int? OrderId, string? CheckoutId, string? ConfirmationStatus, string? ConfirmationError,
    IReadOnlyList<WhatsAppInternalNote> InternalNotes, DateTime? OrderDate = null, int? TakenOrderId = null);
public sealed record WhatsAppCommercialOrderDto(int OrderId, DateTime OrderDate, OrderStatus Status,
    bool IsPendingReservation, DateTime? ReservedFor);
public sealed record WhatsAppDraftQuoteDto(string Fingerprint, int Total, IReadOnlyList<string> Changes,
    IReadOnlyList<string> Errors);

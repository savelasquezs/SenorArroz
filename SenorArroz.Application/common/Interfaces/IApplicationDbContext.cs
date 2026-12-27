using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Application.Common.Interfaces
{
    public interface IApplicationDbContext
    {
        DatabaseFacade Database { get; }
        DbSet<StaffMfaAccount> StaffMfaAccounts { get; set; }
        DbSet<ElectronicInvoiceIntegration> ElectronicInvoiceIntegrations { get; set; }
        DbSet<ElectronicInvoiceBranding> ElectronicInvoiceBrandings { get; set; }
        DbSet<CustomerBillingRecipient> CustomerBillingRecipients { get; set; }
        DbSet<BillingRecipientProfile> BillingRecipientProfiles { get; set; }
        DbSet<ElectronicInvoiceDocument> ElectronicInvoiceDocuments { get; set; }
        DbSet<Address> Addresses { get; set; }
        DbSet<AddressBranch> AddressBranches { get; set; }

        DbSet<App> Apps { get; set; }

        DbSet<AppPayment> AppPayments { get; set; }

        DbSet<Bank> Banks { get; set; }

        DbSet<BankPayment> BankPayments { get; set; }

        DbSet<BankTransfer> BankTransfers { get; set; }

        DbSet<CashRegisterClosure> CashRegisterClosures { get; set; }
        DbSet<CashClosureBankReconciliation> CashClosureBankReconciliations { get; set; }
        DbSet<CashClosureInformalLoan> CashClosureInformalLoans { get; set; }
        DbSet<CashVaultMovement> CashVaultMovements { get; set; }

        DbSet<BranchInformalLoan> BranchInformalLoans { get; set; }
        DbSet<BranchInformalLoanPayment> BranchInformalLoanPayments { get; set; }

        DbSet<BranchInformalLoanExemptOrder> BranchInformalLoanExemptOrders { get; set; }

        DbSet<Branch> Branches { get; set; }
        DbSet<Tenant> Tenants { get; set; }
        DbSet<BranchBusinessHour> BranchBusinessHours { get; set; }

        DbSet<BranchAiSetting> BranchAiSettings { get; set; }

        DbSet<BranchPrintSettings> BranchPrintSettings { get; set; }

        DbSet<BusinessDocument> BusinessDocuments { get; set; }

        DbSet<WhatsAppBranchSetting> WhatsAppBranchSettings { get; set; }
        DbSet<WhatsAppBranchAssistance> WhatsAppBranchAssistances { get; set; }
        DbSet<WhatsAppChannelSetting> WhatsAppChannelSettings { get; set; }
        DbSet<TenantAiSetting> TenantAiSettings { get; set; }
        DbSet<WhatsAppCommerceSession> WhatsAppCommerceSessions { get; set; }
        DbSet<WhatsAppInboxTakenReset> WhatsAppInboxTakenResets { get; set; }
        DbSet<WhatsAppInboxLabel> WhatsAppInboxLabels { get; set; }
        DbSet<WhatsAppConversationLabel> WhatsAppConversationLabels { get; set; }
        DbSet<WhatsAppCommerceSessionToken> WhatsAppCommerceSessionTokens { get; set; }
        DbSet<WhatsAppFlowExchange> WhatsAppFlowExchanges { get; set; }
        DbSet<WhatsAppCommerceOutboxMessage> WhatsAppCommerceOutboxMessages { get; set; }
        DbSet<WhatsAppCommerceEvent> WhatsAppCommerceEvents { get; set; }

        DbSet<WhatsAppConversation> WhatsAppConversations { get; set; }

        DbSet<ReservationVerification> ReservationVerifications { get; set; }
        DbSet<WhatsAppMessage> WhatsAppMessages { get; set; }
        DbSet<WhatsAppAiInvocation> WhatsAppAiInvocations { get; set; }

        DbSet<WhatsAppQuickReply> WhatsAppQuickReplies { get; set; }

        DbSet<WhatsAppTemplate> WhatsAppTemplates { get; set; }

        DbSet<WhatsAppWebhookEvent> WhatsAppWebhookEvents { get; set; }
        DbSet<WhatsAppRealtimeEvent> WhatsAppRealtimeEvents { get; set; }
        DbSet<DeliveryAppConnection> DeliveryAppConnections { get; set; }
        DbSet<DeliveryAppStore> DeliveryAppStores { get; set; }
        DbSet<DeliveryAppWebhookSubscription> DeliveryAppWebhookSubscriptions { get; set; }
        DbSet<DeliveryAppProductMapping> DeliveryAppProductMappings { get; set; }
        DbSet<ExternalDeliveryOrder> ExternalDeliveryOrders { get; set; }
        DbSet<IntegrationWebhookEvent> IntegrationWebhookEvents { get; set; }
        DbSet<RappiMenuPublication> RappiMenuPublications { get; set; }
        DbSet<RappiAvailabilityState> RappiAvailabilityStates { get; set; }
        DbSet<WompiPaymentIntegration> WompiPaymentIntegrations { get; set; }
        DbSet<WompiPaymentAttempt> WompiPaymentAttempts { get; set; }
        DbSet<StorefrontCheckout> StorefrontCheckouts { get; set; }
        DbSet<StorefrontAnalyticsDaily> StorefrontAnalyticsDaily { get; set; }
        DbSet<WompiProviderTransaction> WompiProviderTransactions { get; set; }
        DbSet<WompiWebhookEvent> WompiWebhookEvents { get; set; }
        DbSet<PaymentNotificationOutboxMessage> PaymentNotificationOutboxMessages { get; set; }

        DbSet<PrintJob> PrintJobs { get; set; }

        DbSet<Customer> Customers { get; set; }
        DbSet<CustomerPhone> CustomerPhones { get; set; }
        DbSet<CustomerMergeHistory> CustomerMergeHistories { get; set; }

        DbSet<StorefrontCustomerAuthChallenge> StorefrontCustomerAuthChallenges { get; set; }

        DbSet<DeliverymanAdvance> DeliverymanAdvances { get; set; }

        DbSet<DeliverymanDayState> DeliverymanDayStates { get; set; }
    DbSet<RefreshToken> RefreshTokens { get; set; }

        DbSet<DeliverymanLocation> DeliverymanLocations { get; set; }

        DbSet<DeliveryDeviceEvent> DeliveryDeviceEvents { get; set; }

        DbSet<DeliveryAuthorizedPlace> DeliveryAuthorizedPlaces { get; set; }

        DbSet<DeliveryStay> DeliveryStays { get; set; }

        DbSet<DisciplinaryNotice> DisciplinaryNotices { get; set; }
        DbSet<DisciplinaryDocument> DisciplinaryDocuments { get; set; }
        DbSet<DisciplinaryCase> DisciplinaryCases { get; set; }
        DbSet<DisciplinarySource> DisciplinarySources { get; set; }
        DbSet<DeliveryCaseAccess> DeliveryCaseAccesses { get; set; }
        DbSet<DeliveryCaseContact> DeliveryCaseContacts { get; set; }
        DbSet<DeliveryTrackingIncident> DeliveryTrackingIncidents { get; set; }

        DbSet<DeliveryTrackingAlert> DeliveryTrackingAlerts { get; set; }

        DbSet<DeliveryIncidentLocationEvidence> DeliveryIncidentLocationEvidence { get; set; }

        DbSet<DeliveryIncidentDeviceEventEvidence> DeliveryIncidentDeviceEventEvidence { get; set; }

        DbSet<DeliveryWorkSession> DeliveryWorkSessions { get; set; }
        DbSet<DeliveryWorkPhone> DeliveryWorkPhones { get; set; }

        DbSet<DeliveryRoute> DeliveryRoutes { get; set; }

        DbSet<DeliveryRouteStop> DeliveryRouteStops { get; set; }

        DbSet<DeliveryRoutingPlan> DeliveryRoutingPlans { get; set; }

        DbSet<DeliveryRouteProposal> DeliveryRouteProposals { get; set; }

        DbSet<DeliveryRouteProposalStop> DeliveryRouteProposalStops { get; set; }

        DbSet<DailyAuditDispatch> DailyAuditDispatches { get; set; }
        DbSet<DailyPromotion> DailyPromotions { get; set; }
        DbSet<DailyPromotionProduct> DailyPromotionProducts { get; set; }
        DbSet<DiscountCode> DiscountCodes { get; set; }
        DbSet<EmailOutboxMessage> EmailOutboxMessages { get; set; }
        DbSet<EntityAuditLog> EntityAuditLogs { get; set; }

        DbSet<Expense> Expenses { get; set; }

        DbSet<ExpenseBankPayment> ExpenseBankPayments { get; set; }

        DbSet<ExpenseCategory> ExpenseCategories { get; set; }

        DbSet<ExpenseDetail> ExpenseDetails { get; set; }

        DbSet<ExpenseHeader> ExpenseHeaders { get; set; }

        DbSet<ExpenseMenuTarget> ExpenseMenuTargets { get; set; }
        DbSet<ExpenseUnitConversion> ExpenseUnitConversions { get; set; }
        DbSet<ProductExpenseRequirement> ProductExpenseRequirements { get; set; }
        DbSet<InventoryBalance> InventoryBalances { get; set; }
        DbSet<InventoryMovement> InventoryMovements { get; set; }
        DbSet<OrderInventoryAllocation> OrderInventoryAllocations { get; set; }
        DbSet<InventoryTransfer> InventoryTransfers { get; set; }
        DbSet<InventoryTransferLine> InventoryTransferLines { get; set; }
        DbSet<InventoryCount> InventoryCounts { get; set; }
        DbSet<InventoryCountLine> InventoryCountLines { get; set; }

        DbSet<LoyaltyCycleStep> LoyaltyCycleSteps { get; set; }

        DbSet<Neighborhood> Neighborhoods { get; set; }

        DbSet<Order> Orders { get; set; }

        DbSet<ReservationDeposit> ReservationDeposits { get; set; }

        DbSet<OrderDetail> OrderDetails { get; set; }

        DbSet<Product> Products { get; set; }
        DbSet<CommercialProfile> CommercialProfiles { get; set; }

        DbSet<ProductCategory> ProductCategories { get; set; }

        DbSet<Supplier> Suppliers { get; set; }

        DbSet<SupplierExpense> SupplierExpenses { get; set; }

        DbSet<User> Users { get; set; }
        DbSet<OperationalReminder> OperationalReminders { get; set; }
        DbSet<OperationalReminderState> OperationalReminderStates { get; set; }
        DbSet<EmployeeLunch> EmployeeLunches { get; set; }
        DbSet<EmployeeLeaveRequest> EmployeeLeaveRequests { get; set; }
        DbSet<EmployeeLeaveAttachment> EmployeeLeaveAttachments { get; set; }

        DbSet<UserDeviceToken> UserDeviceTokens { get; set; }

        /// <summary>Refreshes the parent after handlers that mix tracked writes and ExecuteUpdate.</summary>
        Task<Order?> ReloadOrderForManagementAsync(int orderId, CancellationToken ct = default) =>
            Orders.SingleOrDefaultAsync(o => o.Id == orderId, ct);

        Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
    }
}

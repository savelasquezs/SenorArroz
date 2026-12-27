using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Linq.Expressions;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Entities.Common;
using SenorArroz.Infrastructure.Data.Configurations;

namespace SenorArroz.Infrastructure.Data
{
    public class ApplicationDbContext : DbContext, IApplicationDbContext
    {
        private readonly ICurrentUser? _currentUser;
        private readonly ICurrentTenant? _currentTenant;
        private readonly ITenantExecutionContext? _tenantExecutionContext;

        public ApplicationDbContext(
            DbContextOptions<ApplicationDbContext> options,
            ICurrentUser? currentUser = null,
            ICurrentTenant? currentTenant = null,
            ITenantExecutionContext? tenantExecutionContext = null)
            : base(options)
        {
            _currentUser = currentUser;
            _currentTenant = currentTenant;
            _tenantExecutionContext = tenantExecutionContext;
        }

        public int CurrentTenantIdForFilter => _currentTenant?.HasTenant == true ? _currentTenant.TenantId : 0;
        public bool IsTenantSystemScope => _tenantExecutionContext?.IsSystemScope == true;

        public virtual DbSet<Address> Addresses { get; set; }
        public DbSet<ElectronicInvoiceIntegration> ElectronicInvoiceIntegrations { get; set; }
        public DbSet<ElectronicInvoiceBranding> ElectronicInvoiceBrandings { get; set; }
        public DbSet<CustomerBillingRecipient> CustomerBillingRecipients { get; set; }
        public DbSet<BillingRecipientProfile> BillingRecipientProfiles { get; set; }
        public DbSet<ElectronicInvoiceDocument> ElectronicInvoiceDocuments { get; set; }
        public virtual DbSet<AddressBranch> AddressBranches { get; set; }

        public virtual DbSet<App> Apps { get; set; }

        public virtual DbSet<AppPayment> AppPayments { get; set; }

        public virtual DbSet<Bank> Banks { get; set; }

        public virtual DbSet<BankPayment> BankPayments { get; set; }

        public virtual DbSet<BankTransfer> BankTransfers { get; set; }

        public virtual DbSet<CashRegisterClosure> CashRegisterClosures { get; set; }
        public virtual DbSet<CashClosureBankReconciliation> CashClosureBankReconciliations { get; set; }
        public virtual DbSet<CashClosureInformalLoan> CashClosureInformalLoans { get; set; }
        public virtual DbSet<CashVaultMovement> CashVaultMovements { get; set; }

        public virtual DbSet<BranchInformalLoan> BranchInformalLoans { get; set; }
        public virtual DbSet<BranchInformalLoanPayment> BranchInformalLoanPayments { get; set; }

        public virtual DbSet<BranchInformalLoanExemptOrder> BranchInformalLoanExemptOrders { get; set; }

        public virtual DbSet<Branch> Branches { get; set; }
        public virtual DbSet<Tenant> Tenants { get; set; }
        public virtual DbSet<BranchBusinessHour> BranchBusinessHours { get; set; }

        public virtual DbSet<BranchAiSetting> BranchAiSettings { get; set; }

        public virtual DbSet<BranchPrintSettings> BranchPrintSettings { get; set; }

        public virtual DbSet<BusinessDocument> BusinessDocuments { get; set; }

        public virtual DbSet<WhatsAppBranchSetting> WhatsAppBranchSettings { get; set; }
        public virtual DbSet<WhatsAppBranchAssistance> WhatsAppBranchAssistances { get; set; }

        public virtual DbSet<WhatsAppChannelSetting> WhatsAppChannelSettings { get; set; }

        public virtual DbSet<TenantAiSetting> TenantAiSettings { get; set; }

        public virtual DbSet<WhatsAppCommerceSession> WhatsAppCommerceSessions { get; set; }
        public virtual DbSet<WhatsAppInboxTakenReset> WhatsAppInboxTakenResets { get; set; }
        public virtual DbSet<WhatsAppInboxLabel> WhatsAppInboxLabels { get; set; }
        public virtual DbSet<WhatsAppConversationLabel> WhatsAppConversationLabels { get; set; }
        public virtual DbSet<WhatsAppCommerceSessionToken> WhatsAppCommerceSessionTokens { get; set; }

        public virtual DbSet<WhatsAppFlowExchange> WhatsAppFlowExchanges { get; set; }

        public virtual DbSet<WhatsAppCommerceOutboxMessage> WhatsAppCommerceOutboxMessages { get; set; }
        public virtual DbSet<WhatsAppCommerceEvent> WhatsAppCommerceEvents { get; set; }

        public virtual DbSet<WhatsAppConversation> WhatsAppConversations { get; set; }

        public virtual DbSet<ReservationVerification> ReservationVerifications { get; set; }
        public virtual DbSet<WhatsAppMessage> WhatsAppMessages { get; set; }
        public virtual DbSet<WhatsAppAiInvocation> WhatsAppAiInvocations { get; set; }

        public virtual DbSet<WhatsAppQuickReply> WhatsAppQuickReplies { get; set; }

        public virtual DbSet<WhatsAppTemplate> WhatsAppTemplates { get; set; }

        public virtual DbSet<WhatsAppWebhookEvent> WhatsAppWebhookEvents { get; set; }
        public virtual DbSet<WhatsAppRealtimeEvent> WhatsAppRealtimeEvents { get; set; }
        public virtual DbSet<DeliveryAppConnection> DeliveryAppConnections { get; set; }
        public virtual DbSet<DeliveryAppStore> DeliveryAppStores { get; set; }
        public virtual DbSet<DeliveryAppWebhookSubscription> DeliveryAppWebhookSubscriptions { get; set; }
        public virtual DbSet<DeliveryAppProductMapping> DeliveryAppProductMappings { get; set; }
        public virtual DbSet<ExternalDeliveryOrder> ExternalDeliveryOrders { get; set; }
        public virtual DbSet<IntegrationWebhookEvent> IntegrationWebhookEvents { get; set; }
        public virtual DbSet<RappiMenuPublication> RappiMenuPublications { get; set; }
        public virtual DbSet<RappiAvailabilityState> RappiAvailabilityStates { get; set; }
        public virtual DbSet<WompiPaymentIntegration> WompiPaymentIntegrations { get; set; }
        public virtual DbSet<WompiPaymentAttempt> WompiPaymentAttempts { get; set; }
        public virtual DbSet<StorefrontCheckout> StorefrontCheckouts { get; set; }
        public virtual DbSet<StorefrontAnalyticsDaily> StorefrontAnalyticsDaily { get; set; }
        public virtual DbSet<WompiProviderTransaction> WompiProviderTransactions { get; set; }
        public virtual DbSet<WompiWebhookEvent> WompiWebhookEvents { get; set; }
        public virtual DbSet<PaymentNotificationOutboxMessage> PaymentNotificationOutboxMessages { get; set; }

        public virtual DbSet<KitchenVoiceEvent> KitchenVoiceEvents { get; set; }

        public virtual DbSet<PrintJob> PrintJobs { get; set; }

        public virtual DbSet<Customer> Customers { get; set; }
        public virtual DbSet<CustomerPhone> CustomerPhones { get; set; }
        public virtual DbSet<CustomerMergeHistory> CustomerMergeHistories { get; set; }

        public virtual DbSet<StorefrontCustomerAuthChallenge> StorefrontCustomerAuthChallenges { get; set; }
        public virtual DbSet<StaffMfaAccount> StaffMfaAccounts { get; set; }

        public virtual DbSet<DeliverymanAdvance> DeliverymanAdvances { get; set; }

        public virtual DbSet<DeliverymanDayState> DeliverymanDayStates { get; set; }

        public virtual DbSet<DeliverymanLocation> DeliverymanLocations { get; set; }

        public virtual DbSet<DeliveryDeviceEvent> DeliveryDeviceEvents { get; set; }

        public virtual DbSet<DeliveryAuthorizedPlace> DeliveryAuthorizedPlaces { get; set; }

        public virtual DbSet<DeliveryStay> DeliveryStays { get; set; }

        public virtual DbSet<DisciplinaryNotice> DisciplinaryNotices { get; set; }
        public virtual DbSet<DisciplinaryDocument> DisciplinaryDocuments { get; set; }
        public virtual DbSet<DisciplinaryCase> DisciplinaryCases { get; set; }
        public virtual DbSet<DisciplinarySource> DisciplinarySources { get; set; }
        public virtual DbSet<DeliveryCaseAccess> DeliveryCaseAccesses { get; set; }
        public virtual DbSet<DeliveryCaseContact> DeliveryCaseContacts { get; set; }
        public virtual DbSet<DeliveryTrackingIncident> DeliveryTrackingIncidents { get; set; }

        public virtual DbSet<DeliveryTrackingAlert> DeliveryTrackingAlerts { get; set; }

        public virtual DbSet<DeliveryIncidentLocationEvidence> DeliveryIncidentLocationEvidence { get; set; }

        public virtual DbSet<DeliveryIncidentDeviceEventEvidence> DeliveryIncidentDeviceEventEvidence { get; set; }

        public virtual DbSet<DeliveryWorkSession> DeliveryWorkSessions { get; set; }
        public virtual DbSet<DeliveryWorkPhone> DeliveryWorkPhones { get; set; }

        public virtual DbSet<DeliveryRoute> DeliveryRoutes { get; set; }

        public virtual DbSet<DeliveryRouteStop> DeliveryRouteStops { get; set; }

        public virtual DbSet<DeliveryRoutingPlan> DeliveryRoutingPlans { get; set; }

        public virtual DbSet<DeliveryRouteProposal> DeliveryRouteProposals { get; set; }

        public virtual DbSet<DeliveryRouteProposalStop> DeliveryRouteProposalStops { get; set; }

        public virtual DbSet<DailyAuditDispatch> DailyAuditDispatches { get; set; }
        public virtual DbSet<DailyPromotion> DailyPromotions { get; set; }
        public virtual DbSet<DailyPromotionProduct> DailyPromotionProducts { get; set; }
        public virtual DbSet<DiscountCode> DiscountCodes { get; set; }
        public virtual DbSet<EmailOutboxMessage> EmailOutboxMessages { get; set; }
        public virtual DbSet<EntityAuditLog> EntityAuditLogs { get; set; }

        public virtual DbSet<Expense> Expenses { get; set; }

        public virtual DbSet<ExpenseBankPayment> ExpenseBankPayments { get; set; }

        public virtual DbSet<ExpenseCategory> ExpenseCategories { get; set; }

        public virtual DbSet<ExpenseDetail> ExpenseDetails { get; set; }

        public virtual DbSet<ExpenseHeader> ExpenseHeaders { get; set; }

        public virtual DbSet<ExpenseMenuTarget> ExpenseMenuTargets { get; set; }
        public virtual DbSet<ExpenseUnitConversion> ExpenseUnitConversions { get; set; }
        public virtual DbSet<ProductExpenseRequirement> ProductExpenseRequirements { get; set; }
        public virtual DbSet<InventoryBalance> InventoryBalances { get; set; }
        public virtual DbSet<InventoryMovement> InventoryMovements { get; set; }
        public virtual DbSet<OrderInventoryAllocation> OrderInventoryAllocations { get; set; }
        public virtual DbSet<InventoryTransfer> InventoryTransfers { get; set; }
        public virtual DbSet<InventoryTransferLine> InventoryTransferLines { get; set; }
        public virtual DbSet<InventoryCount> InventoryCounts { get; set; }
        public virtual DbSet<InventoryCountLine> InventoryCountLines { get; set; }

        public virtual DbSet<LoyaltyCycleStep> LoyaltyCycleSteps { get; set; }

        public virtual DbSet<Neighborhood> Neighborhoods { get; set; }

        public virtual DbSet<Order> Orders { get; set; }

        public virtual DbSet<OrderDetail> OrderDetails { get; set; }

        public virtual DbSet<ReservationDeposit> ReservationDeposits { get; set; }

        public virtual DbSet<Product> Products { get; set; }
        public virtual DbSet<CommercialProfile> CommercialProfiles { get; set; }

        public virtual DbSet<ProductCategory> ProductCategories { get; set; }

        public virtual DbSet<Supplier> Suppliers { get; set; }

        public virtual DbSet<SupplierExpense> SupplierExpenses { get; set; }

        public virtual DbSet<User> Users { get; set; }
        public virtual DbSet<OperationalReminder> OperationalReminders { get; set; }
        public virtual DbSet<OperationalReminderState> OperationalReminderStates { get; set; }
        public virtual DbSet<EmployeeLunch> EmployeeLunches { get; set; }
        public virtual DbSet<EmployeeLeaveRequest> EmployeeLeaveRequests { get; set; }
        public virtual DbSet<EmployeeLeaveAttachment> EmployeeLeaveAttachments { get; set; }

        public virtual DbSet<UserDeviceToken> UserDeviceTokens { get; set; }

        public virtual DbSet<RefreshToken> RefreshTokens { get; set; }
        public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(new BranchConfiguration());
            modelBuilder.ApplyConfiguration(new TenantConfiguration());
            modelBuilder.ApplyConfiguration(new ElectronicInvoiceIntegrationConfiguration());
            modelBuilder.ApplyConfiguration(new ElectronicInvoiceBrandingConfiguration());
            modelBuilder.ApplyConfiguration(new CustomerBillingRecipientConfiguration());
            modelBuilder.ApplyConfiguration(new BillingRecipientProfileConfiguration());
            modelBuilder.ApplyConfiguration(new ElectronicInvoiceDocumentConfiguration());
            modelBuilder.ApplyConfiguration(new BranchBusinessHourConfiguration());
            modelBuilder.ApplyConfiguration(new BranchAiSettingConfiguration());
            modelBuilder.ApplyConfiguration(new BranchPrintSettingsConfiguration());
            modelBuilder.ApplyConfiguration(new BusinessDocumentConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppBranchSettingConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppBranchAssistanceConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppChannelSettingConfiguration());
            modelBuilder.ApplyConfiguration(new TenantAiSettingConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppCommerceSessionConfiguration());
            modelBuilder.Entity<ReservationVerification>(entity =>
            {
                entity.ToTable("reservation_verification");
                entity.HasKey(x => x.OrderId);
                entity.Property(x => x.OrderId).HasColumnName("order_id").ValueGeneratedNever();
                entity.Property(x => x.TenantId).HasColumnName("tenant_id");
                entity.Property(x => x.Revision).HasColumnName("revision");
                entity.Property(x => x.Status).HasColumnName("status");
                entity.Property(x => x.OutboundMessageId).HasColumnName("outbound_message_id");
                entity.Property(x => x.RespondedAt).HasColumnName("responded_at");
                entity.Property(x => x.VerifiedByUserId).HasColumnName("verified_by_user_id");
                entity.HasOne(x => x.OutboundMessage).WithMany()
                    .HasForeignKey(x => x.OutboundMessageId).OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<WhatsAppInboxTakenReset>(builder =>
            {
                builder.ToTable("whatsapp_inbox_taken_reset");
                builder.Property(x => x.Id).HasColumnName("id");
                builder.Property(x => x.ScopeBranchId).HasColumnName("scope_branch_id");
                builder.Property(x => x.ClearedBefore).HasColumnName("cleared_before");
                builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
                builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
                builder.HasIndex(x => new { x.TenantId, x.ScopeBranchId }).IsUnique();
            });
            modelBuilder.ApplyConfiguration(new WhatsAppCommerceSessionTokenConfiguration());
            modelBuilder.Entity<WhatsAppInboxLabel>(builder =>
            {
                builder.ToTable("whatsapp_inbox_label");
                builder.Property(x => x.Id).HasColumnName("id");
                builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(40).IsRequired();
                builder.Property(x => x.NormalizedName).HasColumnName("normalized_name").HasMaxLength(40).IsRequired();
                builder.Property(x => x.Color).HasColumnName("color").HasMaxLength(12).IsRequired();
                builder.HasIndex(x => new { x.TenantId, x.NormalizedName }).IsUnique()
                    .HasDatabaseName("ux_whatsapp_inbox_label_name");
            });
            modelBuilder.Entity<WhatsAppConversationLabel>(builder =>
            {
                builder.ToTable("whatsapp_conversation_label");
                builder.HasKey(x => new { x.TenantId, x.ConversationId, x.LabelId });
                builder.Property(x => x.ConversationId).HasColumnName("conversation_id");
                builder.Property(x => x.LabelId).HasColumnName("label_id");
                builder.HasIndex(x => new { x.TenantId, x.LabelId, x.ConversationId });
            });
            modelBuilder.ApplyConfiguration(new WhatsAppFlowExchangeConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppCommerceOutboxMessageConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppCommerceEventConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppConversationConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppMessageConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppAiInvocationConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppQuickReplyConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppTemplateConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppWebhookEventConfiguration());
            modelBuilder.ApplyConfiguration(new WhatsAppRealtimeEventConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryAppConnectionConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryAppStoreConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryAppWebhookSubscriptionConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryAppProductMappingConfiguration());
            modelBuilder.ApplyConfiguration(new ExternalDeliveryOrderConfiguration());
            modelBuilder.ApplyConfiguration(new IntegrationWebhookEventConfiguration());
            modelBuilder.ApplyConfiguration(new RappiMenuPublicationConfiguration());
            modelBuilder.ApplyConfiguration(new RappiAvailabilityStateConfiguration());
            modelBuilder.ApplyConfiguration(new WompiPaymentIntegrationConfiguration());
            modelBuilder.ApplyConfiguration(new WompiPaymentAttemptConfiguration());
            modelBuilder.ApplyConfiguration(new StorefrontCheckoutConfiguration());
            modelBuilder.ApplyConfiguration(new StorefrontAnalyticsDailyConfiguration());
            modelBuilder.ApplyConfiguration(new WompiProviderTransactionConfiguration());
            modelBuilder.ApplyConfiguration(new WompiWebhookEventConfiguration());
            modelBuilder.ApplyConfiguration(new PaymentNotificationOutboxMessageConfiguration());
            modelBuilder.ApplyConfiguration(new KitchenVoiceEventConfiguration());
            modelBuilder.ApplyConfiguration(new PrintJobConfiguration());
            modelBuilder.ApplyConfiguration(new UserConfiguration());
            modelBuilder.Entity<StaffMfaAccount>(entity =>
            {
                entity.ToTable("staff_mfa_account");
                entity.Property(x => x.Id).HasColumnName("id");
                entity.Property(x => x.UserId).HasColumnName("user_id");
                entity.Property(x => x.TenantId).HasColumnName("tenant_id");
                entity.Property(x => x.StateJson).HasColumnName("state_json");
                entity.Property(x => x.SessionPasswordMarker).HasColumnName("session_password_marker");
                entity.Property(x => x.WebSessionId).HasColumnName("web_session_id");
                entity.Property(x => x.WebStartedAt).HasColumnName("web_started_at");
                entity.Property(x => x.WebSeenAt).HasColumnName("web_seen_at");
                entity.Property(x => x.DeliverySessionId).HasColumnName("delivery_session_id");
                entity.Property(x => x.DeliveryStartedAt).HasColumnName("delivery_started_at");
                entity.Property(x => x.DeliverySeenAt).HasColumnName("delivery_seen_at");
                entity.Property(x => x.CreatedAt).HasColumnName("created_at");
                entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                entity.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
                entity.HasOne<User>().WithMany().HasForeignKey(x => new { x.TenantId, x.UserId })
                    .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.ApplyConfiguration(new OperationalReminderConfiguration());
            modelBuilder.ApplyConfiguration(new OperationalReminderStateConfiguration());
            modelBuilder.ApplyConfiguration(new EmployeeLunchConfiguration());
            modelBuilder.ApplyConfiguration(new EmployeeLeaveRequestConfiguration());
            modelBuilder.ApplyConfiguration(new EmployeeLeaveAttachmentConfiguration());
            modelBuilder.ApplyConfiguration(new CustomerConfiguration());
            modelBuilder.ApplyConfiguration(new CustomerPhoneConfiguration());
            modelBuilder.ApplyConfiguration(new CustomerMergeHistoryConfiguration());
            modelBuilder.ApplyConfiguration(new StorefrontCustomerAuthChallengeConfiguration());
            modelBuilder.ApplyConfiguration(new NeighborhoodConfiguration());
            modelBuilder.ApplyConfiguration(new AddressConfiguration());
            modelBuilder.ApplyConfiguration(new AddressBranchConfiguration());
            modelBuilder.ApplyConfiguration(new ProductCategoryConfiguration());
            modelBuilder.ApplyConfiguration(new ProductConfiguration());
            modelBuilder.ApplyConfiguration(new CommercialProfileConfiguration());
            modelBuilder.ApplyConfiguration(new LoyaltyCycleStepConfiguration());
            modelBuilder.ApplyConfiguration(new OrderConfiguration());
            modelBuilder.ApplyConfiguration(new OrderDetailConfiguration());
            modelBuilder.ApplyConfiguration(new BankConfiguration());
            modelBuilder.ApplyConfiguration(new AppConfiguration());
            modelBuilder.ApplyConfiguration(new AppPaymentConfiguration());
            modelBuilder.ApplyConfiguration(new BankPaymentConfiguration());
            modelBuilder.ApplyConfiguration(new BankTransferConfiguration());
            modelBuilder.ApplyConfiguration(new CashRegisterClosureConfiguration());
            modelBuilder.ApplyConfiguration(new CashClosureBankReconciliationConfiguration());
            modelBuilder.ApplyConfiguration(new CashClosureInformalLoanConfiguration());
            modelBuilder.ApplyConfiguration(new CashVaultMovementConfiguration());
            modelBuilder.ApplyConfiguration(new BranchInformalLoanConfiguration());
            modelBuilder.ApplyConfiguration(new BranchInformalLoanPaymentConfiguration());
            modelBuilder.ApplyConfiguration(new BranchInformalLoanExemptOrderConfiguration());
            modelBuilder.ApplyConfiguration(new DeliverymanAdvanceConfiguration());
            modelBuilder.ApplyConfiguration(new DeliverymanDayStateConfiguration());
            modelBuilder.ApplyConfiguration(new DeliverymanLocationConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryDeviceEventConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryAuthorizedPlaceConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryStayConfiguration());
            modelBuilder.Entity<DisciplinaryCase>(b =>
            {
                b.ToTable("disciplinary_case");
                b.HasKey(x => x.Id);
                b.HasAlternateKey(x => new { x.TenantId, x.Id });
                b.Property(x => x.Id).HasColumnName("id");
                b.Property(x => x.UserId).HasColumnName("user_id");
                b.Property(x => x.BranchId).HasColumnName("branch_id");
                b.Property(x => x.Employee).HasColumnName("employee");
                b.Property(x => x.State).HasColumnName("state");
                b.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
                b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                b.Property(x => x.Content).HasColumnName("content").HasColumnType("jsonb");
                b.Property(x => x.Summary).HasColumnName("summary").ValueGeneratedOnAddOrUpdate();
                b.Property(x => x.DueAt).HasColumnName("due_at");
            });
            modelBuilder.Entity<DisciplinaryNotice>(b =>
            {
                b.ToTable("disciplinary_notice");
                b.HasKey(x=>x.Id);
                b.HasOne<DisciplinaryDocument>().WithMany().HasForeignKey(x=>new { x.TenantId,x.CaseId,x.DocumentId })
                    .HasPrincipalKey(x=>new { x.TenantId,x.CaseId,x.Id }).OnDelete(DeleteBehavior.Restrict);
                b.Property(x=>x.Id).HasColumnName("id");
                b.Property(x=>x.CaseId).HasColumnName("case_id");
                b.Property(x=>x.DocumentId).HasColumnName("document_id");
                b.Property(x=>x.UserId).HasColumnName("user_id");
                b.Property(x=>x.PhoneTag).HasColumnName("phone_tag");
                b.Property(x=>x.Status).HasColumnName("status");
                b.Property(x=>x.CreatedAt).HasColumnName("created_at");
                b.Property(x=>x.ExpiresAt).HasColumnName("expires_at");
                b.Property(x=>x.NextAttempt).HasColumnName("next_attempt");
                b.Property(x=>x.RevokedAt).HasColumnName("revoked_at");
                b.Property(x=>x.AccessedAt).HasColumnName("accessed_at");
                b.Property(x=>x.MessageId).HasColumnName("message_id");
                b.Property(x=>x.Challenge).HasColumnName("challenge");
                b.Property(x=>x.SentAt).HasColumnName("sent_at");
                b.Property(x=>x.CodeUntil).HasColumnName("code_until");
                b.Property(x=>x.Attempts).HasColumnName("attempts");
                b.Property(x=>x.Sends).HasColumnName("sends");
                b.Property(x=>x.Revision).HasColumnName("revision").IsConcurrencyToken();
            });
            modelBuilder.Entity<DisciplinaryDocument>(b =>
            {
                b.ToTable("disciplinary_document");
                b.HasKey(x => x.Id);
                b.Property(x => x.Id).HasColumnName("id");
                b.Property(x => x.CaseId).HasColumnName("case_id");
                b.Property(x => x.Pdf).HasColumnName("pdf");
                b.HasOne<DisciplinaryCase>().WithMany().HasForeignKey(x => new { x.TenantId,x.CaseId })
                    .HasPrincipalKey(x => new { x.TenantId,x.Id }).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<DisciplinarySource>(b =>
            {
                b.ToTable("disciplinary_source");
                b.HasKey(x => new { x.TenantId, x.IncidentId });
                b.Property(x => x.IncidentId).HasColumnName("incident_id");
                b.Property(x => x.CaseId).HasColumnName("case_id");
                b.Property(x => x.Snapshot).HasColumnName("snapshot").HasColumnType("jsonb");
                b.HasOne<DisciplinaryCase>().WithMany().HasForeignKey(x => new { x.TenantId, x.CaseId })
                    .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<DeliveryCaseContact>(b =>
            {
                b.ToTable("delivery_case_contact");
                b.HasKey(x => new { x.TenantId, x.UserId });
                b.Property(x => x.UserId).HasColumnName("user_id");
                b.Property(x => x.PhoneTag).HasColumnName("phone_tag");
                b.Property(x => x.VerifiedAt).HasColumnName("verified_at");
                b.Property(x => x.Challenge).HasColumnName("challenge");
                b.Property(x => x.SentAt).HasColumnName("sent_at");
                b.Property(x => x.Attempts).HasColumnName("attempts");
                b.Property(x => x.Sends).HasColumnName("sends");
                b.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            });
            modelBuilder.Entity<DeliveryCaseAccess>(b =>
            {
                b.ToTable("delivery_case_access");
                b.HasKey(x => x.Id);
                b.Property(x => x.Id).HasColumnName("id");
                b.Property(x => x.TenantId).HasColumnName("tenant_id");
                b.Property(x => x.IncidentId).HasColumnName("incident_id");
                b.Property(x => x.BranchId).HasColumnName("branch_id");
                b.Property(x => x.DeliverymanId).HasColumnName("deliveryman_id");
                b.Property(x => x.ReferredAt).HasColumnName("referred_at");
                b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
                b.Property(x => x.RevokedAt).HasColumnName("revoked_at");
                b.Property(x => x.ReadAt).HasColumnName("read_at");
                b.Property(x => x.LastAccessAt).HasColumnName("last_access_at");
                b.Property(x => x.Views).HasColumnName("views");
                b.Property(x => x.PhoneTag).HasColumnName("phone_tag");
                b.Property(x => x.Challenge).HasColumnName("challenge");
                b.Property(x => x.CodeUntil).HasColumnName("code_until");
                b.Property(x => x.SentAt).HasColumnName("sent_at");
                b.Property(x => x.Attempts).HasColumnName("attempts");
                b.Property(x => x.Sends).HasColumnName("sends");
                b.Property(x => x.State).HasColumnName("state");
                b.Property(x => x.Retries).HasColumnName("retries");
                b.Property(x => x.NextAttempt).HasColumnName("next_attempt");
                b.Property(x => x.MessageId).HasColumnName("message_id");
                b.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
                b.HasOne(x => x.Incident).WithMany().HasForeignKey(x => x.IncidentId).OnDelete(DeleteBehavior.Cascade);
                b.HasIndex(x => new { x.TenantId, x.IncidentId }).IsUnique().HasFilter("revoked_at IS NULL");
            });
            modelBuilder.ApplyConfiguration(new DeliveryTrackingIncidentConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryTrackingAlertConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryIncidentLocationEvidenceConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryIncidentDeviceEventEvidenceConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryWorkSessionConfiguration());
            modelBuilder.Entity<DeliveryWorkPhone>(builder =>
            {
                builder.ToTable("delivery_work_phone");
                builder.Property(x => x.Id).HasColumnName("id");
                builder.Property(x => x.BranchId).HasColumnName("branch_id");
                builder.Property(x => x.Phone).HasColumnName("phone").HasMaxLength(15).IsRequired();
                builder.Property(x => x.DeviceInstallationId).HasColumnName("device_installation_id").HasMaxLength(64).IsRequired().IsConcurrencyToken();
                builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
                builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
                builder.HasIndex(x => new { x.TenantId, x.Phone }).IsUnique().HasDatabaseName("ux_delivery_work_phone_number");
                builder.HasIndex(x => new { x.TenantId, x.DeviceInstallationId }).IsUnique().HasDatabaseName("ux_delivery_work_phone_device");
                builder.HasOne<Branch>().WithMany()
                    .HasForeignKey(x => new { x.TenantId, x.BranchId })
                    .HasPrincipalKey(x => new { x.TenantId, x.Id })
                    .OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.ApplyConfiguration(new DeliveryRouteConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryRouteStopConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryRoutingPlanConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryRouteProposalConfiguration());
            modelBuilder.ApplyConfiguration(new DeliveryRouteProposalStopConfiguration());
            modelBuilder.ApplyConfiguration(new DailyAuditDispatchConfiguration());
            modelBuilder.ApplyConfiguration(new DailyPromotionConfiguration());
            modelBuilder.ApplyConfiguration(new DailyPromotionProductConfiguration());
            modelBuilder.ApplyConfiguration(new DiscountCodeConfiguration());
            modelBuilder.ApplyConfiguration(new EmailOutboxMessageConfiguration());
            modelBuilder.ApplyConfiguration(new EntityAuditLogConfiguration());
            modelBuilder.ApplyConfiguration(new SupplierConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseCategoryConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseHeaderConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseDetailConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseMenuTargetConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseBankPaymentConfiguration());
            modelBuilder.ApplyConfiguration(new ExpenseUnitConversionConfiguration());
            modelBuilder.ApplyConfiguration(new ProductExpenseRequirementConfiguration());
            modelBuilder.ApplyConfiguration(new InventoryBalanceConfiguration());
            modelBuilder.ApplyConfiguration(new InventoryMovementConfiguration());
            modelBuilder.ApplyConfiguration(new OrderInventoryAllocationConfiguration());
            modelBuilder.ApplyConfiguration(new InventoryTransferConfiguration());
            modelBuilder.ApplyConfiguration(new InventoryTransferLineConfiguration());
            modelBuilder.ApplyConfiguration(new InventoryCountConfiguration());
            modelBuilder.ApplyConfiguration(new InventoryCountLineConfiguration());
            modelBuilder.ApplyConfiguration(new SupplierExpenseConfiguration());
            modelBuilder.ApplyConfiguration(new ReservationDepositConfiguration());
            modelBuilder.ApplyConfiguration(new RefreshTokenConfiguration());
            modelBuilder.ApplyConfiguration(new PasswordResetTokenConfiguration());
            modelBuilder.ApplyConfiguration(new UserDeviceTokenConfiguration());

            BankReconciliationConfiguration.Apply(modelBuilder);
            ApplyTenantOwnership(modelBuilder);

            base.OnModelCreating(modelBuilder);
        }
        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            ApplyAndValidateTenantOwnership();
            StampOrderManagementVersions();
            ConvertDateTimesToUtc();
            await ApplyAuditSessionContextAsync(cancellationToken);
            return await base.SaveChangesAsync(cancellationToken);
        }

        public override int SaveChanges()
        {
            ApplyAndValidateTenantOwnership();
            StampOrderManagementVersions();
            ConvertDateTimesToUtc();
            ApplyAuditSessionContext();
            return base.SaveChanges();
        }

        private async Task ApplyAuditSessionContextAsync(CancellationToken cancellationToken)
        {
            if (!Database.IsNpgsql())
                return;

            var userId = _currentUser?.Id > 0 ? _currentUser.Id.ToString() : string.Empty;
            var branchId = _currentUser?.BranchId > 0 ? _currentUser.BranchId.ToString() : string.Empty;

            await Database.ExecuteSqlRawAsync("select set_config('app.current_user_id', {0}, true);", [userId], cancellationToken);
            await Database.ExecuteSqlRawAsync("select set_config('app.current_user_name', {0}, true);", [string.Empty], cancellationToken);
            await Database.ExecuteSqlRawAsync("select set_config('app.current_branch_id', {0}, true);", [branchId], cancellationToken);
        }

        private void ApplyAuditSessionContext()
        {
            if (!Database.IsNpgsql())
                return;

            var userId = _currentUser?.Id > 0 ? _currentUser.Id.ToString() : string.Empty;
            var branchId = _currentUser?.BranchId > 0 ? _currentUser.BranchId.ToString() : string.Empty;

            Database.ExecuteSqlRaw("select set_config('app.current_user_id', {0}, true);", userId);
            Database.ExecuteSqlRaw("select set_config('app.current_user_name', {0}, true);", string.Empty);
            Database.ExecuteSqlRaw("select set_config('app.current_branch_id', {0}, true);", branchId);
        }

        public async Task<Order?> ReloadOrderForManagementAsync(int orderId, CancellationToken ct = default)
        {
            var tracked = Orders.Local.FirstOrDefault(o => o.Id == orderId);
            if (tracked is not null) await Entry(tracked).ReloadAsync(ct);
            return await Orders.SingleOrDefaultAsync(o => o.Id == orderId, ct);
        }

        private void StampOrderManagementVersions()
        {
            foreach (var entry in ChangeTracker.Entries<Order>())
            {
                if (entry.State == EntityState.Added)
                {
                    entry.Entity.OriginBranchId ??= entry.Entity.BranchId;
                    entry.Entity.ManagementVersion = Math.Max(1, entry.Entity.ManagementVersion);
                }
                else if (entry.State == EntityState.Modified)
                {
                    var origin = entry.Property(o => o.OriginBranchId);
                    if (!Equals(origin.OriginalValue, origin.CurrentValue))
                        throw new InvalidOperationException("No se puede cambiar la sucursal de origen del pedido.");
                    var version = entry.Property(o => o.ManagementVersion);
                    version.CurrentValue = checked(version.OriginalValue + 1);
                }
            }
        }

        private void ConvertDateTimesToUtc()
        {
            var entries = ChangeTracker.Entries()
                .Where(e => e.State == EntityState.Added || e.State == EntityState.Modified);

            foreach (var entry in entries)
            {
                foreach (var property in entry.Properties)
                {
                    // Skip CreatedAt and UpdatedAt as they are handled by database triggers
                    if (property.Metadata.Name == "CreatedAt" || property.Metadata.Name == "UpdatedAt")
                        continue;

                    if (property.CurrentValue is DateTime dateTime && dateTime.Kind != DateTimeKind.Utc)
                    {
                        property.CurrentValue = DateTime.SpecifyKind(dateTime, DateTimeKind.Utc);
                    }
                }
            }
        }

        private void ApplyTenantOwnership(ModelBuilder modelBuilder)
        {
            foreach (var entityType in modelBuilder.Model.GetEntityTypes()
                         .Where(x => typeof(ITenantOwned).IsAssignableFrom(x.ClrType)))
            {
                var builder = modelBuilder.Entity(entityType.ClrType);
                builder.Property<int>(nameof(ITenantOwned.TenantId))
                    .HasColumnName("tenant_id")
                    .IsRequired()
                    .ValueGeneratedNever()
                    .IsConcurrencyToken();
                builder.HasIndex(nameof(ITenantOwned.TenantId));

                var entity = Expression.Parameter(entityType.ClrType, "entity");
                var tenantId = Expression.Property(entity, nameof(ITenantOwned.TenantId));
                var context = Expression.Constant(this);
                var systemScope = Expression.Property(context, nameof(IsTenantSystemScope));
                var currentTenantId = Expression.Property(context, nameof(CurrentTenantIdForFilter));
                var hasTenant = Expression.GreaterThan(currentTenantId, Expression.Constant(0));
                var belongsToTenant = Expression.Equal(tenantId, currentTenantId);
                var body = Expression.OrElse(systemScope, Expression.AndAlso(hasTenant, belongsToTenant));

                builder.HasQueryFilter(Expression.Lambda(body, entity));
            }
        }

        private void ApplyAndValidateTenantOwnership()
        {
            var entries = ChangeTracker.Entries<ITenantOwned>()
                .Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);

            foreach (var entry in entries)
            {
                var tenantId = entry.Entity.TenantId;

                if (entry.State == EntityState.Added)
                {
                    if (tenantId == 0 && !IsTenantSystemScope && CurrentTenantIdForFilter > 0)
                    {
                        var tenantProperty = entry.Property(x => x.TenantId);
                        tenantProperty.CurrentValue = CurrentTenantIdForFilter;
                        tenantProperty.IsTemporary = false;
                        tenantId = CurrentTenantIdForFilter;
                    }

                    if (tenantId <= 0)
                        throw new InvalidOperationException($"{entry.Metadata.ClrType.Name} requiere un TenantId explícito.");
                }
                else
                {
                    var tenantProperty = entry.Property(x => x.TenantId);
                    if (tenantProperty.IsModified && !Equals(tenantProperty.OriginalValue, tenantProperty.CurrentValue))
                        throw new InvalidOperationException("No se puede cambiar el tenant de una entidad existente.");
                }

                if (!IsTenantSystemScope)
                {
                    if (CurrentTenantIdForFilter <= 0)
                        throw new InvalidOperationException("No existe un tenant operativo para la escritura.");

                    if (tenantId != CurrentTenantIdForFilter)
                        throw new InvalidOperationException("La operación intenta escribir datos de otro tenant.");
                }
            }

            ChangeTracker.DetectChanges();
        }
    }
}

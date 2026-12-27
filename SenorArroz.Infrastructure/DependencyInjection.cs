using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Domain.Interfaces.Services;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;
using SenorArroz.Infrastructure.Services;
using SenorArroz.Infrastructure.Storage;
using SenorArroz.Infrastructure.WhatsApp;
using SenorArroz.Infrastructure.Integrations;
using Microsoft.Extensions.Hosting;
using MediatR;
using SenorArroz.Application.Features.Customers.Queries;

namespace SenorArroz.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructureServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DeliveryRouteOptions>(configuration.GetSection(DeliveryRouteOptions.SectionName));
        services.Configure<DeliveryRoutingOptions>(configuration.GetSection(DeliveryRoutingOptions.SectionName));
        services.Configure<GoogleMapsRouteOptions>(configuration.GetSection(GoogleMapsRouteOptions.SectionName));
        services.PostConfigure<GoogleMapsRouteOptions>(options =>
        {
            options.GeocodingApiKey = FirstNonEmpty(
                configuration["GOOGLE_MAPS_GEOCODING_API_KEY"],
                options.GeocodingApiKey);
            options.RoutesApiKey = FirstNonEmpty(
                configuration["GOOGLE_MAPS_ROUTES_API_KEY"],
                options.RoutesApiKey);
        });
        services.Configure<ApiPublicOptions>(configuration.GetSection(ApiPublicOptions.SectionName));
        services.AddOptions<RappiOptions>().Bind(configuration.GetSection(RappiOptions.SectionName))
            .Validate(options => options.HasValidEnvironmentConfiguration(),
                "Configura un ambiente Rappi válido con URLs de Colombia y habilitación productiva explícita.")
            .ValidateOnStart();
        services.Configure<BrandingOptions>(configuration.GetSection(BrandingOptions.SectionName));
        services.Configure<DeliveryPayrollOptions>(configuration.GetSection(DeliveryPayrollOptions.SectionName));
        services.Configure<FirebaseStorageOptions>(configuration.GetSection(FirebaseStorageOptions.SectionName));
        services.Configure<WhatsAppCloudOptions>(configuration.GetSection(WhatsAppCloudOptions.SectionName));
        services.Configure<WhatsAppAiOrchestratorOptions>(configuration.GetSection(WhatsAppAiOrchestratorOptions.SectionName));
        services.Configure<WhatsAppAiPricingOptions>(configuration.GetSection(WhatsAppAiPricingOptions.SectionName));
        services.Configure<MetaConversionsOptions>(configuration.GetSection(MetaConversionsOptions.SectionName));
        services.Configure<WhatsAppFlowOptions>(configuration.GetSection(WhatsAppFlowOptions.SectionName));
        services.PostConfigure<WhatsAppFlowOptions>(options =>
        {
            options.PrivateKey = FirstNonEmpty(configuration["WHATSAPP_FLOW_PRIVATE_KEY"], options.PrivateKey) ?? string.Empty;
            options.PrivateKeyPassphrase = FirstNonEmpty(configuration["WHATSAPP_FLOW_PRIVATE_KEY_PASSPHRASE"], options.PrivateKeyPassphrase) ?? string.Empty;
        });
        services.PostConfigure<WhatsAppCloudOptions>(options =>
        {
            options.AccessToken = FirstNonEmpty(configuration["WHATSAPP_TOKEN"], options.AccessToken);
            options.BusinessAccountId = FirstNonEmpty(configuration["WHATSAPP_BUSINESS_ACCOUNT_ID"], options.BusinessAccountId);
            options.PhoneNumberId = FirstNonEmpty(configuration["WHATSAPP_PHONE_NUMBER_ID"], options.PhoneNumberId);
            options.GraphApiVersion = FirstNonEmpty(configuration["GRAPH_API_VERSION"], options.GraphApiVersion) ?? options.GraphApiVersion;
        });
        services.PostConfigure<MetaConversionsOptions>(options =>
        {
            options.PixelId = FirstNonEmpty(configuration["META_PIXEL_ID"], options.PixelId) ?? string.Empty;
            options.AccessToken = FirstNonEmpty(configuration["META_CAPI_ACCESS_TOKEN"], options.AccessToken) ?? string.Empty;
            options.GraphApiVersion = FirstNonEmpty(configuration["META_GRAPH_API_VERSION"], options.GraphApiVersion) ?? "v25.0";
            options.EventSourceUrl = FirstNonEmpty(configuration["META_EVENT_SOURCE_URL"], options.EventSourceUrl) ?? "https://senorarroz.com";
            options.TestEventCode = FirstNonEmpty(configuration["META_CAPI_TEST_EVENT_CODE"], options.TestEventCode);
        });
        services.AddSingleton<IFirebaseGcsStorage, FirebaseGcsStorageService>();
        services.AddScoped<IBusinessDocumentStorage, BusinessDocumentStorage>();
        services.AddScoped<SenorArroz.Application.Features.EmployeeLeaves.IEmployeeLeaveStorage, EmployeeLeaveStorage>();
        services.AddScoped<DisciplinaryStorage>();
        services.AddSingleton<IBlogPublishingConfiguration, BlogPublishingConfiguration>();
        services.AddHttpClient<INotionBlogClient, NotionBlogClient>(client => client.Timeout = TimeSpan.FromSeconds(20));

        // FCM Push Notifications
        services.AddHttpClient<FcmPushService>();
        services.AddScoped<IFcmPushService, FcmPushService>();

        services.Configure<ReminderDocumentationOptions>(configuration.GetSection("ReminderDocumentation"));
        services.AddHttpClient<SenorArroz.Application.Features.OperationalChecklist.IReminderDocumentationSync, ReminderDocumentationSync>(
            client => client.Timeout = TimeSpan.FromSeconds(10));

        // Database
        services.AddSingleton<StorefrontMetaAttributionInterceptor>();
        services.AddSingleton<TenantDbCommandInterceptor>();
        services.AddSingleton<TenantDbConnectionInterceptor>();
        services.AddDbContextFactory<ApplicationDbContext>((provider, options) =>
            options.UseNpgsql(configuration.GetConnectionString("DefaultConnection"))
                .AddInterceptors(
                    provider.GetRequiredService<TenantDbConnectionInterceptor>(),
                    provider.GetRequiredService<TenantDbCommandInterceptor>(),
                    provider.GetRequiredService<StorefrontMetaAttributionInterceptor>()), ServiceLifetime.Scoped);

        services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<IDeliveryAutoCompletionRouteLock, PostgresDeliveryAutoCompletionRouteLock>();
        services.AddScoped<IWompiPaymentAttemptLock, PostgresWompiPaymentAttemptLock>();

        services.AddScoped<IPrintQueueService, PrintQueueService>();

        services.AddHttpClient<GoogleRoutesDrivingMetricsService>();
        services.Configure<GoogleContactsOptions>(configuration.GetSection("GoogleContacts"));
        if (configuration.GetValue<bool>("GoogleContacts:Enabled"))
        {
            services.AddHttpClient<GoogleContactsClient>()
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddScoped<GoogleContactsExport>();
            services.AddHostedService<GoogleContactsWorker>();
        }
        services.AddScoped<IGoogleRoutesDrivingMetricsService>(sp => sp.GetRequiredService<GoogleRoutesDrivingMetricsService>());
        services.AddScoped<IDeliveryRouteWorkflowService, DeliveryRouteWorkflowService>();
        services.AddSingleton<IRoutingCostMatrixProvider, ApproximateRoutingCostMatrixProvider>();
        services.AddSingleton<IDeliveryRouteOptimizer, OrToolsDeliveryRouteOptimizer>();
        services.AddHttpClient<IWhatsAppCloudClient, WhatsAppCloudClient>();
        services.AddSingleton<IWhatsAppFlowCrypto, WhatsAppFlowCrypto>();
        services.AddSingleton<IIntegrationSecretProtector, IntegrationSecretProtector>();
        services.AddHttpClient<IElectronicInvoiceProvider, PlemsiInvoiceProvider>(client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<IElectronicInvoiceService, ElectronicInvoiceService>();
        services.AddHostedService<ElectronicInvoiceWorker>();
        services.AddHttpClient<IWompiPaymentService, WompiPaymentService>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<MetaConversionsClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<MetaWebsiteConversionsClient>(client => client.Timeout = TimeSpan.FromSeconds(8));
        services.AddHttpClient<IRappiDeliveryProvider, RappiDeliveryProvider>(client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddScoped<IRappiOrderProcessor, RappiOrderProcessor>();
        services.AddScoped<IExternalDeliveryStatusSyncService, ExternalDeliveryStatusSyncService>();
        services.AddHttpClient<OpenAiProvider>();
        services.AddHttpClient<GeminiProvider>();
        services.AddScoped<IAiProvider>(sp => sp.GetRequiredService<OpenAiProvider>());
        services.AddScoped<IAiProvider>(sp => sp.GetRequiredService<GeminiProvider>());
        services.AddScoped<IAiProviderResolver, AiProviderResolver>();
        services.AddSingleton<IAiApiKeyProvider, EnvironmentAiApiKeyProvider>();
        services.AddScoped<IAiChatProvider>(sp => sp.GetRequiredService<OpenAiProvider>());
        services.AddScoped<IAiChatProvider>(sp => sp.GetRequiredService<GeminiProvider>());
        services.AddScoped<IAiChatProviderResolver, AiChatProviderResolver>();
        services.AddScoped<RegisteredNeighborhoodResolver>();
        services.AddHttpClient<GoogleAddressGeocoder>();
        services.AddScoped<CustomerAddressResolutionService>();
        services.AddScoped<IWhatsAppSimpleOrderStateService, WhatsAppSimpleOrderStateService>();
        services.AddScoped<IAgentTool, ApplyOrderActionAgentTool>();
        services.AddScoped<IAgentTool, SendProductDetailsAgentTool>();
        services.AddScoped<IAgentTool, SendMenuAgentTool>();
        services.AddScoped<RequestHumanAssistanceAgentTool>();
        services.AddScoped<IAgentTool>(sp => sp.GetRequiredService<RequestHumanAssistanceAgentTool>());
        services.AddScoped<IAgentTool, ResolveAndCreateCustomerAddressAgentTool>();
        services.AddScoped<IAgentTool, CreateCustomerAgentTool>();
        services.AddScoped<IAgentTool, SetOrderFulfillmentAgentTool>();
        services.AddScoped<IWhatsAppAiMessageClaimer, WhatsAppAiMessageClaimer>();

        // Repositories
        services.AddScoped<IBranchRepository, BranchRepository>();
        services.AddScoped<IBusinessDocumentRepository, BusinessDocumentRepository>();
        services.AddScoped<IBlogPostRepository, BlogPostRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IAuthRepository, AuthRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IPasswordResetRepository, PasswordResetRepository>();
        // Customer Repositories
        services.AddScoped<ICustomerRepository, CustomerRepository>();
        services.AddScoped<IRequestHandler<GetCustomerSuggestionsQuery, CustomerSuggestionPageDto>, GetCustomerSuggestionsHandler>();
        services.AddScoped<IAddressRepository, AddressRepository>();
        services.AddScoped<INeighborhoodRepository, NeighborhoodRepository>();

        // Deliveryman Repositories
        services.AddScoped<IDeliverymanAdvanceRepository, DeliverymanAdvanceRepository>();

        //product Repositories
        services.AddScoped<IProductCategoryRepository, ProductCategoryRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();

        // Expense Repositories
        services.AddScoped<IExpenseCategoryRepository, ExpenseCategoryRepository>();
        services.AddScoped<IExpenseRepository, ExpenseRepository>();
        services.AddScoped<IExpenseHeaderRepository, ExpenseHeaderRepository>();
        services.AddScoped<IExpenseDashboardRepository, ExpenseDashboardRepository>();
        services.AddScoped<ISupplierRepository, SupplierRepository>();

        // Bank and Payment Repositories
        services.AddScoped<IBankRepository, BankRepository>();
        services.AddScoped<IBankLedgerService, BankLedgerService>();
        services.AddScoped<IAppRepository, AppRepository>();
        services.AddScoped<IBankPaymentRepository, BankPaymentRepository>();
        services.AddScoped<IAppPaymentRepository, AppPaymentRepository>();
        services.AddScoped<IBankTransferRepository, BankTransferRepository>();

        // Order Repositories
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<ILoyaltyCycleStepRepository, LoyaltyCycleStepRepository>();
        services.AddScoped<IReservationDepositRepository, ReservationDepositRepository>();

        // Cash Register Repositories
        services.AddScoped<ICashRegisterClosureRepository, CashRegisterClosureRepository>();

        // Services
        services.AddHttpContextAccessor();
        services.AddScoped<IPasswordService, PasswordService>();
        services.AddScoped<IJwtService, JwtService>();
        services.AddScoped<ICurrentUser, CurrentUserService>();
        services.AddSingleton<CurrentTenantService>();
        services.AddSingleton<ICurrentTenant>(sp => sp.GetRequiredService<CurrentTenantService>());
        services.AddSingleton<ITenantExecutionContext>(sp => sp.GetRequiredService<CurrentTenantService>());
        services.AddScoped<IBranchContext, BranchContextService>();
        services.AddHttpClient<ResendEmailDeliveryService>();
        services.AddScoped<IStaffMfaEmailSender>(provider =>
            provider.GetRequiredService<ResendEmailDeliveryService>());
        services.AddScoped<IEmailService, EmailService>();
        services.AddSingleton(typeof(IBackgroundWorkSignal<>), typeof(BackgroundWorkSignal<>));
        // OrderNotificationService will be registered in Program.cs after SignalR setup

        // Background Services
        services.AddHostedService<EmailOutboxWorker>();
        services.AddHostedService<TokenCleanupService>();
        services.AddHostedService<PasswordResetCleanupService>();
        services.AddHostedService<ReservationNotificationService>();
        services.AddHostedService<DeliveryRouteConsolidationWorker>();
        services.AddHostedService<DeliveryWorkSessionAutoCloseService>();
        services.AddHostedService<DeliveryStayDetectionWorker>();
        services.AddHostedService<DeliveryTrackingAlertWorker>();
        services.AddHostedService<RappiIntegrationWorker>();
        services.AddHostedService<PaymentNotificationOutboxWorker>();
        services.AddHostedService<MetaConversionOutboxWorker>();

        return services;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
    }
}

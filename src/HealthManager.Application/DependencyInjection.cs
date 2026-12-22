using HealthManager.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace HealthManager.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<AuthService>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ClinicAccessService>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<PlatformSubscriptionsService>();
        services.AddScoped<UserManagementService>();
        services.AddScoped<ClinicProvisioningService>();
        services.AddScoped<TenantSettingsService>();
        services.AddScoped<CommissionSettingsService>();
        services.AddScoped<PatientService>();
        services.AddScoped<DoctorService>();
        services.AddScoped<AppointmentService>();
        services.AddScoped<FinancialService>();
        services.AddScoped<ExpenseService>();
        services.AddScoped<ExpenseCategoryService>();
        services.AddScoped<AppointmentTypeService>();
services.AddScoped<ProductService>();
        services.AddScoped<PackageService>();
        services.AddScoped<PatientApplicationService>();
        services.AddScoped<ReportsService>();
        services.AddScoped<ReportAssistantService>();
        services.AddScoped<EvidenceSearchService>();
        services.AddScoped<PatientCareService>();
        services.AddScoped<ReportSourcesService>();
        services.AddScoped<DashboardService>();
        services.AddScoped<WhatsAppWebhookService>();
        services.AddScoped<PatientPortalService>();
        services.AddScoped<HealthInsuranceService>();
        services.AddScoped<SpecialtyService>();
        services.AddScoped<DoctorAvailabilityService>();
        services.AddScoped<DoctorScheduleBlockService>();
        services.AddScoped<ClinicalRecordService>();
        services.AddScoped<ClinicalWorkspaceService>();
        services.AddScoped<PaymentIntentService>();
        services.AddScoped<CheckoutService>();
        services.AddScoped<TenantIntegrationService>();
        services.AddScoped<WhatsAppMessagingService>();
        services.AddScoped<WhatsAppAtendimentoService>();

        services.AddSingleton<Dictionary<PaymentGatewayProvider, IPaymentGatewayHandler>>(_ => new()
        {
            [PaymentGatewayProvider.Asaas] = new AsaasGatewayHandler(),
            [PaymentGatewayProvider.MercadoPago] = new MercadoPagoGatewayHandler(),
            [PaymentGatewayProvider.Stripe] = new StripeGatewayHandler()
        });

        services.AddSingleton<IPaymentGatewayClient, MockPaymentGatewayClient>();

        return services;
    }
}

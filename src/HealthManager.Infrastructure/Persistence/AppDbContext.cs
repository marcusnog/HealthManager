using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HealthManager.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options, ITenantProvider? tenantProvider = null)
    : DbContext(options), IApplicationDbContext
{
    private Guid? TenantClinicId => tenantProvider?.ClinicId;
    private bool BypassTenantFilter => tenantProvider?.IsPlatformAdmin ?? false;

    public DbSet<ClinicalCatalogItem> ClinicalCatalogItems => Set<ClinicalCatalogItem>();
    public DbSet<ClinicalEntry> ClinicalEntries => Set<ClinicalEntry>();
    public DbSet<PatientCareRecord> PatientCareRecords => Set<PatientCareRecord>();
    public DbSet<ReportSourceRecord> ReportSourceRecords => Set<ReportSourceRecord>();
    public DbSet<PendingSubscriptionSignup> PendingSubscriptionSignups => Set<PendingSubscriptionSignup>();
    public DbSet<TrialReminderDelivery> TrialReminderDeliveries => Set<TrialReminderDelivery>();
    public DbSet<TrialReminderWorkerAvailability> TrialReminderWorkerAvailabilities => Set<TrialReminderWorkerAvailability>();
    public DbSet<ClinicSubscription> ClinicSubscriptions => Set<ClinicSubscription>();
    public DbSet<ClinicSubscriptionCheckout> ClinicSubscriptionCheckouts => Set<ClinicSubscriptionCheckout>();
    public DbSet<Clinic> Clinics => Set<Clinic>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Patient> Patients => Set<Patient>();
    public DbSet<Doctor> Doctors => Set<Doctor>();
    public DbSet<Appointment> Appointments => Set<Appointment>();
    public DbSet<AppointmentType> AppointmentTypes => Set<AppointmentType>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Package> Packages => Set<Package>();
    public DbSet<PackageItem> PackageItems => Set<PackageItem>();
    public DbSet<PatientProductBalance> PatientProductBalances => Set<PatientProductBalance>();
    public DbSet<PatientApplication> PatientApplications => Set<PatientApplication>();
    public DbSet<Receivable> Receivables => Set<Receivable>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<WhatsAppMessage> WhatsAppMessages => Set<WhatsAppMessage>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<PatientDocument> PatientDocuments => Set<PatientDocument>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<ExpenseCategory> ExpenseCategories => Set<ExpenseCategory>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();
    public DbSet<HealthInsurance> HealthInsurances => Set<HealthInsurance>();
    public DbSet<Specialty> Specialties => Set<Specialty>();
    public DbSet<DoctorSpecialty> DoctorSpecialties => Set<DoctorSpecialty>();
    public DbSet<DoctorAvailability> DoctorAvailabilities => Set<DoctorAvailability>();
    public DbSet<DoctorScheduleBlock> DoctorScheduleBlocks => Set<DoctorScheduleBlock>();
    public DbSet<ClinicalRecord> ClinicalRecords => Set<ClinicalRecord>();
    public DbSet<ClinicalRecordAddendum> ClinicalRecordAddendums => Set<ClinicalRecordAddendum>();
    public DbSet<PaymentIntent> PaymentIntents => Set<PaymentIntent>();
    public DbSet<ClinicWhatsAppConfig> ClinicWhatsAppConfigs => Set<ClinicWhatsAppConfig>();
    public DbSet<ClinicPaymentGatewayConfig> ClinicPaymentGatewayConfigs => Set<ClinicPaymentGatewayConfig>();
    public DbSet<ClinicNotificationConfig> ClinicNotificationConfigs => Set<ClinicNotificationConfig>();
    public DbSet<ClinicBranding> ClinicBrandings => Set<ClinicBranding>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        var care = modelBuilder.Entity<PatientCareRecord>();
        care.HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        care.Property(x => x.Revision).IsConcurrencyToken();
        care.HasIndex(x => new { x.ClinicId, x.PatientId, x.Source });
        care.HasIndex(x => new { x.ClinicId, x.Source, x.Date });
        care.HasIndex(x => x.PaymentId).IsUnique();
        care.HasIndex(x => x.ReceivableId).IsUnique();
        care.HasIndex(x => new { x.AppointmentId, x.Source }).HasFilter("\"Source\" IN ('horarios', 'servicos')").IsUnique();
        care.HasIndex(x => new { x.ApplicationId, x.Source }).HasFilter("\"Source\" = 'etapas'").IsUnique();
        care.HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        care.HasOne(x => x.Doctor).WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        care.HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        care.HasOne(x => x.Payment).WithMany().HasForeignKey(x => x.PaymentId).OnDelete(DeleteBehavior.Restrict);
        care.HasOne(x => x.Receivable).WithMany().HasForeignKey(x => x.ReceivableId).OnDelete(DeleteBehavior.Restrict);
        care.HasOne(x => x.Application).WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
        care.HasOne(x => x.Contract).WithMany().HasForeignKey(x => x.ContractId).OnDelete(DeleteBehavior.Restrict);
        var source = modelBuilder.Entity<ReportSourceRecord>();
        source.HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        source.Property(x => x.Reference).HasMaxLength(120);
        source.HasIndex(x => new { x.ClinicId, x.Source, x.Reference }).IsUnique();
        source.HasIndex(x => new { x.ClinicId, x.Source, x.Date });
        modelBuilder.Entity<ClinicalCatalogItem>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<ClinicalEntry>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<ClinicalCatalogItem>().Property(x => x.Revision).IsConcurrencyToken();
        modelBuilder.Entity<ClinicalRecord>().Property(x => x.UpdatedAt).IsConcurrencyToken();
        modelBuilder.Entity<Receivable>().Property(x => x.ReceivedAmount).IsConcurrencyToken();
        modelBuilder.Entity<Receivable>().Property(x => x.Revision).IsConcurrencyToken();
        modelBuilder.Entity<Receivable>().Property(x => x.OriginalAmount).IsConcurrencyToken();
        modelBuilder.Entity<Receivable>().Property(x => x.Status).IsConcurrencyToken();
        modelBuilder.Entity<Payment>().Property(x => x.DeletedAt).IsConcurrencyToken();
        modelBuilder.Entity<Payment>().Property(x => x.CreditRemaining).IsConcurrencyToken();
        modelBuilder.Entity<Payment>().HasOne<Payment>().WithMany()
            .HasForeignKey(x => x.CreditSourcePaymentId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<Payment>().Property(x => x.ProfessionalPaidAt).IsConcurrencyToken();
        modelBuilder.Entity<Payment>().Property(x => x.OwnerSettledAt).IsConcurrencyToken();
        modelBuilder.Entity<ClinicalCatalogItem>().HasIndex(x => new { x.ClinicId, x.Kind, x.OwnerUserId });
        modelBuilder.Entity<ClinicalCatalogItem>().HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalEntry>().HasIndex(x => new { x.ClinicId, x.AppointmentId, x.ClientRequestId }).IsUnique();
        modelBuilder.Entity<ClinicalEntry>().HasIndex(x => new { x.ClinicId, x.PatientId, x.CreatedAt });
        modelBuilder.Entity<ClinicalEntry>().HasOne<Appointment>().WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalEntry>().HasOne<Patient>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalEntry>().HasOne<Doctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalEntry>().HasOne<User>().WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalEntry>().HasOne<ClinicalEntry>().WithMany().HasForeignKey(x => x.CorrectsEntryId).OnDelete(DeleteBehavior.Restrict);


        var signup = modelBuilder.Entity<PendingSubscriptionSignup>();
        signup.HasQueryFilter(x => x.DeletedAt == null);
        signup.HasIndex(x => x.AdminEmail).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
        signup.HasIndex(x => x.ExpiresAt);
        signup.HasIndex(x => x.StripeCheckoutSessionId).IsUnique();
        signup.HasIndex(x => x.StripeCustomerId).IsUnique();
        signup.HasIndex(x => x.StripeSubscriptionId).IsUnique();
        signup.HasIndex(x => x.InvitationNextAttemptAt);
        signup.Property(x => x.Revision).IsConcurrencyToken();
        signup.Property(x => x.AdminEmail).HasMaxLength(254);
        signup.Property(x => x.ResumeAttemptDigest).HasMaxLength(64);
        signup.Property(x => x.Plan).HasMaxLength(32);
        signup.Property(x => x.Cycle).HasMaxLength(16);
        signup.Property(x => x.StripeStatus).HasMaxLength(32);
        modelBuilder.Entity<TrialReminderWorkerAvailability>().Property(x => x.Id).ValueGeneratedNever();
        var delivery = modelBuilder.Entity<TrialReminderDelivery>();
        delivery.HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        delivery.Property(x => x.ClinicId).IsRequired();
        delivery.HasIndex(x => new { x.SubscriptionId, x.TrialEndsAt, x.DaysBefore, x.UserId, x.Sequence })
            .IsUnique().HasDatabaseName("UX_TrialReminderDelivery_Sequence");
        delivery.HasIndex(x => new { x.SubscriptionId, x.CreatedAt, x.Id });
        delivery.Property(x => x.Revision).IsConcurrencyToken();

        var subscription = modelBuilder.Entity<ClinicSubscription>();
        subscription.HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        subscription.Property(x => x.ClinicId).IsRequired();
        subscription.HasOne<Clinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        subscription.HasIndex(x => x.ClinicId).IsUnique();
        subscription.HasIndex(x => x.StripeSubscriptionId).IsUnique();
        subscription.HasIndex(x => x.StripeCustomerId).IsUnique();
        subscription.Property(x => x.Revision).IsConcurrencyToken();
        subscription.Property(x => x.Plan).HasMaxLength(32);
        subscription.Property(x => x.Cycle).HasMaxLength(16);
        subscription.Property(x => x.Status).HasMaxLength(32);

        var checkout = modelBuilder.Entity<ClinicSubscriptionCheckout>();
        checkout.HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || x.ClinicId == TenantClinicId));
        checkout.Property(x => x.ClinicId).IsRequired();
        checkout.HasOne<Clinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        checkout.HasIndex(x => x.ClinicId).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
        checkout.HasIndex(x => x.StripeCheckoutSessionId).IsUnique();
        checkout.HasIndex(x => x.StripeSubscriptionId).IsUnique();
        checkout.Property(x => x.Revision).IsConcurrencyToken();
        checkout.Property(x => x.Plan).HasMaxLength(32);
        checkout.Property(x => x.Cycle).HasMaxLength(16);

        modelBuilder.Entity<Clinic>().HasIndex(x => x.Slug).IsUnique();
        modelBuilder.Entity<User>().HasIndex(x => x.Email).IsUnique().HasFilter("\"DeletedAt\" IS NULL");
        modelBuilder.Entity<Patient>().HasIndex(x => new { x.ClinicId, x.Cpf }).IsUnique().HasFilter("\"Cpf\" <> ''");
        modelBuilder.Entity<Doctor>().HasIndex(x => new { x.ClinicId, x.Crm }).IsUnique();

        modelBuilder.Entity<User>()
            .HasOne(x => x.Clinic)
            .WithMany(x => x.Users)
            .HasForeignKey(x => x.ClinicId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Appointment>()
            .HasOne(x => x.Patient)
            .WithMany(x => x.Appointments)
            .HasForeignKey(x => x.PatientId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Appointment>()
            .HasOne(x => x.Doctor)
            .WithMany()
            .HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Receivable>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Receivable>()
            .HasOne(x => x.Appointment)
            .WithMany()
            .HasForeignKey(x => x.AppointmentId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Payment>()
            .HasOne(x => x.Receivable)
            .WithMany(x => x.Payments)
            .HasForeignKey(x => x.ReceivableId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Receivable>()
            .HasOne<Doctor>()
            .WithMany()
            .HasForeignKey(x => x.ProfessionalId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PatientDocument>()
            .HasOne(x => x.Patient)
            .WithMany(x => x.Documents)
            .HasForeignKey(x => x.PatientId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<RefreshToken>()
            .HasOne(x => x.User)
            .WithMany(x => x.RefreshTokens)
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<RefreshToken>().HasIndex(x => x.LookupHash);

        modelBuilder.Entity<HealthInsurance>().HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();

        modelBuilder.Entity<Specialty>().HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();
        modelBuilder.Entity<ExpenseCategory>().HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();
        modelBuilder.Entity<Product>().HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();
        modelBuilder.Entity<Package>().HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();
        modelBuilder.Entity<PackageItem>().HasIndex(x => new { x.PackageId, x.ProductId }).IsUnique();
modelBuilder.Entity<PackageItem>().HasOne(x => x.Package).WithMany(x => x.Items).HasForeignKey(x => x.PackageId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PackageItem>().HasOne(x => x.Product).WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PatientProductBalance>().Property(x => x.PurchasedUnits).IsConcurrencyToken();
        modelBuilder.Entity<PatientProductBalance>().Property(x => x.UsedUnits).IsConcurrencyToken();
        modelBuilder.Entity<PatientProductBalance>()
            .HasOne(x => x.Patient)
            .WithMany()
            .HasForeignKey(x => x.PatientId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PatientProductBalance>()
            .HasOne(x => x.Product)
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PatientProductBalance>()
            .HasOne(x => x.Package)
            .WithMany()
            .HasForeignKey(x => x.PackageId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PatientApplication>()
            .HasOne(x => x.Patient)
            .WithMany()
            .HasForeignKey(x => x.PatientId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PatientApplication>()
            .HasOne(x => x.Product)
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PatientApplication>()
            .HasOne(x => x.Doctor)
            .WithMany()
            .HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<Expense>()
            .HasOne(x => x.Category)
            .WithMany()
            .HasForeignKey(x => x.CategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<AppointmentType>().HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();
        modelBuilder.Entity<Appointment>()
            .HasOne(x => x.AppointmentType)
            .WithMany()
            .HasForeignKey(x => x.AppointmentTypeId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<DoctorSpecialty>()
            .HasIndex(x => new { x.DoctorId, x.SpecialtyId }).IsUnique();
        modelBuilder.Entity<DoctorSpecialty>()
            .HasOne(x => x.Doctor)
            .WithMany(x => x.DoctorSpecialties)
            .HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<DoctorSpecialty>()
            .HasOne(x => x.Specialty)
            .WithMany(x => x.DoctorSpecialties)
            .HasForeignKey(x => x.SpecialtyId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<ClinicalRecord>().HasIndex(x => x.AppointmentId).IsUnique();
        modelBuilder.Entity<ClinicalRecord>()
            .HasOne(x => x.Appointment)
            .WithMany()
            .HasForeignKey(x => x.AppointmentId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalRecord>()
            .HasOne(x => x.Patient)
            .WithMany()
            .HasForeignKey(x => x.PatientId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ClinicalRecord>()
            .HasOne(x => x.Doctor)
            .WithMany()
            .HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<ClinicalRecordAddendum>()
            .HasOne(x => x.ClinicalRecord)
            .WithMany(x => x.Addendums)
            .HasForeignKey(x => x.ClinicalRecordId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ClinicalRecordAddendum>()
            .HasOne(x => x.Author)
            .WithMany()
            .HasForeignKey(x => x.AuthorId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PaymentIntent>().HasIndex(x => new { x.ClinicId, x.IdempotencyKey }).IsUnique();
        modelBuilder.Entity<PaymentIntent>()
            .HasOne(x => x.Receivable)
            .WithMany()
            .HasForeignKey(x => x.ReceivableId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<DoctorAvailability>()
            .HasOne(x => x.Doctor)
            .WithMany()
            .HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<DoctorScheduleBlock>()
            .HasOne(x => x.Doctor)
            .WithMany()
            .HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<DoctorScheduleBlock>().Property(x => x.Reason).HasMaxLength(200);
        modelBuilder.Entity<DoctorScheduleBlock>()
            .HasIndex(x => new { x.ClinicId, x.DoctorId, x.StartAt, x.EndAt })
            .IsUnique()
            .HasFilter("\"DeletedAt\" IS NULL");

        modelBuilder.Entity<Patient>()
            .HasOne(x => x.HealthInsuranceRef)
            .WithMany()
            .HasForeignKey(x => x.HealthInsuranceId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Clinic>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.Id == TenantClinicId));
        modelBuilder.Entity<User>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Patient>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Doctor>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Appointment>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<AppointmentType>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Receivable>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Payment>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<WhatsAppMessage>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<AuditLog>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<PatientDocument>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<RefreshToken>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Expense>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<ExpenseCategory>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Product>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Package>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<PackageItem>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<PatientProductBalance>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<PatientApplication>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<WebhookEvent>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<HealthInsurance>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<Specialty>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<DoctorSpecialty>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<DoctorAvailability>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<DoctorScheduleBlock>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<ClinicalRecord>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<ClinicalRecordAddendum>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));
        modelBuilder.Entity<PaymentIntent>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));

        modelBuilder.Entity<ClinicWhatsAppConfig>().HasIndex(x => x.ClinicId).IsUnique();
        modelBuilder.Entity<ClinicWhatsAppConfig>().HasIndex(x => x.PhoneNumberOfId).IsUnique()
            .HasFilter("\"DeletedAt\" IS NULL");
        modelBuilder.Entity<WhatsAppMessage>().HasIndex(x => new { x.ClinicId, x.Direction, x.ProviderMessageId }).IsUnique()
            .HasFilter("\"ProviderMessageId\" IS NOT NULL");
        modelBuilder.Entity<WhatsAppMessage>().HasIndex(x => new { x.ClinicId, x.ClientRequestId }).IsUnique()
            .HasFilter("\"ClientRequestId\" IS NOT NULL");
        modelBuilder.Entity<WhatsAppMessage>().HasIndex(x => new { x.ClinicId, x.Phone, x.CreatedAt });
        modelBuilder.Entity<WhatsAppMessage>().Property(x => x.Status).IsConcurrencyToken();
        modelBuilder.Entity<ClinicWhatsAppConfig>()
            .HasOne(x => x.Clinic).WithOne(x => x.WhatsAppConfig)
            .HasForeignKey<ClinicWhatsAppConfig>(x => x.ClinicId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ClinicWhatsAppConfig>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));

        modelBuilder.Entity<ClinicPaymentGatewayConfig>().HasIndex(x => x.ClinicId).IsUnique();
        modelBuilder.Entity<ClinicPaymentGatewayConfig>()
            .HasOne(x => x.Clinic).WithOne(x => x.PaymentGatewayConfig)
            .HasForeignKey<ClinicPaymentGatewayConfig>(x => x.ClinicId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ClinicPaymentGatewayConfig>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));

        modelBuilder.Entity<ClinicNotificationConfig>().HasIndex(x => x.ClinicId).IsUnique();
        modelBuilder.Entity<ClinicNotificationConfig>()
            .HasOne(x => x.Clinic).WithOne(x => x.NotificationConfig)
            .HasForeignKey<ClinicNotificationConfig>(x => x.ClinicId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ClinicNotificationConfig>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));

        modelBuilder.Entity<ClinicBranding>().HasIndex(x => x.ClinicId).IsUnique();
        modelBuilder.Entity<ClinicBranding>()
            .HasOne(x => x.Clinic).WithOne(x => x.Branding)
            .HasForeignKey<ClinicBranding>(x => x.ClinicId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ClinicBranding>().HasQueryFilter(x => x.DeletedAt == null && (BypassTenantFilter || TenantClinicId == null || x.ClinicId == TenantClinicId));

        modelBuilder.Entity<OutboxEvent>().HasQueryFilter(x => x.DeletedAt == null);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var entries = ChangeTracker.Entries<Entity>();
        var now = DateTimeOffset.UtcNow;

        foreach (var entry in entries)
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedAt = now;
                entry.Entity.UpdatedAt = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                if (entry.Entity is Receivable receivable) receivable.Revision++;
                entry.Entity.UpdatedAt = now;
            }
        }

        return await base.SaveChangesAsync(cancellationToken);
    }
}

public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
        optionsBuilder.UseNpgsql("Host=localhost;Port=5432;Database=healthmanager;Username=postgres;Password=postgres");
        return new AppDbContext(optionsBuilder.Options);
    }
}

using System.ComponentModel.DataAnnotations;
using HealthManager.Domain;

namespace HealthManager.Application;

public sealed record LoginRequest([Required][EmailAddress] string Email, [Required][MinLength(8)] string Password);
public sealed record RefreshTokenRequest([Required] string RefreshToken);
public sealed record ChangePasswordRequest([Required][MinLength(8)] string CurrentPassword, [Required][MinLength(8)] string NewPassword);
public sealed record AuthTokenBundle(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);
public sealed record UserResponse(Guid Id, Guid? ClinicId, string Name, string Email, UserRole Role, IReadOnlyList<string> Permissions);
public sealed record AuthResponse(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt, UserResponse User);

public sealed record CreateClinicRequest(
    [Required] string Name,
    [Required][RegularExpression("^[a-z0-9-]+$")] string Slug,
    [Required] string Timezone,
    [Required] string BusinessHoursJson,
    string? Cnpj,
    string? Email,
    string? Phone,
    string? Address,
    [Required] string AdminName,
    [Required][EmailAddress] string AdminEmail,
    [Required][MinLength(8)] string AdminPassword);

public sealed record CreateClinicUserRequest([Required] string Name, [Required][EmailAddress] string Email, [Required][MinLength(8)] string Password, [Required] UserRole Role);
public sealed record ClinicProvisioningResponse(Guid ClinicId, Guid AdminUserId);
public sealed record UpdateTenantSettingsRequest(
    [Required][StringLength(160)] string Name,
    [Required][StringLength(100)] string Timezone,
    [Required] string BusinessHoursJson,
    [StringLength(18)] string? Cnpj,
    [EmailAddress] string? Email,
    [StringLength(20)] string? Phone,
    [StringLength(300)] string? Address);
public sealed record TenantSettingsResponse(
    Guid Id,
    string Name,
    string Slug,
    string Timezone,
    string BusinessHoursJson,
    string? Cnpj,
    string? Email,
    string? Phone,
    string? Address);

public sealed record PatientQuery(int Page = 1, int PageSize = 20, string? Search = null, string? SortBy = null, string? SortDirection = null, string? Email = null, string? HealthInsurance = null);
public sealed record AppointmentQuery(int Page = 1, int PageSize = 20, DateOnly? Date = null, DateOnly? DateFrom = null, DateOnly? DateTo = null, Guid? DoctorId = null, string? Status = null);
public enum ReceivablePeriod { CurrentMonth, Custom }
public sealed record FinancialQuery(int Page = 1, int PageSize = 20, string? Status = null, DateOnly? DateFrom = null, DateOnly? DateTo = null, string? PatientName = null, ReceivablePeriod? Period = null);
public sealed record ReceivablePeriodTotals(DateOnly? DateFrom, DateOnly? DateTo, decimal Billed, decimal Received, decimal Outstanding, decimal ReceivedFromDueAccounts, decimal ProfessionalPayoutOutstanding);
public sealed record PagedReceivableResponse(IReadOnlyList<ReceivableResponse> Items, int Page, int PageSize, int Total, ReceivablePeriodTotals? PeriodTotals);
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public sealed record CreatePatientRequest(
    [Required][StringLength(160)] string Name,
    [StringLength(14)] string? Cpf,
    DateOnly? BirthDate,
    [StringLength(20)] string? Phone,
    string? Email,
    string? HealthInsurance,
    Guid? HealthInsuranceId,
    string? Notes,
    PatientDetails? Details = null);

public sealed record UpdatePatientRequest(
    [Required] string Name,
    [StringLength(20)] string? Phone,
    string? Email,
    string? HealthInsurance,
    Guid? HealthInsuranceId,
    string? Notes,
    PatientDetails? Details = null);

public sealed record PatientDetails(
    string? SocialName = null, string? Rg = null,
    [RegularExpression("^(Masculino|Feminino|Prefiro não informar)$")] string? Sex = null,
    string? SecondaryPhone = null, string? CommercialPhone = null, string? ContactName = null,
    string? MedicalRecordNumber = null, string? HealthInsuranceNumber = null, string? Cns = null,
    bool IsVip = false, bool ExcludeFromMarketing = false, bool ReceiveDirectMail = false, string? Tags = null,
    string? ZipCode = null, string? Street = null, string? Complement = null, string? Neighborhood = null,
    string? City = null, string? State = null, string? Region = null,
    string? Company = null, string? Reference = null, string? AcquisitionSource = null, string? ReferredBy = null,
    string? MaritalStatus = null, string? Education = null, string? Profession = null, string? Religion = null,
    string? FatherName = null, string? MotherName = null, string? CompanionName = null,
    int? ChildrenCount = null, string? SpouseName = null);

public sealed record CepAddressResponse(string ZipCode, string? Street, string? Complement, string? Neighborhood, string? City, string? State);

public sealed record CreatePatientDocumentRequest(
    [Required] string FileName,
    [Required] string ContentType,
    [Range(1, 10 * 1024 * 1024)] long SizeInBytes,
    Stream? Content = null);

public sealed record DownloadPatientDocumentResult(Stream Content, string ContentType, string FileName);
public sealed record PatientDocumentResponse(Guid Id, string FileName, string ContentType, long SizeInBytes, string StoragePath);
public sealed record PatientRegistrationResponse(Guid Id, string Name, string Cpf, string Phone, string? Email);
public sealed record PatientResponse(Guid Id, string Name, string Cpf, DateOnly? BirthDate, string Phone, string? Email, string? HealthInsurance, Guid? HealthInsuranceId, string? HealthInsuranceName, string? Notes, Guid PatientAccessToken, PatientDetails? Details = null);

public sealed record DoctorQuery(int Page = 1, int PageSize = 20, string? Search = null, string? SortBy = null, string? SortDirection = null);
public sealed record CreateDoctorRequest([Required] string Name, [Required] string Crm, string? Phone, string? Email, [Range(0, 100)] decimal ClinicSharePercentage = 100m, List<Guid>? SpecialtyIds = null);
public sealed record UpdateDoctorRequest([Required] string Name, string? Phone, string? Email, bool IsActive, [Range(0, 100)] decimal ClinicSharePercentage = 100m, List<Guid>? SpecialtyIds = null);
public sealed record DoctorResponse(Guid Id, string Name, string Crm, string? Phone, string? Email, bool IsActive, decimal ClinicSharePercentage, List<SpecialtyItem> Specialties);
public sealed record SpecialtyItem(Guid Id, string Name);

public sealed record CreateAppointmentRequest(
    [Required] Guid PatientId,
    [Required] Guid DoctorId,
    [Required] DateTimeOffset StartAt,
    [Range(15, 240)] int DurationMinutes,
    string? Notes,
    [Required] Guid AppointmentTypeId,
    [Range(0, double.MaxValue)] decimal Amount,
    AppointmentSource Source = AppointmentSource.Internal,
    IReadOnlyList<BookingPayment>? Payments = null);

public sealed record BookingPayment(decimal Amount, PaymentMethod PaymentMethod, bool IsReservationDeposit = false);

public sealed record CreateGroupAppointmentRequest(
    [Required][MinLength(2)] IReadOnlyList<Guid> PatientIds,
    [Required] Guid DoctorId,
    [Required] DateTimeOffset StartAt,
    [Range(15, 240)] int DurationMinutes,
    string? Notes,
    [Required] Guid AppointmentTypeId,
    [Range(0, double.MaxValue)] decimal Amount);

public sealed record UpdateAppointmentRequest(
    Guid? DoctorId,
    DateTimeOffset? StartAt,
    int? DurationMinutes,
    string? Notes,
    Guid? AppointmentTypeId,
    [Range(0, double.MaxValue)] decimal? Amount);

public sealed record AppointmentResponse(
    Guid Id,
    Guid? AppointmentGroupId,
    Guid PatientId,
    Guid DoctorId,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    AppointmentStatus Status,
    ConfirmationStatus ConfirmationStatus,
    AppointmentSource Source,
    Guid AppointmentTypeId,
    string Type,
    decimal Amount,
    string? Notes,
    string? PatientName = null,
    string? PatientPhone = null,
    string? DoctorName = null,
    List<SpecialtyItem>? DoctorSpecialties = null);

public sealed record AppointmentTypeQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record AppointmentTypeRequest([Required][StringLength(100)] string Name);
public sealed record AppointmentTypeResponse(Guid Id, string Name);

public sealed record ReceivableResponse(
    Guid Id,
    Guid? AppointmentId,
    decimal OriginalAmount,
    decimal ReceivedAmount,
    decimal OutstandingAmount,
    ReceivableStatus Status,
    DateTimeOffset DueDate,
    Guid? PatientId = null,
    string? PatientName = null,
    string? Description = null,
    DateTimeOffset? AppointmentStartAt = null,
    string? AppointmentType = null,
    AppointmentStatus? AppointmentStatus = null,
    Guid? DoctorId = null,
    string? DoctorName = null);

public sealed record PaymentQuery(int Page = 1, int PageSize = 20, Guid? ReceivableId = null, DateOnly? DateFrom = null, DateOnly? DateTo = null, string? DestinationBank = null);
public sealed record CreatePaymentRequest([Required] Guid ReceivableId, [Range(0, double.MaxValue)] decimal Amount, [Required] PaymentMethod PaymentMethod, DateTimeOffset? PaidAt, [StringLength(100)] string? DestinationBank, FundsRecipient FundsRecipient = FundsRecipient.Clinic, string? Notes = null,
    Guid? PatientId = null, [Range(0, double.MaxValue)] decimal CreditAmount = 0);
public sealed record CreateManualReceivableRequest([Range(0.01, double.MaxValue)] decimal Amount, string? Description, DateTimeOffset? DueDate, [Required] PaymentMethod PaymentMethod, DateTimeOffset? PaidAt, [StringLength(100)] string? DestinationBank, FundsRecipient FundsRecipient = FundsRecipient.Clinic, string? Notes = null, Guid? PatientId = null,
    bool GenerateCredit = false);
public sealed record PaymentResponse(Guid Id, Guid ReceivableId, decimal Amount, PaymentMethod PaymentMethod, DateTimeOffset PaidAt, PaymentStatus Status, string? PatientName = null, string? DestinationBank = null, FundsRecipient FundsRecipient = FundsRecipient.Clinic, decimal ClinicRevenueAmount = 0, decimal ProfessionalPayableAmount = 0,
    decimal CreditApplied = 0, decimal? CreditRemaining = null);

public sealed record ExpenseQuery(int Page = 1, int PageSize = 20, Guid? CategoryId = null, string? Status = null, DateOnly? DateFrom = null, DateOnly? DateTo = null);
public sealed record ExpenseRequest([Required][StringLength(300)] string Description, [Range(0.01, double.MaxValue)] decimal Amount, [Required] Guid CategoryId, PaymentMethod PaymentMethod, DateTimeOffset? PaidAt, ExpenseStatus? Status, string? Notes);
public sealed record ExpenseResponse(Guid Id, string Description, decimal Amount, Guid CategoryId, string CategoryName, PaymentMethod PaymentMethod, DateTimeOffset PaidAt, ExpenseStatus Status, string? Notes);
public sealed record ExpenseCategoryQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record ExpenseCategoryRequest([Required][StringLength(100)] string Name);
public sealed record ExpenseCategoryResponse(Guid Id, string Name);

public sealed record ProductQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record ProductRequest([Required][StringLength(100)] string Name, [Range(0.01, double.MaxValue)] decimal Price, [Range(1, int.MaxValue)] int ApplicationCount = 1, bool IsActive = true);
public sealed record ProductResponse(Guid Id, string Name, decimal Price, int ApplicationCount, bool IsActive);

public sealed record PackageQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record PackageItemRequest(Guid ProductId, [Range(1, int.MaxValue)] int ApplicationCount);
public sealed record PackageRequest([Required][StringLength(100)] string Name, [Range(0.01, double.MaxValue)] decimal Price, [MinLength(1)] IReadOnlyList<PackageItemRequest> Items, bool IsActive = true);
public sealed record PackageItemResponse(Guid ProductId, string ProductName, int ApplicationCount);
public sealed record PackageResponse(Guid Id, string Name, decimal Price, bool IsActive, IReadOnlyList<PackageItemResponse> Items);

public sealed record GrantApplicationBalanceRequest([Required] string Source, Guid? PackageId = null, Guid? ProductId = null, string? TreatmentClass = null);
public sealed record SellInjectableRequest(Guid ProductId, [Required] DateOnly? DueDate, Guid SaleId,
    [Range(0.01, double.MaxValue)] decimal ExpectedPrice, [Range(1, int.MaxValue)] int ExpectedApplicationCount,
    [Range(1, int.MaxValue)] int Quantity = 1);
public sealed record PatientApplicationBalanceResponse(Guid Id, Guid ProductId, string ProductName, string Source, Guid? PackageId, string? PackageName, int PurchasedUnits, int UsedUnits, int RemainingUnits);
public sealed record PatientApplicationRequest([Required] Guid ProductId, [Range(1, int.MaxValue)] int Quantity = 1, DateTimeOffset? AppliedAt = null, Guid? DoctorId = null, string? Notes = null, Guid? BalanceId = null);
public sealed record PatientApplicationResponse(Guid Id, Guid ProductId, string ProductName, int Quantity, DateTimeOffset AppliedAt, Guid? DoctorId, string? DoctorName, string? Notes);

public sealed record FinancialSummaryResponse(decimal TotalReceived, decimal TotalExpenses, decimal Balance, decimal GrossReceived = 0, decimal ProfessionalLiability = 0, decimal OwnerReceivable = 0);
public sealed record ProfessionalSettlementRequest([Required] Guid ProfessionalId, IReadOnlyList<Guid>? PaymentIds, DateOnly? ThroughDate, DateTimeOffset? PaidAt);
public sealed record OwnerSettlementRequest(DateOnly? ThroughDate, DateTimeOffset? SettledAt);
public sealed record SettlementResponse(Guid? ProfessionalId, string? ProfessionalName, decimal Amount, int PaymentCount, DateTimeOffset? SettledAt);
public sealed record ProfessionalSettlementItemResponse(Guid PaymentId, Guid? AppointmentId, string PatientName, DateTimeOffset PaidAt, decimal Amount, bool IsOverdue, DateTimeOffset? ProfessionalPaidAt = null);
public sealed record ProfessionalSettlementResponse(Guid ProfessionalId, string ProfessionalName, decimal Accrued, decimal Paid, decimal Outstanding, IReadOnlyList<ProfessionalSettlementItemResponse> Items, IReadOnlyList<ProfessionalSettlementItemResponse> SettledItems);

public sealed record DashboardSummaryResponse(int AppointmentsToday, int ConfirmedToday, int CancelledToday, decimal MonthlyRevenue, double NoShowRate, double ConfirmationRate, decimal MonthlyExpenses, decimal MonthlyBalance);

public sealed record WhatsAppConversationQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record WhatsAppConversationResponse(string Phone, string? PatientName, string LastMessage, DateTimeOffset LastMessageAt, MessageDirection LastDirection, DateTimeOffset? LastInboundAt);
public sealed record WhatsAppMessageResponse(Guid Id, string Phone, string Message, WhatsAppMessageStatus Status, MessageDirection Direction, DateTimeOffset CreatedAt, DateTimeOffset? ProviderTimestamp = null);
public sealed record SendWhatsAppMessageRequest([Required][StringLength(4096)] string Message, Guid? ClientRequestId = null);

public sealed record PatientPortalLoginRequest([Required] string Cpf, [Required] string AccessToken);
public sealed record PatientPortalAuthResponse(string AccessToken, DateTimeOffset ExpiresAt, PatientPortalProfileResponse Patient);
public sealed record PatientPortalProfileResponse(Guid Id, string Name, string Cpf, DateOnly? BirthDate, string Phone, string? Email, string? HealthInsurance);
public sealed record PatientPortalAppointmentResponse(
    Guid Id,
    string DoctorName,
    string DoctorSpecialty,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    AppointmentStatus Status,
    string Type,
    string? Notes,
    decimal Amount);
public sealed record PatientPortalReceivableResponse(
    Guid Id,
    decimal OriginalAmount,
    decimal ReceivedAmount,
    decimal OutstandingAmount,
    ReceivableStatus Status,
    DateTimeOffset DueDate);

// ── HealthInsurance ──
public sealed record HealthInsuranceQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record CreateHealthInsuranceRequest([Required][StringLength(160)] string Name, string? Phone, string? ContactName);
public sealed record UpdateHealthInsuranceRequest([Required][StringLength(160)] string Name, string? Phone, string? ContactName);
public sealed record HealthInsuranceResponse(Guid Id, string Name, string? Phone, string? ContactName);

// ── Specialty ──
public sealed record SpecialtyQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record CreateSpecialtyRequest([Required][StringLength(100)] string Name);
public sealed record UpdateSpecialtyRequest([Required][StringLength(100)] string Name);
public sealed record SpecialtyResponse(Guid Id, string Name, List<SpecialtyDoctorItem> Doctors);
public sealed record SpecialtyDoctorItem(Guid Id, string Name, string Crm);

// ── DoctorAvailability ──
public sealed record AvailabilityQuery(int Page = 1, int PageSize = 50, Guid? DoctorId = null);
public sealed record CreateAvailabilityRequest([Required] Guid DoctorId, [Required] int DayOfWeek, [Required] string StartTime, [Required] string EndTime, bool IsAvailable = true);
public sealed record UpdateAvailabilityRequest([Required] int DayOfWeek, [Required] string StartTime, [Required] string EndTime, bool IsAvailable);
public sealed record DoctorAvailabilityResponse(Guid Id, Guid DoctorId, string DoctorName, int DayOfWeek, string StartTime, string EndTime, bool IsAvailable);

// ── DoctorScheduleBlock ──
public sealed record ScheduleBlockQuery(int Page = 1, int PageSize = 100, Guid? DoctorId = null, DateOnly? From = null, DateOnly? To = null);
public sealed record CreateScheduleBlockRequest([Required] Guid DoctorId, [Required] DateTimeOffset StartAt, [Required] DateTimeOffset EndAt, [StringLength(200)] string? Reason = null);
public sealed record DoctorScheduleBlockResponse(Guid Id, Guid DoctorId, string DoctorName, DateTimeOffset StartAt, DateTimeOffset EndAt, string? Reason, int? ConflictingAppointments = null);

// ── ClinicalRecord ──
public sealed record CreateClinicalRecordRequest(string? ChiefComplaint, string? History, string? PhysicalExam, string? Assessment, string? Plan, string? Content = null, string? Prescription = null);
public sealed record UpdateClinicalRecordRequest(string? ChiefComplaint, string? History, string? PhysicalExam, string? Assessment, string? Plan, string? Content = null, string? Prescription = null);
public sealed record ClinicalRecordResponse(
    Guid Id,
    Guid AppointmentId,
    Guid PatientId,
    Guid DoctorId,
    ClinicalRecordStatus Status,
    string? ChiefComplaint,
    string? History,
    string? PhysicalExam,
    string? Assessment,
    string? Plan,
    DateTimeOffset? FinalizedAt,
    string? PatientName = null,
    string? DoctorName = null,
    string? Content = null,
    string? Prescription = null);
public sealed record CreateAddendumRequest([Required] string Content);
public sealed record ClinicalRecordAddendumResponse(Guid Id, string Content, Guid AuthorId, string? AuthorName, DateTimeOffset CreatedAt);

// ── PaymentIntent ──
public sealed record CreatePaymentIntentRequest([Required] Guid ReceivableId, [Range(0.01, double.MaxValue)] decimal Amount, [Required] string IdempotencyKey);
public sealed record PaymentIntentQuery(int Page = 1, int PageSize = 20, Guid? ReceivableId = null, string? Status = null);
public sealed record PaymentIntentResponse(
    Guid Id,
    Guid ReceivableId,
    decimal Amount,
    PaymentIntentStatus Status,
    string? Gateway,
    string? GatewayReference,
    string IdempotencyKey,
    DateTimeOffset? ConfirmedAt,
    string? FailureReason,
    string? PatientName = null);

// ── Tenant Integration Config ──
public sealed record UpdateWhatsAppConfigRequest(
    [Required] string PhoneNumberOfId,
    [Required] string AccessToken,
    string? WABAId,
    bool IsEnabled);
public sealed record WhatsAppConfigResponse(
    Guid Id,
    string PhoneNumberOfId,
    string? WABAId,
    bool IsEnabled);

public sealed record UpdatePaymentGatewayConfigRequest(
    [Required] PaymentGatewayProvider Provider,
    string? ApiKey,
    string? Secret,
    PaymentGatewayEnvironment Environment,
    string? WebhookSecret,
    bool IsEnabled);
public sealed record PaymentGatewayConfigResponse(
    Guid Id,
    PaymentGatewayProvider Provider,
    PaymentGatewayEnvironment Environment,
    bool IsEnabled);

public sealed record UpdateNotificationConfigRequest(
    [Range(1, 168)] int ReminderHoursBefore,
    string ChannelsJson,
    string? QuietHoursStart,
    string? QuietHoursEnd,
    bool EnableAutoReminders);
public sealed record NotificationConfigResponse(
    Guid Id,
    int ReminderHoursBefore,
    string ChannelsJson,
    string? QuietHoursStart,
    string? QuietHoursEnd,
    bool EnableAutoReminders);

public sealed record UpdateBrandingRequest(
    string? LogoUrl,
    string? PrimaryColor,
    string? SecondaryColor,
    string? CustomClinicName);
public sealed record BrandingResponse(
    Guid Id,
    string? LogoUrl,
    string? PrimaryColor,
    string? SecondaryColor,
    string? CustomClinicName);

public sealed record TenantIntegrationResponse(
    WhatsAppConfigResponse? WhatsApp,
    PaymentGatewayConfigResponse? PaymentGateway,
    NotificationConfigResponse? Notification,
    BrandingResponse? Branding,
    int DefaultAppointmentMinutes);

// ── Checkout ──
public sealed record CheckoutRequest(
    [Required] Guid ReceivableId,
    [Required] PaymentMethod PaymentMethod,
    decimal? Amount = null,
    string? ReturnUrl = null);

public sealed record CheckoutResponse(
    Guid PaymentIntentId,
    Guid ReceivableId,
    decimal Amount,
    PaymentMethod PaymentMethod,
    PaymentIntentStatus Status,
    string? PixQrCode = null,
    string? PixCopyPaste = null,
    string? CheckoutUrl = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record UpdateAppointmentStatusRequest([property: System.Text.Json.Serialization.JsonRequired] AppointmentStatus Status);

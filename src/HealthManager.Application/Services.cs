using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HealthManager.Application;

public sealed class AuthService(
    IApplicationDbContext dbContext,
    IPasswordHasher passwordHasher,
    IJwtTokenService jwtTokenService)
{
    private const string RefreshTokenPrefix = "v2.";
    private static readonly SemaphoreSlim LegacyRefreshLookup = new(1);

    public async Task<AuthResponse> LoginAsync(LoginRequest request, string? userAgent, CancellationToken cancellationToken)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        var user = await dbContext.Users
            .Include(x => x.Clinic)
            .FirstOrDefaultAsync(x => x.Email.ToLower() == email && x.DeletedAt == null && x.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("Credenciais invalidas.");

        if (!passwordHasher.Verify(request.Password, user.PasswordHash))
        {
            throw new InvalidOperationException("Credenciais invalidas.");
        }

        return await IssueTokensAsync(user, userAgent, cancellationToken);
    }

    public async Task<AuthResponse> RefreshAsync(RefreshTokenRequest request, string? userAgent, CancellationToken cancellationToken)
    {
        var refreshToken = await FindRefreshTokenAsync(request.RefreshToken, includeUser: true, cancellationToken)
            ?? throw new InvalidOperationException("Refresh token invalido.");

        refreshToken.RevokedAt = DateTimeOffset.UtcNow;
        refreshToken.UpdatedAt = DateTimeOffset.UtcNow;

        return await IssueTokensAsync(refreshToken.User!, userAgent, cancellationToken);
    }

    public async Task LogoutAsync(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        var refreshToken = await FindRefreshTokenAsync(request.RefreshToken, includeUser: false, cancellationToken);
        if (refreshToken is null)
        {
            return;
        }

        refreshToken.RevokedAt = DateTimeOffset.UtcNow;
        refreshToken.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<RefreshToken?> FindRefreshTokenAsync(string token, bool includeUser, CancellationToken cancellationToken)
    {
        var activeTokens = dbContext.RefreshTokens
            .Where(x => x.RevokedAt == null && x.ExpiresAt > DateTimeOffset.UtcNow);
        if (includeUser)
            activeTokens = activeTokens.Include(x => x.User);

        if (token.StartsWith(RefreshTokenPrefix, StringComparison.Ordinal))
        {
            var hash = HashRefreshToken(token);
            return await activeTokens.FirstOrDefaultAsync(x => x.LookupHash == hash, cancellationToken);
        }

        // The old format concatenated two padded Base64-encoded GUIDs.
        if (token.Length != 48 || !token.AsSpan(22, 2).SequenceEqual("==") ||
            !token.EndsWith("==", StringComparison.Ordinal))
            return null;

        // Limit CPU spent verifying older sessions while they expire or rotate.
        await LegacyRefreshLookup.WaitAsync(cancellationToken);
        try
        {
            var legacyTokens = await activeTokens.Where(x => x.LookupHash == null)
                .ToListAsync(cancellationToken);
            foreach (var legacyToken in legacyTokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (passwordHasher.Verify(token, legacyToken.TokenHash))
                    return legacyToken;
            }
            return null;
        }
        finally
        {
            LegacyRefreshLookup.Release();
        }
    }

    private static string HashRefreshToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private async Task<AuthResponse> IssueTokensAsync(User user, string? userAgent, CancellationToken cancellationToken)
    {
        if (!user.IsActive || user.DeletedAt is not null)
            throw new InvalidOperationException("Usuario inativo.");
        var bundle = jwtTokenService.Generate(user);
        var refreshToken = RefreshTokenPrefix + bundle.RefreshToken;
        dbContext.RefreshTokens.Add(new RefreshToken
        {
            ClinicId = user.ClinicId,
            UserId = user.Id,
            TokenHash = passwordHasher.Hash(refreshToken),
            LookupHash = HashRefreshToken(refreshToken),
            ExpiresAt = bundle.ExpiresAt.AddDays(30),
            UserAgent = userAgent
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return new AuthResponse(
            bundle.AccessToken,
            refreshToken,
            bundle.ExpiresAt,
            new UserResponse(user.Id, user.ClinicId, user.Name, user.Email, user.Role, Permissions.ForUser(user)));
    }

    public async Task ChangePasswordAsync(Guid userId, ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.FirstOrDefaultAsync(x => x.Id == userId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Usuario nao encontrado.");

        if (!passwordHasher.Verify(request.CurrentPassword, user.PasswordHash))
        {
            throw new InvalidOperationException("Senha atual incorreta.");
        }

        user.PasswordHash = passwordHasher.Hash(request.NewPassword);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

public sealed class ClinicProvisioningService(
    IApplicationDbContext dbContext,
    IPasswordHasher passwordHasher)
{
    public async Task<ClinicProvisioningResponse> CreateClinicAsync(CreateClinicRequest request, CancellationToken cancellationToken)
    {
        var exists = await dbContext.Clinics.AnyAsync(x => x.Slug == request.Slug && x.DeletedAt == null, cancellationToken);
        if (exists)
        {
            throw new InvalidOperationException("Ja existe uma clinica com este slug.");
        }

        var clinic = new Clinic
        {
            Name = request.Name,
            Slug = request.Slug,
            Timezone = request.Timezone,
            BusinessHoursJson = request.BusinessHoursJson,
            Cnpj = request.Cnpj,
            Email = request.Email,
            Phone = request.Phone,
            Address = request.Address
        };

        var admin = new User
        {
            Clinic = clinic,
            ClinicId = clinic.Id,
            Name = request.AdminName,
            Email = request.AdminEmail,
            PasswordHash = passwordHasher.Hash(request.AdminPassword),
            Role = UserRole.Admin
        };

        dbContext.Clinics.Add(clinic);
        dbContext.Users.Add(admin);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new ClinicProvisioningResponse(clinic.Id, admin.Id);
    }

    public async Task<UserResponse> CreateClinicUserAsync(Guid clinicId, CreateClinicUserRequest request, CancellationToken cancellationToken)
    {
        var clinicExists = await dbContext.Clinics.AnyAsync(x => x.Id == clinicId && x.DeletedAt == null, cancellationToken);
        if (!clinicExists)
        {
            throw new KeyNotFoundException("Clinica nao encontrada.");
        }

        var user = new User
        {
            ClinicId = clinicId,
            Name = request.Name,
            Email = request.Email,
            PasswordHash = passwordHasher.Hash(request.Password),
            Role = request.Role
        };

        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new UserResponse(user.Id, user.ClinicId, user.Name, user.Email, user.Role, Permissions.ForUser(user));
    }
}

public sealed class PatientService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider,
    IStorageService storageService)
{
    public async Task<PatientRegistrationResponse> GetRegistrationAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        return await dbContext.Patients.AsNoTracking()
            .Where(p => p.Id == id && p.ClinicId == clinicId && p.DeletedAt == null)
            .Select(p => new PatientRegistrationResponse(p.Id, p.Name, p.Cpf, p.Phone, p.Email))
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("Paciente não encontrado.");
    }

    public async Task<PagedResult<PatientResponse>> ListAsync(PatientQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var normalizedSearch = query.Search?.Trim().ToLowerInvariant();
        var patientsQuery = dbContext.Patients.AsNoTracking()
            .Include(x => x.HealthInsuranceRef)
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        if (!string.IsNullOrWhiteSpace(normalizedSearch))
        {
            patientsQuery = patientsQuery.Where(x =>
                x.Name.ToLower().Contains(normalizedSearch) ||
                x.Cpf.Contains(normalizedSearch) ||
                x.Phone.Contains(normalizedSearch) ||
                (x.Email != null && x.Email.ToLower().Contains(normalizedSearch)));
        }

        if (!string.IsNullOrWhiteSpace(query.Email))
        {
            var normalizedEmail = query.Email.Trim().ToLowerInvariant();
            patientsQuery = patientsQuery.Where(x => x.Email != null && x.Email.ToLower().Contains(normalizedEmail));
        }

        if (!string.IsNullOrWhiteSpace(query.HealthInsurance))
        {
            var normalizedHI = query.HealthInsurance.Trim().ToLowerInvariant();
            patientsQuery = patientsQuery.Where(x => (x.HealthInsuranceRef != null ? x.HealthInsuranceRef.Name : x.HealthInsurance) != null && (x.HealthInsuranceRef != null ? x.HealthInsuranceRef.Name : x.HealthInsurance)!.ToLower().Contains(normalizedHI));
        }

        var total = await patientsQuery.CountAsync(cancellationToken);

        var sortBy = (query.SortBy ?? "name").ToLowerInvariant();
        var sortDesc = string.Equals(query.SortDirection, "desc", StringComparison.OrdinalIgnoreCase);

        IOrderedQueryable<Patient> ordered = sortBy switch
        {
            "cpf" => AppHelpers.OrderByKey(patientsQuery, sortDesc, x => x.Cpf),
            "phone" => AppHelpers.OrderByKey(patientsQuery, sortDesc, x => x.Phone),
            "email" => AppHelpers.OrderByKey(patientsQuery, sortDesc, x => x.Email ?? ""),
            "healthinsurance" => AppHelpers.OrderByKey(patientsQuery, sortDesc, x => (x.HealthInsuranceRef != null ? x.HealthInsuranceRef.Name : x.HealthInsurance) ?? ""),
            "createdat" => AppHelpers.OrderByKey(patientsQuery, sortDesc, x => x.CreatedAt),
            _ => AppHelpers.OrderByKey(patientsQuery, sortDesc, x => x.Name),
        };

        var patients = await ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var items = patients
            .Select(x => new PatientResponse(
                x.Id, x.Name, x.Cpf, x.BirthDate, x.Phone, x.Email,
                x.HealthInsuranceRef != null ? x.HealthInsuranceRef.Name : x.HealthInsurance, x.HealthInsuranceId,
                x.HealthInsuranceRef != null ? x.HealthInsuranceRef.Name : null,
                x.Notes, x.PatientAccessToken, ToDetails(x)))
            .ToList();

        return new PagedResult<PatientResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<PatientResponse> CreateAsync(CreatePatientRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var normalizedCpf = AppHelpers.NormalizeDigits(request.Cpf ?? "");
        if (!string.IsNullOrWhiteSpace(request.Cpf) && !AppHelpers.ValidateCpf(normalizedCpf))
            throw new InvalidOperationException("CPF invalido.");

        var exists = normalizedCpf.Length > 0 && await dbContext.Patients.AnyAsync(x => x.ClinicId == clinicId && x.Cpf == normalizedCpf && x.DeletedAt == null, cancellationToken);
        if (exists)
            throw new InvalidOperationException("Paciente ja cadastrado para esta clinica.");

        if (request.HealthInsuranceId.HasValue)
            _ = await InsuranceNameAsync(request.HealthInsuranceId, clinicId, cancellationToken)
                ?? throw new InvalidOperationException("Convenio invalido.");

        var patient = new Patient
        {
            ClinicId = clinicId,
            Name = request.Name,
            Cpf = normalizedCpf,
            BirthDate = request.BirthDate,
            Phone = request.Phone?.Trim() ?? "",
            Email = request.Email,
            HealthInsurance = request.HealthInsurance,
            HealthInsuranceId = request.HealthInsuranceId,
            Notes = request.Notes
        };
        ApplyDetails(patient, request.Details);
        patient.MedicalRecordNumber = $"P-{patient.Id:N}"[..14].ToUpperInvariant();

        dbContext.Patients.Add(patient);
        await dbContext.SaveChangesAsync(cancellationToken);

        var hiName = request.HealthInsuranceId.HasValue
            ? await dbContext.HealthInsurances.AsNoTracking()
                .Where(x => x.Id == request.HealthInsuranceId.Value)
                .Select(x => x.Name).FirstOrDefaultAsync(cancellationToken)
            : null;

        return new PatientResponse(patient.Id, patient.Name, patient.Cpf, patient.BirthDate, patient.Phone, patient.Email, hiName ?? patient.HealthInsurance, patient.HealthInsuranceId, hiName, patient.Notes, patient.PatientAccessToken, ToDetails(patient));
    }

    public async Task DeleteAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var patient = await dbContext.Patients
            .FirstOrDefaultAsync(x => x.Id == patientId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Paciente nao encontrado.");

        if (await dbContext.Payments.AnyAsync(p => p.ClinicId == clinicId && p.CreditRemaining > 0 &&
                p.Receivable!.PatientId == patientId, cancellationToken))
            throw new InvalidOperationException("O paciente ainda possui crédito disponível.");
        if (await dbContext.Receivables.AnyAsync(x => x.ClinicId == clinicId && x.DeletedAt == null &&
                x.Status != ReceivableStatus.Cancelled && x.OriginalAmount > x.ReceivedAmount &&
                (x.PatientId == patientId || (x.Appointment != null && x.Appointment.PatientId == patientId)), cancellationToken))
            throw new InvalidOperationException("Nao e possivel excluir paciente com pagamento pendente. Quite ou cancele as contas em aberto primeiro.");

        patient.DeletedAt = DateTimeOffset.UtcNow;
        patient.UpdatedAt = DateTimeOffset.UtcNow;

        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId,
            UserId = tenantProvider.UserId,
            Action = "patient.deleted",
            EntityName = nameof(Patient),
            EntityId = patient.Id,
            PayloadJson = JsonSerializer.Serialize(new { patient.Name, patient.Cpf })
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<PatientResponse> UpdateAsync(Guid patientId, UpdatePatientRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var patient = await dbContext.Patients.FirstOrDefaultAsync(x => x.Id == patientId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Paciente nao encontrado.");

        patient.Name = request.Name;
        patient.Phone = request.Phone?.Trim() ?? "";
        patient.Email = request.Email;
        var hiName = await InsuranceNameAsync(request.HealthInsuranceId, clinicId, cancellationToken);
        var linkChanged = request.HealthInsuranceId != patient.HealthInsuranceId;
        // Only a new link is checked: a patient may keep an insurance that was deleted later.
        if (linkChanged && request.HealthInsuranceId.HasValue && hiName is null)
            throw new InvalidOperationException("Convenio invalido.");
        // Older records hold the insurance only as text, so an omitted value must not erase it.
        if (linkChanged || request.HealthInsurance is not null)
            patient.HealthInsurance = string.IsNullOrWhiteSpace(request.HealthInsurance) ? hiName : request.HealthInsurance;
        patient.HealthInsuranceId = request.HealthInsuranceId;
        patient.Notes = request.Notes;
        ApplyDetails(patient, request.Details);
        patient.UpdatedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);

        return new PatientResponse(patient.Id, patient.Name, patient.Cpf, patient.BirthDate, patient.Phone, patient.Email, hiName ?? patient.HealthInsurance, patient.HealthInsuranceId, hiName, patient.Notes, patient.PatientAccessToken, ToDetails(patient));
    }

    private async Task<string?> InsuranceNameAsync(Guid? id, Guid clinicId, CancellationToken cancellationToken) =>
        id.HasValue
            ? await dbContext.HealthInsurances.AsNoTracking()
                .Where(x => x.Id == id.Value && x.ClinicId == clinicId && x.DeletedAt == null)
                .Select(x => x.Name).FirstOrDefaultAsync(cancellationToken)
            : null;

    private static void ApplyDetails(Patient patient, PatientDetails? details)
    {
        if (details is null) return;
        patient.SocialName = details.SocialName; patient.Rg = details.Rg; patient.Sex = details.Sex;
        patient.SecondaryPhone = details.SecondaryPhone; patient.CommercialPhone = details.CommercialPhone; patient.ContactName = details.ContactName;
        patient.HealthInsuranceNumber = details.HealthInsuranceNumber; patient.Cns = details.Cns;
        patient.IsVip = details.IsVip; patient.ExcludeFromMarketing = details.ExcludeFromMarketing; patient.ReceiveDirectMail = details.ReceiveDirectMail; patient.Tags = details.Tags;
        patient.ZipCode = details.ZipCode; patient.Street = details.Street; patient.Complement = details.Complement; patient.Neighborhood = details.Neighborhood;
        patient.City = details.City; patient.State = details.State; patient.Region = details.Region;
        patient.Company = details.Company; patient.Reference = details.Reference; patient.AcquisitionSource = details.AcquisitionSource; patient.ReferredBy = details.ReferredBy;
        patient.MaritalStatus = details.MaritalStatus; patient.Education = details.Education; patient.Profession = details.Profession; patient.Religion = details.Religion;
        patient.FatherName = details.FatherName; patient.MotherName = details.MotherName; patient.CompanionName = details.CompanionName;
        patient.ChildrenCount = details.ChildrenCount; patient.SpouseName = details.SpouseName;
    }

    private static PatientDetails ToDetails(Patient patient) => new(
        patient.SocialName, patient.Rg, patient.Sex,
        patient.SecondaryPhone, patient.CommercialPhone, patient.ContactName,
        patient.MedicalRecordNumber, patient.HealthInsuranceNumber, patient.Cns,
        patient.IsVip, patient.ExcludeFromMarketing, patient.ReceiveDirectMail, patient.Tags,
        patient.ZipCode, patient.Street, patient.Complement, patient.Neighborhood, patient.City, patient.State, patient.Region,
        patient.Company, patient.Reference, patient.AcquisitionSource, patient.ReferredBy,
        patient.MaritalStatus, patient.Education, patient.Profession, patient.Religion,
        patient.FatherName, patient.MotherName, patient.CompanionName, patient.ChildrenCount, patient.SpouseName);

    public async Task<IReadOnlyList<PatientDocumentResponse>> ListDocumentsAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var patientExists = await dbContext.Patients.AnyAsync(
            x => x.Id == patientId && x.ClinicId == clinicId && x.DeletedAt == null,
            cancellationToken);

        if (!patientExists)
        {
            throw new KeyNotFoundException("Paciente nao encontrado.");
        }

        return await dbContext.PatientDocuments.AsNoTracking()
            .Where(x => x.PatientId == patientId && x.ClinicId == clinicId && x.DeletedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new PatientDocumentResponse(
                x.Id,
                x.FileName,
                x.ContentType,
                x.SizeInBytes,
                x.StoragePath))
            .ToListAsync(cancellationToken);
    }

    public async Task<PatientDocumentResponse> UploadDocumentAsync(Guid patientId, CreatePatientDocumentRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var patientExists = await dbContext.Patients.AnyAsync(x => x.Id == patientId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken);
        if (!patientExists)
        {
            throw new KeyNotFoundException("Paciente nao encontrado.");
        }

        var storagePath = storageService.BuildPatientDocumentPath(clinicId, patientId, request.FileName);

        if (request.Content is not null)
            await storageService.UploadPatientDocumentAsync(storagePath, request.Content, request.ContentType, cancellationToken);

        var document = new PatientDocument
        {
            ClinicId = clinicId,
            PatientId = patientId,
            FileName = request.FileName,
            ContentType = request.ContentType,
            SizeInBytes = request.SizeInBytes,
            StoragePath = storagePath
        };

        dbContext.PatientDocuments.Add(document);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new PatientDocumentResponse(document.Id, document.FileName, document.ContentType, document.SizeInBytes, document.StoragePath);
    }

    public async Task<DownloadPatientDocumentResult> DownloadDocumentAsync(Guid patientId, Guid documentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var document = await dbContext.PatientDocuments.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Id == documentId &&
                     x.PatientId == patientId &&
                     x.ClinicId == clinicId &&
                     x.DeletedAt == null,
                cancellationToken)
            ?? throw new KeyNotFoundException("Documento do paciente nao encontrado.");

        var content = await storageService.DownloadPatientDocumentAsync(document.StoragePath, cancellationToken);
        return new DownloadPatientDocumentResult(content, document.ContentType, document.FileName);
    }

    public async Task DeleteDocumentAsync(Guid patientId, Guid documentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var document = await dbContext.PatientDocuments
            .FirstOrDefaultAsync(
                x => x.Id == documentId &&
                     x.PatientId == patientId &&
                     x.ClinicId == clinicId &&
                     x.DeletedAt == null,
                cancellationToken)
            ?? throw new KeyNotFoundException("Documento do paciente nao encontrado.");

        document.DeletedAt = DateTimeOffset.UtcNow;
        document.UpdatedAt = DateTimeOffset.UtcNow;

        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId,
            UserId = tenantProvider.UserId,
            Action = "patient_document.deleted",
            EntityName = nameof(PatientDocument),
            EntityId = document.Id,
            PayloadJson = JsonSerializer.Serialize(new
            {
                document.PatientId,
                document.FileName,
                document.StoragePath
            })
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }

}

public sealed class DoctorService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider,
    IPasswordHasher passwordHasher)
{
    public async Task<PagedResult<DoctorResponse>> ListAsync(DoctorQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var doctorsQuery = dbContext.Doctors.AsNoTracking()
            .Include(x => x.DoctorSpecialties).ThenInclude(x => x.Specialty)
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        var normalizedSearch = query.Search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedSearch))
        {
            doctorsQuery = doctorsQuery.Where(x =>
                x.Name.ToLower().Contains(normalizedSearch) ||
                x.Crm.Contains(normalizedSearch) ||
                x.DoctorSpecialties.Any(s => s.Specialty.Name.ToLower().Contains(normalizedSearch)) ||
                (x.Email != null && x.Email.ToLower().Contains(normalizedSearch)));
        }

        var total = await doctorsQuery.CountAsync(cancellationToken);

        var sortBy = (query.SortBy ?? "name").ToLowerInvariant();
        var sortDesc = string.Equals(query.SortDirection, "desc", StringComparison.OrdinalIgnoreCase);

        IOrderedQueryable<Doctor> ordered = sortBy switch
        {
            "crm" => AppHelpers.OrderByKey(doctorsQuery, sortDesc, x => x.Crm),
            "email" => AppHelpers.OrderByKey(doctorsQuery, sortDesc, x => x.Email ?? ""),
            "isactive" => AppHelpers.OrderByKey(doctorsQuery, sortDesc, x => x.IsActive),
            _ => AppHelpers.OrderByKey(doctorsQuery, sortDesc, x => x.Name),
        };

        var items = await ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var response = items.Select(d => ToResponse(d)).ToList();
        return new PagedResult<DoctorResponse>(response, query.Page, query.PageSize, total);
    }

    public async Task DeleteAsync(Guid doctorId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var doctor = await dbContext.Doctors
            .Include(x => x.DoctorSpecialties)
            .FirstOrDefaultAsync(x => x.Id == doctorId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Medico nao encontrado.");

        doctor.DeletedAt = DateTimeOffset.UtcNow;
        doctor.UpdatedAt = DateTimeOffset.UtcNow;

        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId,
            UserId = tenantProvider.UserId,
            Action = "doctor.deleted",
            EntityName = nameof(Doctor),
            EntityId = doctor.Id,
            PayloadJson = JsonSerializer.Serialize(new { doctor.Name })
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<DoctorResponse> CreateAsync(CreateDoctorRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var crmAlreadyExists = await dbContext.Doctors
            .IgnoreQueryFilters()
            .AnyAsync(x => x.ClinicId == clinicId && x.Crm == request.Crm, cancellationToken);
        if (crmAlreadyExists)
            throw new InvalidOperationException("CRM ja cadastrado para esta clinica.");

        var doctor = new Doctor
        {
            ClinicId = clinicId,
            Name = request.Name,
            Crm = request.Crm,
            Phone = request.Phone,
            Email = request.Email,
            ClinicSharePercentage = request.ClinicSharePercentage
        };

        if (request.SpecialtyIds?.Count > 0)
        {
            var requestedIds = request.SpecialtyIds.Distinct().ToList();
            var specialties = await dbContext.Specialties
                .Where(x => requestedIds.Contains(x.Id) && x.ClinicId == clinicId && x.DeletedAt == null)
                .ToListAsync(cancellationToken);

            if (specialties.Count != requestedIds.Count)
                throw new InvalidOperationException("Uma ou mais especialidades nao foram encontradas para esta clinica.");

            foreach (var s in specialties)
            {
                var doctorSpecialty = new DoctorSpecialty
                {
                    ClinicId = clinicId,
                    DoctorId = doctor.Id,
                    SpecialtyId = s.Id,
                    Doctor = doctor,
                    Specialty = s
                };
                doctor.DoctorSpecialties.Add(doctorSpecialty);
            }
        }

        dbContext.Doctors.Add(doctor);

        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            var existing = await dbContext.Users.IgnoreQueryFilters().AnyAsync(x => x.Email == request.Email, cancellationToken);
            if (!existing)
            {
                dbContext.Users.Add(new User
                {
                    ClinicId = clinicId,
                    Name = request.Name,
                    Email = request.Email,
                    PasswordHash = passwordHasher.Hash("mude2026"),
                    Role = UserRole.Doctor
                });
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(doctor);
    }

    public async Task<DoctorResponse> UpdateAsync(Guid doctorId, UpdateDoctorRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var doctor = await dbContext.Doctors
            .Include(x => x.DoctorSpecialties).ThenInclude(x => x.Specialty)
            .FirstOrDefaultAsync(x => x.Id == doctorId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Medico nao encontrado.");

        doctor.Name = request.Name;
        doctor.Phone = request.Phone;
        doctor.Email = request.Email;
        doctor.IsActive = request.IsActive;
        doctor.ClinicSharePercentage = request.ClinicSharePercentage;
        doctor.UpdatedAt = DateTimeOffset.UtcNow;

        if (request.SpecialtyIds is not null)
        {
            var requested = request.SpecialtyIds.ToHashSet();

            var specialties = await dbContext.Specialties
                .Where(x => requested.Contains(x.Id) && x.ClinicId == clinicId && x.DeletedAt == null)
                .ToListAsync(cancellationToken);

            if (specialties.Count != requested.Count)
                throw new InvalidOperationException("Uma ou mais especialidades nao foram encontradas para esta clinica.");

            var toRemove = doctor.DoctorSpecialties.Where(x => !requested.Contains(x.SpecialtyId)).ToList();
            foreach (var r in toRemove)
            {
                r.DeletedAt = DateTimeOffset.UtcNow;
            }

            var existingIds = doctor.DoctorSpecialties
                .Where(x => x.DeletedAt == null)
                .Select(x => x.SpecialtyId)
                .ToHashSet();
            var toAdd = requested.Where(id => !existingIds.Contains(id)).ToList();
            if (toAdd.Count > 0)
            {
                var deletedLinks = await dbContext.DoctorSpecialties.IgnoreQueryFilters()
                    .Where(x => x.DoctorId == doctor.Id && toAdd.Contains(x.SpecialtyId) && x.DeletedAt != null)
                    .ToListAsync(cancellationToken);

                foreach (var specialtyId in toAdd)
                {
                    var deletedLink = deletedLinks.FirstOrDefault(x => x.SpecialtyId == specialtyId);
                    if (deletedLink is not null)
                    {
                        deletedLink.DeletedAt = null;
                        deletedLink.Specialty = specialties.Single(x => x.Id == specialtyId);
                        continue;
                    }

                    var newLink = new DoctorSpecialty
                    {
                        ClinicId = clinicId,
                        DoctorId = doctor.Id,
                        SpecialtyId = specialtyId,
                        Doctor = doctor,
                        Specialty = specialties.Single(x => x.Id == specialtyId)
                    };
                    dbContext.DoctorSpecialties.Add(newLink);
                }
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(doctor);
    }

    private static DoctorResponse ToResponse(Doctor doctor)
    {
        var specialties = doctor.DoctorSpecialties?
            .Where(ds => ds.DeletedAt == null && ds.Specialty != null)
            .Select(ds => new SpecialtyItem(ds.Specialty.Id, ds.Specialty.Name))
            .ToList() ?? [];

        return new DoctorResponse(doctor.Id, doctor.Name, doctor.Crm, doctor.Phone, doctor.Email, doctor.IsActive, doctor.ClinicSharePercentage, specialties);
    }
}

public sealed class AppointmentService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider,
    IOutboxService outboxService,
    WhatsAppMessagingService whatsapp)
{
    public async Task<PagedResult<AppointmentResponse>> ListAsync(AppointmentQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var appointmentsQuery = dbContext.Appointments.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        if (query.Date is not null)
        {
            var bounds = await GetClinicDayBoundsAsync(clinicId, query.Date.Value, cancellationToken);
            appointmentsQuery = appointmentsQuery.Where(x => x.StartAt >= bounds.StartUtc && x.StartAt < bounds.EndUtc);
        }
        else if (query.DateFrom is not null)
        {
            var fromBounds = await GetClinicDayBoundsAsync(clinicId, query.DateFrom.Value, cancellationToken);
            appointmentsQuery = appointmentsQuery.Where(x => x.StartAt >= fromBounds.StartUtc);
            if (query.DateTo is not null)
            {
                var toBounds = await GetClinicDayBoundsAsync(clinicId, query.DateTo.Value, cancellationToken);
                appointmentsQuery = appointmentsQuery.Where(x => x.StartAt < toBounds.EndUtc);
            }
        }

        if (query.DoctorId is not null)
        {
            appointmentsQuery = appointmentsQuery.Where(x => x.DoctorId == query.DoctorId.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.Status) &&
            Enum.TryParse<AppointmentStatus>(query.Status, ignoreCase: true, out var parsedStatus))
        {
            appointmentsQuery = appointmentsQuery.Where(x => x.Status == parsedStatus);
        }

        var total = await appointmentsQuery.CountAsync(cancellationToken);
        var appointments = await appointmentsQuery
            .Include(x => x.AppointmentType)
            .Include(x => x.Patient)
            .Include(x => x.Doctor)
            .ThenInclude(x => x.DoctorSpecialties)
            .ThenInclude(x => x.Specialty)
            .OrderBy(x => x.StartAt)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var items = appointments.Select(x => ToResponse(x, x.Patient, x.Doctor)).ToList();

        return new PagedResult<AppointmentResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<AppointmentResponse> CreateAsync(CreateAppointmentRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var clinic = await dbContext.Clinics.FirstOrDefaultAsync(x => x.Id == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Clinica nao encontrada.");

        var patient = await dbContext.Patients.FirstOrDefaultAsync(x => x.Id == request.PatientId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken);
        var doctor = await dbContext.Doctors.FirstOrDefaultAsync(x => x.Id == request.DoctorId && x.ClinicId == clinicId && x.DeletedAt == null && x.IsActive, cancellationToken);
        var appointmentType = await dbContext.AppointmentTypes.FirstOrDefaultAsync(x => x.Id == request.AppointmentTypeId && x.ClinicId == clinicId, cancellationToken);

        if (patient is null || doctor is null || appointmentType is null)
        {
            throw new InvalidOperationException("Paciente ou medico invalido.");
        }

        var endAt = request.StartAt.AddMinutes(request.DurationMinutes == 0 ? 30 : request.DurationMinutes);
        ValidateBusinessHours(clinic, request.StartAt, endAt);

        var conflict = await dbContext.Appointments.AnyAsync(x =>
            x.ClinicId == clinicId &&
            x.DoctorId == request.DoctorId &&
            x.PatientId == request.PatientId &&
            x.DeletedAt == null &&
            x.Status != AppointmentStatus.Cancelled &&
            request.StartAt < x.EndAt &&
            endAt > x.StartAt, cancellationToken);

        if (conflict)
        {
            throw new InvalidOperationException("Conflito de horario para o medico selecionado.");
        }

        var appointment = new Appointment
        {
            ClinicId = clinicId,
            PatientId = request.PatientId,
            DoctorId = request.DoctorId,
            StartAt = request.StartAt,
            EndAt = endAt,
            Notes = request.Notes,
            AppointmentTypeId = request.AppointmentTypeId,
            AppointmentType = appointmentType,
            Amount = request.Amount,
            Source = request.Source
        };

        const decimal depositAmount = 60m;
        var payments = request.Payments ?? [];
        if (payments.Any(x => x is null || !Enum.IsDefined(x.PaymentMethod) || x.Amount <= 0 ||
            x.Amount > request.Amount || decimal.Round(x.Amount, 2) != x.Amount))
            throw new InvalidOperationException("Confira o valor e a forma de cada pagamento.");
        if (payments.Count(x => x.IsReservationDeposit) > 1 || payments.Any(x => x.IsReservationDeposit && x.Amount != depositAmount))
            throw new InvalidOperationException("Marque apenas um pagamento de R$ 60,00 como confirmação de consulta.");
        if (payments.Sum(x => x.Amount) > request.Amount)
            throw new InvalidOperationException("Os pagamentos excedem o valor da consulta.");

        dbContext.Appointments.Add(appointment);

        if (request.Amount > 0)
        {
            var receivable = new Receivable
            {
                ClinicId = clinicId,
                Appointment = appointment,
                AppointmentId = appointment.Id,
                OriginalAmount = request.Amount,
                ReceivedAmount = 0,
                Status = ReceivableStatus.Pending,
                DueDate = request.StartAt,
                Description = $"Consulta {appointmentType.Name}",
                ProfessionalId = doctor!.Id,
                ClinicSharePercentage = doctor.ClinicSharePercentage
            };
            dbContext.Receivables.Add(receivable);
            foreach (var entry in payments)
            {
                var payment = new Payment
                {
                    ClinicId = clinicId, ReceivableId = receivable.Id, Amount = entry.Amount,
                    PaymentMethod = entry.PaymentMethod, FundsRecipient = entry.PaymentMethod is PaymentMethod.CreditCard or PaymentMethod.DebitCard
                        ? FundsRecipient.Owner : FundsRecipient.Clinic
                };
                FinancialService.ApplySplit(payment, receivable);
                receivable.ReceivedAmount += entry.Amount;
                receivable.Status = request.Amount == receivable.ReceivedAmount ? ReceivableStatus.Paid : ReceivableStatus.Partial;
                dbContext.Payments.Add(payment);
                if (!entry.IsReservationDeposit) continue;
                dbContext.PatientCareRecords.Add(new PatientCareRecord
                {
                    ClinicId = clinicId, PatientId = patient.Id, AppointmentId = appointment.Id,
                    Source = "reservas", PaymentId = payment.Id, Revision = 1,
                    Date = PatientCareService.Local(payment.PaidAt, AppHelpers.ResolveTimeZone(clinic.Timezone))
                });
            }
        }

        await outboxService.EnqueueAsync(clinicId, "appointment.created", new
        {
            appointment.Id,
            appointment.PatientId,
            appointment.DoctorId,
            appointment.StartAt
        }, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(appointment, patient, doctor);
    }

    public async Task<IReadOnlyList<AppointmentResponse>> CreateGroupAsync(CreateGroupAppointmentRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var patientIds = request.PatientIds.Distinct().ToList();
        if (patientIds.Count < 2 || patientIds.Count != request.PatientIds.Count)
            throw new InvalidOperationException("Informe ao menos dois pacientes distintos.");

        var clinic = await dbContext.Clinics.FirstOrDefaultAsync(x => x.Id == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Clinica nao encontrada.");
        var patients = await dbContext.Patients.Where(x => patientIds.Contains(x.Id) && x.ClinicId == clinicId && x.DeletedAt == null).ToListAsync(cancellationToken);
        var doctor = await dbContext.Doctors.FirstOrDefaultAsync(x => x.Id == request.DoctorId && x.ClinicId == clinicId && x.DeletedAt == null && x.IsActive, cancellationToken);
        var appointmentType = await dbContext.AppointmentTypes.FirstOrDefaultAsync(x => x.Id == request.AppointmentTypeId && x.ClinicId == clinicId, cancellationToken);
        if (patients.Count != patientIds.Count || doctor is null || appointmentType is null)
            throw new InvalidOperationException("Paciente ou medico invalido.");

        var endAt = request.StartAt.AddMinutes(request.DurationMinutes == 0 ? 30 : request.DurationMinutes);
        ValidateBusinessHours(clinic, request.StartAt, endAt);
        var conflict = await dbContext.Appointments.AnyAsync(x =>
            x.ClinicId == clinicId && x.DoctorId == request.DoctorId && patientIds.Contains(x.PatientId) && x.DeletedAt == null &&
            x.Status != AppointmentStatus.Cancelled && request.StartAt < x.EndAt && endAt > x.StartAt,
            cancellationToken);
        if (conflict)
            throw new InvalidOperationException("Conflito de horario para o medico selecionado.");

        var groupId = Guid.NewGuid();
        var appointments = patients.Select(patient => new Appointment
        {
            ClinicId = clinicId,
            AppointmentGroupId = groupId,
            PatientId = patient.Id,
            Patient = patient,
            DoctorId = doctor.Id,
            Doctor = doctor,
            StartAt = request.StartAt,
            EndAt = endAt,
            Notes = request.Notes,
            AppointmentTypeId = appointmentType.Id,
            AppointmentType = appointmentType,
            Amount = request.Amount
        }).ToList();

        dbContext.Appointments.AddRange(appointments);
        foreach (var appointment in appointments)
        {
            if (request.Amount > 0)
            {
                dbContext.Receivables.Add(new Receivable
                {
                    ClinicId = clinicId,
                    Appointment = appointment,
                    AppointmentId = appointment.Id,
                    OriginalAmount = request.Amount,
                    Status = ReceivableStatus.Pending,
                    DueDate = request.StartAt,
                    Description = $"Consulta {appointmentType.Name}",
                    ProfessionalId = doctor.Id,
                    ClinicSharePercentage = doctor.ClinicSharePercentage
                });
            }
            await outboxService.EnqueueAsync(clinicId, "appointment.created", new { appointment.Id, appointment.PatientId, appointment.DoctorId, appointment.StartAt }, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return appointments.Select(x => ToResponse(x, x.Patient, doctor)).ToList();
    }

    public async Task<AppointmentResponse> UpdateAsync(Guid appointmentId, UpdateAppointmentRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var appointment = await dbContext.Appointments
            .Include(x => x.AppointmentType)
            .Include(x => x.Patient)
            .Include(x => x.Doctor)
            .ThenInclude(x => x.DoctorSpecialties)
            .ThenInclude(x => x.Specialty)
            .FirstOrDefaultAsync(x => x.Id == appointmentId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Consulta nao encontrada.");

        if (appointment.Status == AppointmentStatus.Cancelled)
        {
            throw new InvalidOperationException("Nao e possivel editar uma consulta cancelada.");
        }

        var receivable = await dbContext.Receivables
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.DeletedAt == null, cancellationToken);

        if (request.DoctorId.HasValue || request.StartAt.HasValue || request.DurationMinutes.HasValue)
        {
            var targetDoctorId = request.DoctorId ?? appointment.DoctorId;
            var targetStartAt = request.StartAt ?? appointment.StartAt;
            var targetDuration = request.DurationMinutes ?? (int)(appointment.EndAt - appointment.StartAt).TotalMinutes;
            var targetEndAt = targetStartAt.AddMinutes(targetDuration);

            if (targetDoctorId != appointment.DoctorId || targetStartAt != appointment.StartAt || targetDuration != (int)(appointment.EndAt - appointment.StartAt).TotalMinutes)
            {
                var clinic = await dbContext.Clinics.FirstOrDefaultAsync(x => x.Id == clinicId && x.DeletedAt == null, cancellationToken)
                    ?? throw new KeyNotFoundException("Clinica nao encontrada.");

                ValidateBusinessHours(clinic, targetStartAt, targetEndAt);

                var conflict = await dbContext.Appointments.AnyAsync(x =>
                    x.ClinicId == clinicId &&
                    x.DoctorId == targetDoctorId &&
                    x.Id != appointmentId &&
                    x.PatientId == appointment.PatientId &&
                    x.DeletedAt == null &&
                    x.Status != AppointmentStatus.Cancelled &&
                    targetStartAt < x.EndAt &&
                    targetEndAt > x.StartAt, cancellationToken);

                if (conflict)
                {
                    throw new InvalidOperationException("Conflito de horario para o medico selecionado.");
                }

                appointment.DoctorId = targetDoctorId;
                appointment.Doctor = await dbContext.Doctors.FirstAsync(x => x.Id == targetDoctorId && x.ClinicId == clinicId, cancellationToken);
                if (appointment.StartAt != targetStartAt) appointment.RescheduledAt = DateTimeOffset.UtcNow;
                appointment.StartAt = targetStartAt;
                appointment.EndAt = targetEndAt;

                if (receivable is not null)
                {
                    receivable.DueDate = targetStartAt;
                    receivable.ProfessionalId = appointment.Doctor.Id;
                    receivable.ClinicSharePercentage = appointment.Doctor.ClinicSharePercentage;
                    receivable.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
        }

        if (request.Notes is not null)
            appointment.Notes = request.Notes;

        if (request.AppointmentTypeId.HasValue && request.AppointmentTypeId.Value != appointment.AppointmentTypeId)
        {
            var appointmentType = await dbContext.AppointmentTypes.FirstOrDefaultAsync(x => x.Id == request.AppointmentTypeId.Value && x.ClinicId == clinicId, cancellationToken)
                ?? throw new KeyNotFoundException("Tipo de consulta nao encontrado.");
            appointment.AppointmentTypeId = appointmentType.Id;
            appointment.AppointmentType = appointmentType;
            if (receivable is not null)
            {
                receivable.Description = $"Consulta {appointmentType.Name}";
                receivable.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        if (request.Amount.HasValue && request.Amount.Value != appointment.Amount)
        {
            var amount = request.Amount.Value;
            if (receivable is null && amount > 0)
            {
                receivable = new Receivable
                {
                    ClinicId = clinicId,
                    AppointmentId = appointment.Id,
                    OriginalAmount = amount,
                    Status = ReceivableStatus.Pending,
                    DueDate = appointment.StartAt,
                    Description = $"Consulta {appointment.AppointmentType.Name}",
                    ProfessionalId = appointment.DoctorId,
                    ClinicSharePercentage = appointment.Doctor?.ClinicSharePercentage ?? 100m
                };
                dbContext.Receivables.Add(receivable);
            }
            else if (receivable is not null)
            {
                if (amount < receivable.ReceivedAmount)
                    throw new InvalidOperationException("Valor nao pode ser reduzido abaixo do valor ja recebido.");

                receivable.OriginalAmount = amount;
                receivable.Status = amount == 0
                    ? ReceivableStatus.Cancelled
                    : receivable.ReceivedAmount == amount
                        ? ReceivableStatus.Paid
                        : receivable.ReceivedAmount > 0 ? ReceivableStatus.Partial : ReceivableStatus.Pending;
                receivable.UpdatedAt = DateTimeOffset.UtcNow;
            }

            appointment.Amount = amount;
        }

        appointment.UpdatedAt = DateTimeOffset.UtcNow;

        await outboxService.EnqueueAsync(clinicId, "appointment.updated", new
        {
            appointment.Id,
            appointment.PatientId,
            appointment.DoctorId,
            appointment.StartAt
        }, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(appointment, appointment.Patient, appointment.Doctor);
    }

    public async Task<AppointmentResponse> ConfirmAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var (appointment, patient, doctor) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        if (appointment.Status != AppointmentStatus.Scheduled)
            throw new InvalidOperationException($"Nao e possivel confirmar um agendamento no status {appointment.Status}.");
        appointment.ConfirmationStatus = ConfirmationStatus.Confirmed;
        appointment.Status = AppointmentStatus.Confirmed;
        appointment.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        if (patient is not null)
        {
            try { await whatsapp.SendAppointmentConfirmationAsync(appointment, patient, cancellationToken); }
            catch (Exception ex) { /* ponytail: log via ILogger when DI available */ _ = ex; }
        }

        return ToResponse(appointment, patient, doctor);
    }

    public async Task<AppointmentResponse> CancelAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var (appointment, patient, doctor) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        appointment.CancelledAt ??= DateTimeOffset.UtcNow;
        appointment.Status = AppointmentStatus.Cancelled;
        appointment.UpdatedAt = DateTimeOffset.UtcNow;

        var receivable = await dbContext.Receivables
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.DeletedAt == null, cancellationToken);
        if (receivable is not null && receivable.Status != ReceivableStatus.Paid)
        {
            receivable.Status = ReceivableStatus.Cancelled;
            receivable.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await outboxService.EnqueueAsync(appointment.ClinicId, "appointment.cancelled", new
        {
            appointment.Id,
            appointment.PatientId,
            appointment.StartAt
        }, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);

        if (patient is not null)
        {
            try { await whatsapp.SendAppointmentCancellationAsync(appointment, patient, cancellationToken); }
            catch (Exception ex) { _ = ex; }
        }

        return ToResponse(appointment, patient, doctor);
    }

    public async Task<AppointmentResponse> MarkInProgressAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var (appointment, patient, doctor) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        if (appointment.Status is not (AppointmentStatus.Scheduled or AppointmentStatus.Confirmed))
            throw new InvalidOperationException($"Nao e possivel iniciar um agendamento no status {appointment.Status}.");
        appointment.Status = AppointmentStatus.InProgress;
        appointment.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(appointment, patient, doctor);
    }

    public async Task<AppointmentResponse> CompleteAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var (appointment, patient, doctor) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        if (appointment.Status != AppointmentStatus.InProgress)
            throw new InvalidOperationException($"Nao e possivel finalizar um agendamento no status {appointment.Status}.");
        appointment.Status = AppointmentStatus.Completed;
        appointment.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(appointment, patient, doctor);
    }

    public async Task<AppointmentResponse> MarkNoShowAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var (appointment, patient, doctor) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        if (appointment.Status is not (AppointmentStatus.Scheduled or AppointmentStatus.Confirmed or AppointmentStatus.InProgress))
            throw new InvalidOperationException($"Nao e possivel marcar no-show de um agendamento no status {appointment.Status}.");
        appointment.Status = AppointmentStatus.NoShow;
        appointment.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(appointment, patient, doctor);
    }

    public async Task DeleteAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var (appointment, _, _) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        if (await dbContext.ClinicalRecords.AnyAsync(x => x.AppointmentId == appointmentId && x.ClinicId == appointment.ClinicId, cancellationToken))
            throw new InvalidOperationException("Agendamento com prontuario nao pode ser excluido. Utilize a correcao de status.");

        var receivable = await dbContext.Receivables.FirstOrDefaultAsync(x =>
            x.AppointmentId == appointmentId && x.ClinicId == appointment.ClinicId, cancellationToken);
        if (receivable is not null)
        {
            if (receivable.ReceivedAmount > 0 || await dbContext.Payments.AnyAsync(x => x.ReceivableId == receivable.Id && x.ClinicId == appointment.ClinicId, cancellationToken))
                throw new InvalidOperationException("Agendamento com pagamento registrado nao pode ser excluido. Utilize a correcao de status.");
            if (await dbContext.PaymentIntents.AnyAsync(x => x.ReceivableId == receivable.Id && x.ClinicId == appointment.ClinicId &&
                (x.Status == PaymentIntentStatus.Created || x.Status == PaymentIntentStatus.Processing), cancellationToken))
                throw new InvalidOperationException("Cancele a cobranca em andamento antes de excluir o agendamento.");
            receivable.Status = ReceivableStatus.Cancelled;
            receivable.UpdatedAt = DateTimeOffset.UtcNow;
        }
        appointment.DeletedAt = DateTimeOffset.UtcNow;
        appointment.UpdatedAt = appointment.DeletedAt.Value;
        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = appointment.ClinicId,
            UserId = tenantProvider.UserId,
            Action = "appointment.deleted",
            EntityName = nameof(Appointment),
            EntityId = appointment.Id,
            PayloadJson = JsonSerializer.Serialize(new { appointment.PatientId, appointment.DoctorId, appointment.StartAt, status = appointment.Status.ToString() })
        });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<AppointmentResponse> UpdateStatusAsync(Guid appointmentId, UpdateAppointmentStatusRequest request, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.Status))
            throw new InvalidOperationException("Status de consulta invalido.");
        var (appointment, patient, doctor) = await FindAppointmentWithDetailsAsync(appointmentId, cancellationToken);
        var previousStatus = appointment.Status;
        if (previousStatus == request.Status) return ToResponse(appointment, patient, doctor);

        if (previousStatus == AppointmentStatus.Cancelled && request.Status != AppointmentStatus.Cancelled)
        {
            var conflict = await dbContext.Appointments.AnyAsync(x =>
                x.ClinicId == appointment.ClinicId && x.Id != appointment.Id &&
                x.DoctorId == appointment.DoctorId && x.PatientId == appointment.PatientId &&
                x.Status != AppointmentStatus.Cancelled &&
                appointment.StartAt < x.EndAt && appointment.EndAt > x.StartAt, cancellationToken);
            if (conflict) throw new InvalidOperationException("Conflito de horario para o paciente selecionado.");
        }

        var receivable = await dbContext.Receivables.FirstOrDefaultAsync(x =>
            x.AppointmentId == appointmentId && x.ClinicId == appointment.ClinicId, cancellationToken);
        if (receivable is not null)
        {
            if (request.Status == AppointmentStatus.Cancelled && receivable.Status != ReceivableStatus.Paid)
                receivable.Status = ReceivableStatus.Cancelled;
            else if (previousStatus == AppointmentStatus.Cancelled && appointment.Amount > 0)
                receivable.Status = receivable.ReceivedAmount >= receivable.OriginalAmount
                    ? ReceivableStatus.Paid
                    : receivable.ReceivedAmount > 0 ? ReceivableStatus.Partial : ReceivableStatus.Pending;
            receivable.UpdatedAt = DateTimeOffset.UtcNow;
        }
        appointment.CancelledAt = request.Status == AppointmentStatus.Cancelled ? DateTimeOffset.UtcNow : null;
        appointment.Status = request.Status;
        appointment.UpdatedAt = DateTimeOffset.UtcNow;
        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = appointment.ClinicId,
            UserId = tenantProvider.UserId,
            Action = "appointment.status_changed",
            EntityName = nameof(Appointment),
            EntityId = appointment.Id,
            PayloadJson = JsonSerializer.Serialize(new { previousStatus = previousStatus.ToString(), status = request.Status.ToString() })
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(appointment, patient, doctor);
    }

    private async Task<(Appointment, Patient?, Doctor?)> FindAppointmentWithDetailsAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var appointment = await dbContext.Appointments
            .Include(x => x.AppointmentType)
            .Include(x => x.Patient)
            .Include(x => x.Doctor)
            .ThenInclude(x => x.DoctorSpecialties)
            .ThenInclude(x => x.Specialty)
            .FirstOrDefaultAsync(x => x.Id == appointmentId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Consulta nao encontrada.");
        return (appointment, appointment.Patient, appointment.Doctor);
    }

    private async Task<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> GetClinicDayBoundsAsync(Guid clinicId, DateOnly date, CancellationToken cancellationToken)
    {
        var clinic = await dbContext.Clinics.FirstAsync(x => x.Id == clinicId, cancellationToken);
        var zone = AppHelpers.ResolveTimeZone(clinic.Timezone);
        var localStart = new DateTime(date.Year, date.Month, date.Day, 0, 0, 0, DateTimeKind.Unspecified);
        var localEnd = localStart.AddDays(1);
        return (
            new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localStart, zone)),
            new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone)));
    }

    private static void ValidateBusinessHours(Clinic clinic, DateTimeOffset startAt, DateTimeOffset endAt)
    {
        var zone = AppHelpers.ResolveTimeZone(clinic.Timezone);
        var localStart = TimeZoneInfo.ConvertTime(startAt, zone);
        var localEnd = TimeZoneInfo.ConvertTime(endAt, zone);
        var hours = JsonSerializer.Deserialize<BusinessHoursWindow>(
                        clinic.BusinessHoursJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ??
                    new BusinessHoursWindow("08:00", "18:00");
        var startOfBusiness = TimeOnly.Parse(hours.Start ?? "08:00");
        var endOfBusiness = TimeOnly.Parse(hours.End ?? "18:00");

        if (localStart.TimeOfDay < startOfBusiness.ToTimeSpan() || localEnd.TimeOfDay > endOfBusiness.ToTimeSpan())
        {
            throw new InvalidOperationException(
                $"Consulta fora do expediente da clinica ({startOfBusiness:HH:mm} as {endOfBusiness:HH:mm}, {clinic.Timezone}). " +
                $"Horario solicitado: {localStart:dd/MM/yyyy HH:mm} a {localEnd:dd/MM/yyyy HH:mm}. " +
                "Ajuste o inicio ou a duracao para que a consulta termine dentro do expediente.");
        }
    }

    private static AppointmentResponse ToResponse(Appointment appointment, Patient? patient = null, Doctor? doctor = null)
    {
        var specialties = doctor?.DoctorSpecialties?
            .Where(ds => ds.Specialty != null)
            .Select(ds => new SpecialtyItem(ds.Specialty.Id, ds.Specialty.Name))
            .ToList();

        return new(
            appointment.Id,
            appointment.AppointmentGroupId,
            appointment.PatientId,
            appointment.DoctorId,
            appointment.StartAt,
            appointment.EndAt,
            appointment.Status,
            appointment.ConfirmationStatus,
            appointment.Source,
            appointment.AppointmentTypeId,
            appointment.AppointmentType.Name,
            appointment.Amount,
            appointment.Notes,
            patient?.Name,
            patient?.Phone,
            doctor?.Name,
            specialties);
    }

    private sealed record BusinessHoursWindow(string? Start, string? End);
}

public sealed partial class FinancialService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    public async Task<PagedReceivableResponse> ListReceivablesAsync(FinancialQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var receivablesQuery = dbContext.VisibleReceivables(tenantProvider).AsNoTracking();
        if (query.Period == ReceivablePeriod.Custom && query.DateFrom > query.DateTo)
            throw new InvalidOperationException("A data inicial deve ser anterior ou igual à data final.");
        var period = await FinancialDateRange.CreateAsync(dbContext, clinicId, query.DateFrom, query.DateTo,
            query.Period == ReceivablePeriod.CurrentMonth, query.Period.HasValue || tenantProvider.Role == UserRole.Doctor, cancellationToken);
        if (period.Start.HasValue) receivablesQuery = receivablesQuery.Where(r => r.DueDate >= period.Start.Value);
        if (period.End.HasValue) receivablesQuery = receivablesQuery.Where(r => r.DueDate < period.End.Value);

        ReceivablePeriodTotals? periodTotals = null;
        if (query.Period.HasValue)
        {
            var amounts = await receivablesQuery.Where(r => r.Status != ReceivableStatus.Cancelled &&
                    !r.Payments.Any(p => p.CreditRemaining != null))
                .GroupBy(r => r.ClinicId)
                .Select(g => new { Billed = g.Sum(r => r.OriginalAmount), Outstanding = g.Sum(r => r.OriginalAmount - r.ReceivedAmount) })
                .SingleOrDefaultAsync(cancellationToken);
            var payments = period.ByPaymentDate(dbContext.VisiblePayments(tenantProvider));
            var paymentTotals = await payments.Where(p => p.Status == PaymentStatus.Paid)
                .GroupBy(p => p.ClinicId)
                .Select(g => new
                {
                    Received = g.Sum(p => p.Amount),
                    ProfessionalPayoutOutstanding = g.Sum(p => p.ProfessionalPaidAt == null ? p.ProfessionalPayableAmount : 0m)
                })
                .SingleOrDefaultAsync(cancellationToken);
            var billed = amounts?.Billed ?? 0;
            var outstanding = amounts?.Outstanding ?? 0;
            periodTotals = new(period.DateFrom, period.DateTo, billed, paymentTotals?.Received ?? 0, outstanding,
                billed - outstanding, paymentTotals?.ProfessionalPayoutOutstanding ?? 0);
        }

        if (!string.IsNullOrWhiteSpace(query.Status) &&
            Enum.TryParse<ReceivableStatus>(query.Status, ignoreCase: true, out var parsedStatus))
        {
            receivablesQuery = receivablesQuery.Where(x => x.Status == parsedStatus);
        }

        if (!string.IsNullOrWhiteSpace(query.PatientName))
        {
            var patientName = query.PatientName.Trim().ToLowerInvariant();
            receivablesQuery = receivablesQuery.Where(x =>
                x.Patient != null ? x.Patient.Name.ToLower().Contains(patientName) :
                x.Appointment != null && x.Appointment.Patient != null && x.Appointment.Patient.Name.ToLower().Contains(patientName));
        }

        var total = await receivablesQuery.CountAsync(cancellationToken);
        var items = await receivablesQuery
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => new ReceivableResponse(
                x.Id,
                x.AppointmentId,
                x.OriginalAmount,
                x.ReceivedAmount,
                x.OriginalAmount - x.ReceivedAmount,
                x.Status,
                x.DueDate,
                x.PatientId ?? (x.Appointment != null ? x.Appointment.PatientId : null),
                x.Patient != null ? x.Patient.Name : x.Appointment != null && x.Appointment.Patient != null ? x.Appointment.Patient.Name : null,
                x.Description,
                x.Appointment != null ? x.Appointment.StartAt : null,
                x.Appointment != null ? x.Appointment.AppointmentType.Name : null,
                x.Appointment != null ? x.Appointment.Status : null,
                x.Appointment != null ? x.Appointment.DoctorId : null,
                x.Appointment != null && x.Appointment.Doctor != null ? x.Appointment.Doctor.Name : null))
            .ToListAsync(cancellationToken);

        return new(items, query.Page, query.PageSize, total, periodTotals);
    }

    public async Task<PagedResult<PaymentResponse>> ListPaymentsAsync(PaymentQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var period = await FinancialDateRange.CreateAsync(dbContext, clinicId, query.DateFrom, query.DateTo,
            false, tenantProvider.Role == UserRole.Doctor, cancellationToken);
        var paymentsQuery = period.ByPaymentDate(dbContext.VisiblePayments(tenantProvider).AsNoTracking());

        if (query.ReceivableId.HasValue)
        {
            paymentsQuery = paymentsQuery.Where(x => x.ReceivableId == query.ReceivableId.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.DestinationBank))
            paymentsQuery = paymentsQuery.Where(x => x.DestinationBank == query.DestinationBank.Trim());

        var total = await paymentsQuery.CountAsync(cancellationToken);
        var items = await paymentsQuery
            .OrderByDescending(x => x.PaidAt)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => new PaymentResponse(
                x.Id,
                x.ReceivableId,
                x.Amount,
                x.PaymentMethod,
                x.PaidAt,
                x.Status,
                x.Receivable != null && x.Receivable.Patient != null ? x.Receivable.Patient.Name : x.Receivable != null && x.Receivable.Appointment != null && x.Receivable.Appointment.Patient != null ? x.Receivable.Appointment.Patient.Name : null,
                x.DestinationBank,
                x.FundsRecipient,
                x.ClinicRevenueAmount,
                x.ProfessionalPayableAmount,
                x.CreditApplied,
                x.CreditRemaining))
            .ToListAsync(cancellationToken);

        return new PagedResult<PaymentResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<ReceivableResponse> CreateManualReceivableAsync(CreateManualReceivableRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        if (request.GenerateCredit && (request.PatientId is null || request.Amount <= 0 || decimal.Round(request.Amount, 2) != request.Amount))
            throw new InvalidOperationException("Informe o paciente e um valor válido para gerar crédito.");

        var patient = request.PatientId.HasValue
            ? await dbContext.Patients.FirstOrDefaultAsync(x => x.Id == request.PatientId.Value && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
                ?? throw new KeyNotFoundException("Paciente nao encontrado.")
            : null;

        var receivable = new Receivable
        {
            ClinicId = clinicId,
            AppointmentId = null,
            PatientId = patient?.Id,
            OriginalAmount = request.Amount,
            ReceivedAmount = request.Amount,
            Status = ReceivableStatus.Paid,
            DueDate = request.DueDate ?? DateTimeOffset.UtcNow,
            Description = request.GenerateCredit ? "Crédito antecipado do paciente" : request.Description
        };

        dbContext.Receivables.Add(receivable);

        var payment = new Payment
        {
            ClinicId = clinicId,
            ReceivableId = receivable.Id,
            Amount = request.Amount,
            PaymentMethod = request.PaymentMethod,
            PaidAt = request.PaidAt ?? DateTimeOffset.UtcNow,
            DestinationBank = request.DestinationBank?.Trim(),
            FundsRecipient = request.PaymentMethod is PaymentMethod.CreditCard or PaymentMethod.DebitCard ? FundsRecipient.Owner : request.FundsRecipient,
            Notes = request.Notes
        };
        if (request.GenerateCredit)
        {
            payment.CreditRemaining = payment.Amount;
            AuditCredit(payment, "patient-credit.created");
        }
        else ApplySplit(payment, receivable);

        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new ReceivableResponse(
            receivable.Id,
            receivable.AppointmentId,
            receivable.OriginalAmount,
            receivable.ReceivedAmount,
            receivable.OriginalAmount - receivable.ReceivedAmount,
            receivable.Status,
            receivable.DueDate, patient?.Id, patient?.Name, receivable.Description);
    }

    public async Task<PaymentResponse> CreatePaymentAsync(CreatePaymentRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var receivable = await dbContext.Receivables
            .FirstOrDefaultAsync(x => x.Id == request.ReceivableId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Conta a receber nao encontrada.");

        if (receivable.Status == ReceivableStatus.Cancelled)
            throw new InvalidOperationException("Nao e possivel pagar uma conta a receber cancelada.");

        if (request.Amount < 0 || request.CreditAmount < 0 || (request.Amount == 0 && request.CreditAmount == 0) ||
            decimal.Round(request.CreditAmount, 2) != request.CreditAmount || decimal.Round(request.Amount, 2) != request.Amount)
            throw new InvalidOperationException("Informe um valor válido para o pagamento.");
        var outstanding = receivable.OriginalAmount - receivable.ReceivedAmount;
        if (request.Amount > outstanding || request.CreditAmount > outstanding - request.Amount)
        {
            throw new InvalidOperationException("Pagamento excede o saldo em aberto.");
        }

        Payment? applied = null;
        if (request.CreditAmount > 0)
            applied = await ApplyCreditAsync(receivable, request, cancellationToken);

        var newReceivedAmount = receivable.ReceivedAmount + request.Amount + request.CreditAmount;
        receivable.ReceivedAmount = newReceivedAmount;
        receivable.Status = newReceivedAmount == receivable.OriginalAmount ? ReceivableStatus.Paid : ReceivableStatus.Partial;
        receivable.UpdatedAt = DateTimeOffset.UtcNow;

        if (request.Amount == 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return PaymentResult(applied!);
        }

        var payment = new Payment
        {
            ClinicId = clinicId,
            ReceivableId = receivable.Id,
            Amount = request.Amount,
            PaymentMethod = request.PaymentMethod,
            PaidAt = request.PaidAt ?? DateTimeOffset.UtcNow,
            DestinationBank = request.DestinationBank?.Trim(),
            FundsRecipient = request.PaymentMethod is PaymentMethod.CreditCard or PaymentMethod.DebitCard ? FundsRecipient.Owner : request.FundsRecipient,
            Notes = request.Notes
        };
        ApplySplit(payment, receivable);

        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync(cancellationToken);

        return PaymentResult(payment);
    }

    private static PaymentResponse PaymentResult(Payment payment) =>
        new(payment.Id, payment.ReceivableId, payment.Amount, payment.PaymentMethod, payment.PaidAt, payment.Status,
            DestinationBank: payment.DestinationBank, FundsRecipient: payment.FundsRecipient, ClinicRevenueAmount: payment.ClinicRevenueAmount,
            ProfessionalPayableAmount: payment.ProfessionalPayableAmount, CreditApplied: payment.CreditApplied, CreditRemaining: payment.CreditRemaining);

    public async Task DeleteReceivableAsync(Guid id, string adminPassword, IPasswordHasher passwordHasher, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var admins = await dbContext.Users.Where(x => x.ClinicId == clinicId && x.Role == UserRole.Admin && x.IsActive && x.DeletedAt == null).ToListAsync(cancellationToken);
        var admin = string.IsNullOrEmpty(adminPassword) ? null : admins.FirstOrDefault(x => passwordHasher.Verify(adminPassword, x.PasswordHash));
        if (admin == null) throw new InvalidOperationException("Senha de administrador inválida.");
        var receivable = await dbContext.Receivables.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Conta a receber não encontrada.");
        var payments = await dbContext.Payments.Where(x => x.ClinicId == clinicId && x.ReceivableId == id && x.DeletedAt == null).ToListAsync(cancellationToken);
        if (payments.Any(x => x.CreditApplied > 0 || x.CreditRemaining < x.Amount))
            throw new InvalidOperationException("Desfaça os abatimentos de crédito antes de excluir a conta.");
        if (payments.Any(x => x.ProfessionalPaidAt != null || x.OwnerSettledAt != null))
            throw new InvalidOperationException("Não é possível excluir uma conta com repasse ou acerto realizado.");
        if (await dbContext.PaymentIntents.AnyAsync(x => x.ClinicId == clinicId && x.ReceivableId == id && (x.Status == PaymentIntentStatus.Created || x.Status == PaymentIntentStatus.Processing), cancellationToken))
            throw new InvalidOperationException("Não é possível excluir uma conta com cobrança ativa.");
        var now = DateTimeOffset.UtcNow;
        receivable.DeletedAt = receivable.UpdatedAt = now;
        foreach (var payment in payments) payment.DeletedAt = payment.UpdatedAt = now;
        dbContext.AuditLogs.Add(new AuditLog { ClinicId = clinicId, UserId = tenantProvider.UserId, Action = "receivable.deleted", EntityName = nameof(Receivable), EntityId = id, PayloadJson = JsonSerializer.Serialize(new { approverId = admin.Id, receivable.OriginalAmount, receivable.ReceivedAmount, paymentIds = payments.Select(x => x.Id).ToArray() }) });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeletePaymentAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var payment = await dbContext.Payments
            .FirstOrDefaultAsync(x => x.Id == paymentId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Pagamento nao encontrado.");
        if (payment.ProfessionalPaidAt != null || payment.OwnerSettledAt != null)
            throw new InvalidOperationException("Nao e possivel excluir pagamento com repasse ou acerto ja realizado.");
        if (payment.Status != PaymentStatus.Paid)
            throw new InvalidOperationException("Somente pagamentos recebidos podem ser excluidos.");
        var receivable = await dbContext.Receivables
            .FirstOrDefaultAsync(x => x.Id == payment.ReceivableId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Conta a receber nao encontrada.");
        if (payment.CreditRemaining < payment.Amount)
            throw new InvalidOperationException("Não é possível excluir um crédito já utilizado.");
        if (receivable.ReceivedAmount < payment.Amount + payment.CreditApplied)
            throw new InvalidOperationException("Saldo recebido inconsistente. Revise os pagamentos antes de excluir.");

        if (payment.CreditSourcePaymentId is Guid sourceId)
        {
            var source = await dbContext.Payments.SingleAsync(x => x.Id == sourceId && x.ClinicId == clinicId, cancellationToken);
            source.CreditRemaining += payment.CreditApplied;
            AuditCredit(payment, "patient-credit.restored");
        }
        var now = DateTimeOffset.UtcNow;
        payment.DeletedAt = payment.UpdatedAt = now;
        receivable.ReceivedAmount -= payment.Amount + payment.CreditApplied;
        if (receivable.Status != ReceivableStatus.Cancelled)
            receivable.Status = receivable.ReceivedAmount >= receivable.OriginalAmount ? ReceivableStatus.Paid
                : receivable.ReceivedAmount > 0 ? ReceivableStatus.Partial : ReceivableStatus.Pending;
        receivable.UpdatedAt = now;
        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId, UserId = tenantProvider.UserId,
            Action = "payment.deleted", EntityName = nameof(Payment), EntityId = payment.Id,
            PayloadJson = JsonSerializer.Serialize(new { payment.ReceivableId, payment.Amount })
        });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    internal static void ApplySplit(Payment payment, Receivable receivable)
    {
        var value = payment.Amount + payment.CreditApplied;
        payment.ClinicRevenueAmount = Math.Round(value * receivable.ClinicSharePercentage / 100m, 2, MidpointRounding.AwayFromZero);
        payment.ProfessionalPayableAmount = value - payment.ClinicRevenueAmount;
    }

    public async Task<IReadOnlyList<ProfessionalSettlementResponse>> ListProfessionalSettlementsAsync(CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var payments = await dbContext.Payments.AsNoTracking().Include(p => p.Receivable).ThenInclude(r => r!.Appointment).ThenInclude(a => a!.Patient)
            .Where(p => p.ClinicId == clinicId && p.Receivable!.ProfessionalId != null && p.ProfessionalPayableAmount > 0)
            .ToListAsync(cancellationToken);
        var names = await dbContext.Doctors.AsNoTracking().Where(d => d.ClinicId == clinicId).ToDictionaryAsync(d => d.Id, d => d.Name, cancellationToken);
        var today = DateTimeOffset.UtcNow.Date;
        var weekStart = today.AddDays(-((int)today.DayOfWeek + 6) % 7);
        return payments.GroupBy(p => p.Receivable!.ProfessionalId!.Value).Select(group => new ProfessionalSettlementResponse(
            group.Key, names.GetValueOrDefault(group.Key, "Profissional"), group.Sum(p => p.ProfessionalPayableAmount),
            group.Where(p => p.ProfessionalPaidAt != null).Sum(p => p.ProfessionalPayableAmount),
            group.Where(p => p.ProfessionalPaidAt == null).Sum(p => p.ProfessionalPayableAmount),
            group.Where(p => p.ProfessionalPaidAt == null).OrderBy(p => p.PaidAt).Select(p => new ProfessionalSettlementItemResponse(
                p.Id, p.Receivable!.AppointmentId, p.Receivable.Appointment?.Patient?.Name ?? "Paciente", p.PaidAt, p.ProfessionalPayableAmount, p.PaidAt < weekStart)).ToList(),
            group.Where(p => p.ProfessionalPaidAt != null).OrderByDescending(p => p.ProfessionalPaidAt).Select(p => new ProfessionalSettlementItemResponse(
                p.Id, p.Receivable!.AppointmentId, p.Receivable.Appointment?.Patient?.Name ?? "Paciente", p.PaidAt, p.ProfessionalPayableAmount, false, p.ProfessionalPaidAt)).ToList())).ToList();
    }

    public async Task<SettlementResponse> SettleProfessionalAsync(ProfessionalSettlementRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var doctor = await dbContext.Doctors.FirstOrDefaultAsync(x => x.Id == request.ProfessionalId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Profissional nao encontrado.");
        var through = (request.ThroughDate ?? DateOnly.FromDateTime(DateTime.UtcNow)).ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        var payments = await dbContext.Payments.Include(x => x.Receivable)
            .Where(x => x.ClinicId == clinicId && x.Receivable!.ProfessionalId == request.ProfessionalId && x.ProfessionalPayableAmount > 0 && x.ProfessionalPaidAt == null && x.PaidAt <= through)
            .ToListAsync(cancellationToken);
        if (request.PaymentIds is not null) payments = payments.Where(x => request.PaymentIds.Contains(x.Id)).ToList();
        if (payments.Count == 0) throw new InvalidOperationException("Nao ha valores pendentes para este profissional.");
        var paidAt = request.PaidAt ?? DateTimeOffset.UtcNow;
        payments.ForEach(x => x.ProfessionalPaidAt = paidAt);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new SettlementResponse(doctor.Id, doctor.Name, payments.Sum(x => x.ProfessionalPayableAmount), payments.Count, paidAt);
    }

    public async Task<SettlementResponse> SettleOwnerAsync(OwnerSettlementRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var through = (request.ThroughDate ?? DateOnly.FromDateTime(DateTime.UtcNow)).ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        var payments = await dbContext.Payments.Where(x => x.ClinicId == clinicId && x.FundsRecipient == FundsRecipient.Owner && x.OwnerSettledAt == null && x.PaidAt <= through).ToListAsync(cancellationToken);
        if (payments.Count == 0) throw new InvalidOperationException("Nao ha valores pendentes com o CEO.");
        var settledAt = request.SettledAt ?? DateTimeOffset.UtcNow;
        payments.ForEach(x => x.OwnerSettledAt = settledAt);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new SettlementResponse(null, "CEO", payments.Sum(x => x.Amount), payments.Count, settledAt);
    }
}

public sealed class ExpenseService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    public async Task<PagedResult<ExpenseResponse>> ListAsync(ExpenseQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var queryable = dbContext.Expenses.AsNoTracking().Include(x => x.Category)
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        if (query.CategoryId.HasValue)
            queryable = queryable.Where(x => x.CategoryId == query.CategoryId.Value);

        if (!string.IsNullOrWhiteSpace(query.Status) &&
            Enum.TryParse<ExpenseStatus>(query.Status, ignoreCase: true, out var parsedStatus))
            queryable = queryable.Where(x => x.Status == parsedStatus);

        if (query.DateFrom.HasValue)
        {
            var from = query.DateFrom.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            queryable = queryable.Where(x => x.PaidAt >= from);
        }
        if (query.DateTo.HasValue)
        {
            var to = query.DateTo.Value.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
            queryable = queryable.Where(x => x.PaidAt <= to);
        }

        var total = await queryable.CountAsync(cancellationToken);
        var items = await queryable
            .OrderByDescending(x => x.PaidAt)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => new ExpenseResponse(x.Id, x.Description, x.Amount, x.CategoryId, x.Category.Name, x.PaymentMethod, x.PaidAt, x.Status, x.Notes))
            .ToListAsync(cancellationToken);

        return new PagedResult<ExpenseResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<ExpenseResponse> CreateAsync(ExpenseRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var category = await GetCategoryAsync(request.CategoryId, clinicId, cancellationToken);
        var expense = Map(request, clinicId);
        expense.Category = category;
        dbContext.Expenses.Add(expense);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(expense);
    }

    public async Task<ExpenseResponse> UpdateAsync(Guid id, ExpenseRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var category = await GetCategoryAsync(request.CategoryId, clinicId, cancellationToken);
        var expense = await dbContext.Expenses
            .Include(x => x.Category)
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Despesa nao encontrada.");

        Map(request, expense);
        expense.Category = category;
        expense.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(expense);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var expense = await dbContext.Expenses
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Despesa nao encontrada.");

        expense.DeletedAt = DateTimeOffset.UtcNow;
        expense.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // ponytail: month-boundary calc duplicates DashboardService; 5 lines, not worth extracting
    public async Task<FinancialSummaryResponse> GetSummaryAsync(string? destinationBank, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var clinic = await dbContext.Clinics.FirstAsync(x => x.Id == clinicId, cancellationToken);
        var zone = AppHelpers.ResolveTimeZone(clinic.Timezone);
        var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var monthStart = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(new DateTime(localNow.Year, localNow.Month, 1, 0, 0, 0, DateTimeKind.Unspecified), zone));
        var monthEnd = monthStart.AddMonths(1);

        var payments = dbContext.VisiblePayments(tenantProvider)
            .Where(x => x.PaidAt >= monthStart && x.PaidAt < monthEnd);
        if (!string.IsNullOrWhiteSpace(destinationBank))
            payments = payments.Where(x => x.DestinationBank == destinationBank.Trim());

        var grossReceived = await payments.SumAsync(x => (decimal?)x.Amount, cancellationToken) ?? 0m;
        var totalReceived = await payments.SumAsync(x => (decimal?)x.ClinicRevenueAmount, cancellationToken) ?? 0m;
        var professionalLiability = await payments.Where(x => x.ProfessionalPaidAt == null).SumAsync(x => (decimal?)x.ProfessionalPayableAmount, cancellationToken) ?? 0m;
        var ownerReceivable = await payments.Where(x => x.FundsRecipient == FundsRecipient.Owner && x.OwnerSettledAt == null).SumAsync(x => (decimal?)x.Amount, cancellationToken) ?? 0m;

        var totalExpenses = tenantProvider.Role == UserRole.Doctor ? 0m : await dbContext.Expenses
            .Where(x => x.ClinicId == clinicId && x.PaidAt >= monthStart && x.PaidAt < monthEnd && x.DeletedAt == null && x.Status == ExpenseStatus.Paid)
            .SumAsync(x => (decimal?)x.Amount, cancellationToken) ?? 0m;

        return new FinancialSummaryResponse(totalReceived, totalExpenses, totalReceived - totalExpenses, grossReceived, professionalLiability, ownerReceivable);
    }

    private static ExpenseResponse ToResponse(Expense e) =>
        new(e.Id, e.Description, e.Amount, e.CategoryId, e.Category.Name, e.PaymentMethod, e.PaidAt, e.Status, e.Notes);

    private static Expense Map(ExpenseRequest request, Guid clinicId) => new()
    {
        ClinicId = clinicId,
        Description = request.Description,
        Amount = request.Amount,
        CategoryId = request.CategoryId,
        PaymentMethod = request.PaymentMethod,
        PaidAt = request.PaidAt ?? DateTimeOffset.UtcNow,
        Status = request.Status ?? ExpenseStatus.Paid,
        Notes = request.Notes
    };

    private static void Map(ExpenseRequest request, Expense expense)
    {
        expense.Description = request.Description;
        expense.Amount = request.Amount;
        expense.CategoryId = request.CategoryId;
        expense.PaymentMethod = request.PaymentMethod;
        expense.PaidAt = request.PaidAt ?? expense.PaidAt;
        expense.Status = request.Status ?? expense.Status;
        expense.Notes = request.Notes;
    }

    private async Task<ExpenseCategory> GetCategoryAsync(Guid categoryId, Guid clinicId, CancellationToken cancellationToken) =>
        await dbContext.ExpenseCategories.FirstOrDefaultAsync(x => x.Id == categoryId && x.ClinicId == clinicId, cancellationToken)
        ?? throw new KeyNotFoundException("Categoria de despesa nao encontrada.");
}

public sealed class TenantSettingsService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    public async Task<TenantSettingsResponse> GetAsync(CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var clinic = await dbContext.Clinics.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Clinica nao encontrada.");
        return ToResponse(clinic);
    }

    public async Task<TenantSettingsResponse> UpdateAsync(UpdateTenantSettingsRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var clinic = await dbContext.Clinics.SingleOrDefaultAsync(x => x.Id == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Clinica nao encontrada.");

        ValidateTimezone(request.Timezone);
        ValidateBusinessHours(request.BusinessHoursJson);

        clinic.Name = request.Name.Trim();
        clinic.Timezone = request.Timezone.Trim();
        clinic.BusinessHoursJson = request.BusinessHoursJson;
        clinic.Cnpj = Normalize(request.Cnpj);
        clinic.Email = Normalize(request.Email);
        clinic.Phone = Normalize(request.Phone);
        clinic.Address = Normalize(request.Address);
        clinic.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(clinic);
    }

    private static void ValidateTimezone(string timezone)
    {
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timezone.Trim());
        }
        catch (TimeZoneNotFoundException)
        {
            throw new InvalidOperationException("Fuso horario invalido.");
        }
        catch (InvalidTimeZoneException)
        {
            throw new InvalidOperationException("Fuso horario invalido.");
        }
    }

    private static void ValidateBusinessHours(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("start", out var startValue) ||
                !root.TryGetProperty("end", out var endValue) ||
                !TimeOnly.TryParseExact(startValue.GetString(), "HH:mm", out var start) ||
                !TimeOnly.TryParseExact(endValue.GetString(), "HH:mm", out var end) ||
                start >= end)
                throw new InvalidOperationException("Expediente invalido.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Expediente invalido.");
        }
    }

    private static TenantSettingsResponse ToResponse(Clinic clinic) =>
        new(clinic.Id, clinic.Name, clinic.Slug, clinic.Timezone, clinic.BusinessHoursJson,
            clinic.Cnpj, clinic.Email, clinic.Phone, clinic.Address);

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class ClinicalRecordService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    private async Task<Guid?> ResolveDoctorIdAsync(CancellationToken cancellationToken)
    {
        if (tenantProvider.UserId is null || tenantProvider.ClinicId is null) return null;
        var user = await dbContext.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tenantProvider.UserId.Value, cancellationToken);
        if (user is null) return null;
        var doctor = await dbContext.Doctors.AsNoTracking().FirstOrDefaultAsync(x => x.ClinicId == tenantProvider.ClinicId && x.Email == user.Email, cancellationToken);
        return doctor?.Id;
    }
    public async Task<ClinicalRecordResponse?> GetByAppointmentAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var record = await dbContext.ClinicalRecords.AsNoTracking()
            .Include(x => x.Patient).Include(x => x.Doctor)
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken);
        if (record is null) return null;
        await EnsureCanReadAsync(record.DoctorId, cancellationToken);
        return ToResponse(record);
    }

    public async Task<ClinicalRecordResponse> CreateAsync(Guid appointmentId, CreateClinicalRecordRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var userId = tenantProvider.UserId;

        var appointment = await dbContext.Appointments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == appointmentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Consulta nao encontrada.");

        var doctorId = await ResolveDoctorIdAsync(cancellationToken);
        if (tenantProvider.Role != UserRole.Admin && (tenantProvider.Role != UserRole.Doctor || doctorId is null || appointment.DoctorId != doctorId))
            throw new ForbiddenAccessException("Apenas o administrador ou o medico responsavel pode criar o atendimento.");

        if (await dbContext.ClinicalRecords.AnyAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken))
            throw new InvalidOperationException("Atendimento ja existe para esta consulta.");

        var record = new ClinicalRecord
        {
            ClinicId = clinicId,
            AppointmentId = appointmentId,
            PatientId = appointment.PatientId,
            DoctorId = appointment.DoctorId,
            ChiefComplaint = request.ChiefComplaint,
            History = request.History,
            PhysicalExam = request.PhysicalExam,
            Assessment = request.Assessment,
            Plan = request.Plan,
            Content = request.Content,
            Prescription = request.Prescription
        };

        dbContext.ClinicalRecords.Add(record);
        await dbContext.SaveChangesAsync(cancellationToken);

        record = await dbContext.ClinicalRecords.AsNoTracking()
            .Include(x => x.Patient).Include(x => x.Doctor)
            .FirstAsync(x => x.Id == record.Id, cancellationToken);
        return ToResponse(record);
    }

    public async Task<ClinicalRecordResponse> UpdateAsync(Guid appointmentId, UpdateClinicalRecordRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var record = await dbContext.ClinicalRecords
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Atendimento nao encontrado.");

        if (record.Status == ClinicalRecordStatus.Finalized)
            throw new InvalidOperationException("Atendimento finalizado nao pode ser alterado.");

        var doctorId = await ResolveDoctorIdAsync(cancellationToken);
        if (tenantProvider.Role != UserRole.Admin && (tenantProvider.Role != UserRole.Doctor || doctorId is null || record.DoctorId != doctorId))
            throw new ForbiddenAccessException("Apenas o administrador ou o medico responsavel pode editar o atendimento.");

        if (request.ChiefComplaint is not null) record.ChiefComplaint = request.ChiefComplaint;
        if (request.History is not null) record.History = request.History;
        if (request.PhysicalExam is not null) record.PhysicalExam = request.PhysicalExam;
        if (request.Assessment is not null) record.Assessment = request.Assessment;
        if (request.Plan is not null) record.Plan = request.Plan;
        if (request.Content is not null) record.Content = request.Content;
        if (request.Prescription is not null) record.Prescription = request.Prescription;

        await dbContext.SaveChangesAsync(cancellationToken);

        record = await dbContext.ClinicalRecords.AsNoTracking()
            .Include(x => x.Patient).Include(x => x.Doctor)
            .FirstAsync(x => x.Id == record.Id, cancellationToken);
        return ToResponse(record);
    }

    public async Task<ClinicalRecordResponse> FinalizeAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var record = await dbContext.ClinicalRecords
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Atendimento nao encontrado.");

        if (record.Status == ClinicalRecordStatus.Finalized)
            throw new InvalidOperationException("Atendimento ja finalizado.");

        var doctorId = await ResolveDoctorIdAsync(cancellationToken);
        if (doctorId is null || record.DoctorId != doctorId)
            throw new ForbiddenAccessException("Apenas o medico responsavel pode finalizar o atendimento.");

        record.Status = ClinicalRecordStatus.Finalized;
        record.FinalizedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        record = await dbContext.ClinicalRecords.AsNoTracking()
            .Include(x => x.Patient).Include(x => x.Doctor)
            .FirstAsync(x => x.Id == record.Id, cancellationToken);
        return ToResponse(record);
    }

    public async Task<ClinicalRecordResponse> ReopenAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var record = await dbContext.ClinicalRecords
            .Include(x => x.Patient).Include(x => x.Doctor)
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Atendimento nao encontrado.");
        var doctorId = await ResolveDoctorIdAsync(cancellationToken);
        if (tenantProvider.Role != UserRole.Doctor || doctorId is null || record.DoctorId != doctorId)
            throw new ForbiddenAccessException("Apenas o medico responsavel pode reabrir o atendimento.");
        if (record.Status != ClinicalRecordStatus.Finalized)
            throw new InvalidOperationException("Apenas prontuarios finalizados podem ser reabertos.");

        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId, UserId = tenantProvider.UserId, Action = "clinical_record.reopened",
            EntityName = nameof(ClinicalRecord), EntityId = record.Id,
            PayloadJson = JsonSerializer.Serialize(ToResponse(record))
        });
        record.Status = ClinicalRecordStatus.Draft;
        record.FinalizedAt = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToResponse(record);
    }

    public async Task<ClinicalRecordAddendumResponse> AddAddendumAsync(Guid appointmentId, CreateAddendumRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var record = await dbContext.ClinicalRecords
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Atendimento nao encontrado.");

        if (record.Status != ClinicalRecordStatus.Finalized)
            throw new InvalidOperationException("Adendos so podem ser incluidos em atendimentos finalizados.");

        var doctorId = await ResolveDoctorIdAsync(cancellationToken);
        if (doctorId is null || record.DoctorId != doctorId)
            throw new ForbiddenAccessException("Apenas o medico responsavel pode incluir adendos.");

        var content = request.Content.Trim();
        if (content.Length == 0)
            throw new InvalidOperationException("Conteudo do adendo e obrigatorio.");

        var addendum = new ClinicalRecordAddendum
        {
            ClinicId = clinicId,
            ClinicalRecordId = record.Id,
            Content = content,
            AuthorId = tenantProvider.UserId ?? throw new UnauthorizedAccessException("Usuario nao autenticado.")
        };

        dbContext.ClinicalRecordAddendums.Add(addendum);
        await dbContext.SaveChangesAsync(cancellationToken);

        addendum = await dbContext.ClinicalRecordAddendums.AsNoTracking()
            .Include(x => x.Author)
            .FirstAsync(x => x.Id == addendum.Id, cancellationToken);
        return ToAddendumResponse(addendum);
    }

    public async Task<IReadOnlyList<ClinicalRecordAddendumResponse>> ListAddendumsAsync(Guid appointmentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var record = await dbContext.ClinicalRecords.AsNoTracking()
            .FirstOrDefaultAsync(x => x.AppointmentId == appointmentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Atendimento nao encontrado.");

        await EnsureCanReadAsync(record.DoctorId, cancellationToken);

        var addendums = await dbContext.ClinicalRecordAddendums.AsNoTracking()
            .Include(x => x.Author)
            .Where(x => x.ClinicalRecordId == record.Id && x.ClinicId == clinicId)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);

        return addendums.Select(ToAddendumResponse).ToList();
    }

    public async Task<IReadOnlyList<ClinicalRecordResponse>> ListByPatientAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var query = dbContext.ClinicalRecords.AsNoTracking()
            .Include(x => x.Patient).Include(x => x.Doctor)
            .Where(x => x.PatientId == patientId && x.ClinicId == clinicId);

        if (tenantProvider.Role == UserRole.Doctor)
        {
            var doctorId = await ResolveDoctorIdAsync(cancellationToken)
                ?? throw new ForbiddenAccessException("Usuario medico sem profissional vinculado. Solicite ao administrador um cadastro em Medicos com o mesmo e-mail do usuario.");
            query = query.Where(x => x.DoctorId == doctorId);
        }

        var records = await query
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);

        return records.Select(ToResponse).ToList();
    }

    private async Task EnsureCanReadAsync(Guid owningDoctorId, CancellationToken cancellationToken)
    {
        if (tenantProvider.Role != UserRole.Doctor) return;
        var doctorId = await ResolveDoctorIdAsync(cancellationToken);
        if (doctorId is null || doctorId != owningDoctorId)
            throw new ForbiddenAccessException("Apenas o medico responsavel pode acessar o atendimento.");
    }

    private static ClinicalRecordResponse ToResponse(ClinicalRecord r) =>
        new(r.Id, r.AppointmentId, r.PatientId, r.DoctorId, r.Status,
            r.ChiefComplaint, r.History, r.PhysicalExam, r.Assessment, r.Plan,
            r.FinalizedAt,
            r.Patient?.Name, r.Doctor?.Name, r.Content, r.Prescription);

    private static ClinicalRecordAddendumResponse ToAddendumResponse(ClinicalRecordAddendum a) =>
        new(a.Id, a.Content, a.AuthorId, a.Author?.Name, a.CreatedAt);
}

public sealed class PaymentIntentService(IApplicationDbContext dbContext, ITenantProvider tenantProvider, WhatsAppMessagingService whatsapp, ILogger<PaymentIntentService> logger)
{
    public async Task<PaymentIntentResponse> CreateAsync(CreatePaymentIntentRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var receivable = await dbContext.VisibleReceivables(tenantProvider)
            .FirstOrDefaultAsync(x => x.Id == request.ReceivableId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Recebivel nao encontrado.");

        if (receivable.Status == ReceivableStatus.Cancelled)
            throw new InvalidOperationException("Nao e possivel criar intencao de pagamento para recebivel cancelado.");

        var outstanding = receivable.OriginalAmount - receivable.ReceivedAmount;
        if (request.Amount > outstanding)
            throw new InvalidOperationException($"Valor excede o saldo devedor (R$ {outstanding:F2}).");

        var existing = await dbContext.PaymentIntents.AsNoTracking()
            .FirstOrDefaultAsync(x => x.IdempotencyKey == request.IdempotencyKey && x.ClinicId == clinicId, cancellationToken);
        if (tenantProvider.Role == UserRole.Doctor && existing is not null && existing.ReceivableId != request.ReceivableId)
            throw new InvalidOperationException("Chave de idempotência já utilizada em outra conta.");
        if (existing is not null)
            return ToResponse(existing);

        var intent = new PaymentIntent
        {
            ClinicId = clinicId,
            ReceivableId = request.ReceivableId,
            Amount = request.Amount,
            IdempotencyKey = request.IdempotencyKey
        };

        receivable.Revision++;
        dbContext.PaymentIntents.Add(intent);
        await dbContext.SaveChangesAsync(cancellationToken);

        intent = await dbContext.PaymentIntents.AsNoTracking()
            .FirstAsync(x => x.Id == intent.Id, cancellationToken);
        return ToResponse(intent);
    }

    public async Task<PagedResult<PaymentIntentResponse>> ListAsync(PaymentIntentQuery query, CancellationToken cancellationToken)
    {
        TenantGuard.RequireClinicId(tenantProvider);
        var q = dbContext.VisibleIntents(tenantProvider).AsNoTracking();

        if (query.ReceivableId.HasValue)
            q = q.Where(x => x.ReceivableId == query.ReceivableId.Value);
        if (!string.IsNullOrWhiteSpace(query.Status) && Enum.TryParse<PaymentIntentStatus>(query.Status, true, out var status))
            q = q.Where(x => x.Status == status);

        var total = await q.CountAsync(cancellationToken);
        var items = await q.OrderByDescending(x => x.CreatedAt)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<PaymentIntentResponse>(items.Select(ToResponse).ToList(), query.Page, query.PageSize, total);
    }

    public async Task<PaymentIntentResponse> ConfirmAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var intent = await dbContext.PaymentIntents
            .Include(x => x.Receivable)
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Intencao de pagamento nao encontrada.");

        if (intent.Status is not (PaymentIntentStatus.Created or PaymentIntentStatus.Processing))
            throw new InvalidOperationException("Intencao nao pode ser confirmada neste status.");

        intent.Status = PaymentIntentStatus.Confirmed;
        intent.ConfirmedAt = DateTimeOffset.UtcNow;

        var receivable = intent.Receivable!;
        receivable.ReceivedAmount += intent.Amount;
        receivable.Status = receivable.ReceivedAmount >= receivable.OriginalAmount
            ? ReceivableStatus.Paid
            : ReceivableStatus.Partial;

        var payment = new Payment
        {
            ClinicId = clinicId,
            ReceivableId = receivable.Id,
            Amount = intent.Amount,
            PaymentMethod = intent.PaymentMethod,
            FundsRecipient = intent.PaymentMethod is PaymentMethod.CreditCard or PaymentMethod.DebitCard ? FundsRecipient.Owner : FundsRecipient.Clinic,
            Status = PaymentStatus.Paid,
            PaidAt = DateTimeOffset.UtcNow,
            Notes = $"PaymentIntent {intent.IdempotencyKey}"
        };
        FinancialService.ApplySplit(payment, receivable);
        dbContext.Payments.Add(payment);

        await dbContext.SaveChangesAsync(cancellationToken);

        intent = await dbContext.PaymentIntents.AsNoTracking()
            .FirstAsync(x => x.Id == intent.Id, cancellationToken);
        return ToResponse(intent);
    }

    public async Task<PaymentIntentResponse> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var intent = await dbContext.PaymentIntents
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Intencao de pagamento nao encontrada.");

        if (intent.Status is not (PaymentIntentStatus.Created or PaymentIntentStatus.Processing))
            throw new InvalidOperationException("Intencao nao pode ser cancelada neste status.");

        intent.Status = PaymentIntentStatus.Cancelled;
        await dbContext.SaveChangesAsync(cancellationToken);

        intent = await dbContext.PaymentIntents.AsNoTracking()
            .FirstAsync(x => x.Id == intent.Id, cancellationToken);
        return ToResponse(intent);
    }

    public async Task<PaymentIntentResponse?> ProcessWebhookAsync(WebhookPaymentResult result, Guid clinicId, CancellationToken cancellationToken)
    {
        PaymentIntent? intent = null;

        if (!string.IsNullOrWhiteSpace(result.IdempotencyKey))
            intent = await dbContext.PaymentIntents
                .FirstOrDefaultAsync(x => x.IdempotencyKey == result.IdempotencyKey && x.ClinicId == clinicId, cancellationToken);

        if (intent is null && !string.IsNullOrWhiteSpace(result.GatewayReference))
            intent = await dbContext.PaymentIntents
                .FirstOrDefaultAsync(x => x.GatewayReference == result.GatewayReference && x.ClinicId == clinicId, cancellationToken);

        if (intent is null)
            return null;

        if (intent.Status is PaymentIntentStatus.Confirmed or PaymentIntentStatus.Cancelled or PaymentIntentStatus.Failed)
            return ToResponse(intent);

        intent.Status = result.Status;
        intent.GatewayReference = result.GatewayReference ?? intent.GatewayReference;
        intent.FailureReason = result.FailureReason;

        if (result.Status == PaymentIntentStatus.Confirmed)
        {
            intent.ConfirmedAt = DateTimeOffset.UtcNow;

            var receivable = await dbContext.Receivables
                .FirstOrDefaultAsync(x => x.Id == intent.ReceivableId, cancellationToken);
            if (receivable is not null)
            {
                receivable.ReceivedAmount += intent.Amount;
                receivable.Status = receivable.ReceivedAmount >= receivable.OriginalAmount
                    ? ReceivableStatus.Paid
                    : ReceivableStatus.Partial;

                var payment = new Payment
                {
                    ClinicId = clinicId,
                    ReceivableId = receivable.Id,
                    Amount = intent.Amount,
                    PaymentMethod = intent.PaymentMethod,
                    FundsRecipient = intent.PaymentMethod is PaymentMethod.CreditCard or PaymentMethod.DebitCard ? FundsRecipient.Owner : FundsRecipient.Clinic,
                    Status = PaymentStatus.Paid,
                    PaidAt = DateTimeOffset.UtcNow,
                    Notes = $"Gateway webhook - {intent.IdempotencyKey}"
                };
                FinancialService.ApplySplit(payment, receivable);
                dbContext.Payments.Add(payment);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        intent = await dbContext.PaymentIntents.AsNoTracking()
            .FirstAsync(x => x.Id == intent.Id, cancellationToken);

        if (result.Status == PaymentIntentStatus.Confirmed)
        {
            try { await NotifyPatientAsync(intent, clinicId, cancellationToken); }
            catch (Exception ex) { logger.LogWarning(ex, "Falha ao notificar paciente sobre pagamento {IntentId}", intent.Id); }
        }

        return ToResponse(intent);
    }

    private async Task NotifyPatientAsync(PaymentIntent intent, Guid clinicId, CancellationToken cancellationToken)
    {
        if (intent.ReceivableId == Guid.Empty) return;
        var receivable = await dbContext.Receivables.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == intent.ReceivableId, cancellationToken);
        if (receivable?.AppointmentId is null) return;

        var appointment = await dbContext.Appointments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == receivable.AppointmentId, cancellationToken);
        if (appointment?.PatientId is null) return;

        var patient = await dbContext.Patients.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == appointment.PatientId, cancellationToken);
        if (patient is null || string.IsNullOrWhiteSpace(patient.Phone)) return;

        var text = $"Olá {patient.Name}! Seu pagamento de R$ {intent.Amount:F2} foi confirmado. Obrigado!";
        await whatsapp.SendTextAsync(clinicId, patient.Phone, text, cancellationToken);
    }

    private static PaymentIntentResponse ToResponse(PaymentIntent i) =>
        new(i.Id, i.ReceivableId, i.Amount, i.Status, i.Gateway, i.GatewayReference,
            i.IdempotencyKey, i.ConfirmedAt, i.FailureReason);
}

public sealed class CheckoutService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider,
    IPaymentGatewayClient gatewayClient,
    PaymentIntentService paymentIntentService)
{
    public async Task<CheckoutResponse> CreateForPatientAsync(CheckoutRequest request, CancellationToken cancellationToken)
    {
        var patientId = tenantProvider.UserId ?? throw new UnauthorizedAccessException("Sessao de paciente invalida.");
        var patient = await dbContext.Patients.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == patientId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Paciente nao encontrado.");

        return await CreateAsync(request, patient.Name, patient.Cpf, cancellationToken);
    }

    public async Task<CheckoutResponse> CreateAsync(CheckoutRequest request, string? patientName, string? patientCpf, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var outstanding = await GetOutstandingAsync(request.ReceivableId, clinicId, cancellationToken);
        var amount = request.Amount ?? outstanding;

        var config = await dbContext.ClinicPaymentGatewayConfigs.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ClinicId == clinicId && x.IsEnabled, cancellationToken)
            ?? throw new InvalidOperationException("Gateway de pagamento nao configurado para esta clinica.");

        var idempotencyKey = $"chk-{clinicId:N}-{request.ReceivableId:N}-{DateTimeOffset.UtcNow.Ticks}";
        var intent = await paymentIntentService.CreateAsync(
            new CreatePaymentIntentRequest(request.ReceivableId, amount, idempotencyKey), cancellationToken);

        var charge = await gatewayClient.CreateChargeAsync(
            new CreateChargeRequest(idempotencyKey, amount, request.PaymentMethod, $"Pagamento recebivel {request.ReceivableId}", patientName, patientCpf, request.ReturnUrl),
            config.Provider, clinicId, cancellationToken);

        var intentEntity = await dbContext.PaymentIntents.FirstOrDefaultAsync(x => x.Id == intent.Id, cancellationToken);
        if (intentEntity is not null)
        {
            intentEntity.Status = charge.Status;
            intentEntity.GatewayReference = charge.GatewayReference;
            if (charge.Status == PaymentIntentStatus.Failed)
                intentEntity.FailureReason = "Gateway rejeitou a cobranca.";
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return new CheckoutResponse(
            intent.Id, request.ReceivableId, amount, request.PaymentMethod,
            charge.Status, charge.PixQrCode, charge.PixCopyPaste, charge.CheckoutUrl, charge.ExpiresAt);
    }

    public async Task<CheckoutResponse> GetAsync(Guid paymentIntentId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var intent = await dbContext.VisibleIntents(tenantProvider).AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == paymentIntentId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Intencao de pagamento nao encontrada.");

        return new CheckoutResponse(
            intent.Id, intent.ReceivableId, intent.Amount,
            intent.PaymentMethod, intent.Status);
    }

    private async Task<decimal> GetOutstandingAsync(Guid receivableId, Guid clinicId, CancellationToken cancellationToken)
    {
        var receivable = await dbContext.VisibleReceivables(tenantProvider).AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == receivableId && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Recebivel nao encontrado.");

        if (receivable.Status == ReceivableStatus.Cancelled)
            throw new InvalidOperationException("Nao e possivel iniciar checkout para recebivel cancelado.");

        var outstanding = receivable.OriginalAmount - receivable.ReceivedAmount;
        if (outstanding <= 0)
            throw new InvalidOperationException("Recebivel ja foi totalmente pago.");

        return outstanding;
    }
}

public sealed class ExpenseCategoryService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    public async Task<PagedResult<ExpenseCategoryResponse>> ListAsync(ExpenseCategoryQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var categories = dbContext.ExpenseCategories.AsNoTracking().Where(x => x.ClinicId == clinicId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim().ToLowerInvariant();
            categories = categories.Where(x => x.Name.ToLower().Contains(search));
        }
        var total = await categories.CountAsync(cancellationToken);
        var items = await categories.OrderBy(x => x.Name).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ExpenseCategoryResponse(x.Id, x.Name)).ToListAsync(cancellationToken);
        return new(items, query.Page, query.PageSize, total);
    }

    public async Task<ExpenseCategoryResponse> CreateAsync(ExpenseCategoryRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var name = request.Name.Trim();
        if (await dbContext.ExpenseCategories.AnyAsync(x => x.ClinicId == clinicId && x.Name.ToLower() == name.ToLower(), cancellationToken))
            throw new InvalidOperationException("Ja existe uma categoria com este nome.");
        var category = new ExpenseCategory { ClinicId = clinicId, Name = name };
        dbContext.ExpenseCategories.Add(category);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(category.Id, category.Name);
    }

    public async Task<ExpenseCategoryResponse> UpdateAsync(Guid id, ExpenseCategoryRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var category = await dbContext.ExpenseCategories.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Categoria de despesa nao encontrada.");
        var name = request.Name.Trim();
        if (await dbContext.ExpenseCategories.AnyAsync(x => x.ClinicId == clinicId && x.Id != id && x.Name.ToLower() == name.ToLower(), cancellationToken))
            throw new InvalidOperationException("Ja existe uma categoria com este nome.");
        category.Name = name;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(category.Id, category.Name);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var category = await dbContext.ExpenseCategories.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Categoria de despesa nao encontrada.");
        if (await dbContext.Expenses.AnyAsync(x => x.CategoryId == id, cancellationToken))
            throw new InvalidOperationException("Categoria vinculada a despesas nao pode ser excluida.");
        category.DeletedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

public sealed class AppointmentTypeService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    public async Task<PagedResult<AppointmentTypeResponse>> ListAsync(AppointmentTypeQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var types = dbContext.AppointmentTypes.AsNoTracking().Where(x => x.ClinicId == clinicId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim().ToLowerInvariant();
            types = types.Where(x => x.Name.ToLower().Contains(search));
        }
        var total = await types.CountAsync(cancellationToken);
        var items = await types.OrderBy(x => x.Name).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new AppointmentTypeResponse(x.Id, x.Name)).ToListAsync(cancellationToken);
        return new(items, query.Page, query.PageSize, total);
    }

    public async Task<AppointmentTypeResponse> CreateAsync(AppointmentTypeRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var name = request.Name.Trim();
        if (await dbContext.AppointmentTypes.AnyAsync(x => x.ClinicId == clinicId && x.Name.ToLower() == name.ToLower(), cancellationToken))
            throw new InvalidOperationException("Ja existe um tipo de consulta com este nome.");
        var appointmentType = new AppointmentType { ClinicId = clinicId, Name = name };
        dbContext.AppointmentTypes.Add(appointmentType);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(appointmentType.Id, appointmentType.Name);
    }

    public async Task<AppointmentTypeResponse> UpdateAsync(Guid id, AppointmentTypeRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var appointmentType = await dbContext.AppointmentTypes.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Tipo de consulta nao encontrado.");
        var name = request.Name.Trim();
        if (await dbContext.AppointmentTypes.AnyAsync(x => x.ClinicId == clinicId && x.Id != id && x.Name.ToLower() == name.ToLower(), cancellationToken))
            throw new InvalidOperationException("Ja existe um tipo de consulta com este nome.");
        appointmentType.Name = name;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(appointmentType.Id, appointmentType.Name);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var appointmentType = await dbContext.AppointmentTypes.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, cancellationToken)
            ?? throw new KeyNotFoundException("Tipo de consulta nao encontrado.");
        if (await dbContext.Appointments.AnyAsync(x => x.AppointmentTypeId == id, cancellationToken))
            throw new InvalidOperationException("Tipo vinculado a consultas nao pode ser excluido.");
        appointmentType.DeletedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

public sealed class ProductService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    public async Task<PagedResult<ProductResponse>> ListAsync(ProductQuery query, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var products = dbContext.Products.AsNoTracking().Where(x => x.ClinicId == clinicId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim().ToLowerInvariant();
            products = products.Where(x => x.Name.ToLower().Contains(search));
        }
        var total = await products.CountAsync(ct);
        var items = await products.OrderBy(x => x.Name).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ProductResponse(x.Id, x.Name, x.Price, x.ApplicationCount, x.IsActive)).ToListAsync(ct);
        return new(items, query.Page, query.PageSize, total);
    }

    public async Task<ProductResponse> CreateAsync(ProductRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var name = request.Name.Trim();
        await EnsureUniqueName(clinicId, name, null, ct);
        var product = new Product { ClinicId = clinicId, Name = name, Price = request.Price, ApplicationCount = request.ApplicationCount, IsActive = request.IsActive };
        dbContext.Products.Add(product);
        await dbContext.SaveChangesAsync(ct);
        return Map(product);
    }

    public async Task<ProductResponse> UpdateAsync(Guid id, ProductRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var product = await dbContext.Products.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, ct)
            ?? throw new KeyNotFoundException("Produto nao encontrado.");
        var name = request.Name.Trim();
        await EnsureUniqueName(clinicId, name, id, ct);
        product.Name = name;
        product.Price = request.Price;
        product.ApplicationCount = request.ApplicationCount;
        product.IsActive = request.IsActive;
        await dbContext.SaveChangesAsync(ct);
        return Map(product);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var product = await dbContext.Products.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, ct)
            ?? throw new KeyNotFoundException("Produto nao encontrado.");
        if (await dbContext.PackageItems.AnyAsync(x => x.ProductId == id, ct))
            throw new InvalidOperationException("Produto vinculado a pacote nao pode ser excluido.");
        product.DeletedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct);
    }

    private async Task EnsureUniqueName(Guid clinicId, string name, Guid? exceptId, CancellationToken ct)
    {
        if (await dbContext.Products.AnyAsync(x => x.ClinicId == clinicId && x.Id != exceptId && x.Name.ToLower() == name.ToLower(), ct))
            throw new InvalidOperationException("Ja existe um produto com este nome.");
    }

    private static ProductResponse Map(Product product) => new(product.Id, product.Name, product.Price, product.ApplicationCount, product.IsActive);
}

public sealed class PackageService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    public async Task<PagedResult<PackageResponse>> ListAsync(PackageQuery query, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var packages = dbContext.Packages.AsNoTracking().Where(x => x.ClinicId == clinicId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim().ToLowerInvariant();
            packages = packages.Where(x => x.Name.ToLower().Contains(search));
        }
        var total = await packages.CountAsync(ct);
        var items = await packages.OrderBy(x => x.Name).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new PackageResponse(x.Id, x.Name, x.Price, x.IsActive,
                x.Items.OrderBy(i => i.Product.Name).Select(i => new PackageItemResponse(i.ProductId, i.Product.Name, i.ApplicationCount)).ToList()))
            .ToListAsync(ct);
        return new(items, query.Page, query.PageSize, total);
    }

    public async Task<PackageResponse> CreateAsync(PackageRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var name = request.Name.Trim();
        await Validate(clinicId, name, request.Items, null, ct);
        var package = new Package { ClinicId = clinicId, Name = name, Price = request.Price, IsActive = request.IsActive };
        package.Items = request.Items.Select(x => new PackageItem { ClinicId = clinicId, ProductId = x.ProductId, ApplicationCount = x.ApplicationCount }).ToList();
        dbContext.Packages.Add(package);
        await dbContext.SaveChangesAsync(ct);
        return await GetAsync(package.Id, clinicId, ct);
    }

    public async Task<PackageResponse> UpdateAsync(Guid id, PackageRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var package = await dbContext.Packages.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, ct)
            ?? throw new KeyNotFoundException("Pacote nao encontrado.");
        var name = request.Name.Trim();
        await Validate(clinicId, name, request.Items, id, ct);
        package.Name = name;
        package.Price = request.Price;
        package.IsActive = request.IsActive;
        var requestedItems = request.Items.ToDictionary(x => x.ProductId);
        dbContext.PackageItems.RemoveRange(package.Items.Where(x => !requestedItems.ContainsKey(x.ProductId)));
        foreach (var item in package.Items.Where(x => requestedItems.ContainsKey(x.ProductId)))
            item.ApplicationCount = requestedItems[item.ProductId].ApplicationCount;
        foreach (var item in request.Items.Where(x => package.Items.All(existing => existing.ProductId != x.ProductId)))
            package.Items.Add(new PackageItem { ClinicId = clinicId, PackageId = id, ProductId = item.ProductId, ApplicationCount = item.ApplicationCount });
        await dbContext.SaveChangesAsync(ct);
        return await GetAsync(id, clinicId, ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var package = await dbContext.Packages.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, ct)
            ?? throw new KeyNotFoundException("Pacote nao encontrado.");
        var now = DateTimeOffset.UtcNow;
        package.DeletedAt = now;
        foreach (var item in package.Items) item.DeletedAt = now;
        await dbContext.SaveChangesAsync(ct);
    }

    private async Task Validate(Guid clinicId, string name, IReadOnlyList<PackageItemRequest> items, Guid? exceptId, CancellationToken ct)
    {
        if (items.Count == 0) throw new InvalidOperationException("O pacote deve conter ao menos um produto.");
        if (items.Select(x => x.ProductId).Distinct().Count() != items.Count) throw new InvalidOperationException("O produto nao pode ser repetido no pacote.");
        if (await dbContext.Packages.AnyAsync(x => x.ClinicId == clinicId && x.Id != exceptId && x.Name.ToLower() == name.ToLower(), ct))
            throw new InvalidOperationException("Ja existe um pacote com este nome.");
        var productIds = items.Select(x => x.ProductId).ToList();
        if (await dbContext.Products.CountAsync(x => x.ClinicId == clinicId && x.IsActive && productIds.Contains(x.Id), ct) != productIds.Count)
            throw new InvalidOperationException("Todos os produtos do pacote devem existir e estar ativos.");
    }

private async Task<PackageResponse> GetAsync(Guid id, Guid clinicId, CancellationToken ct) =>
        await dbContext.Packages.AsNoTracking().Where(x => x.Id == id && x.ClinicId == clinicId)
            .Select(x => new PackageResponse(x.Id, x.Name, x.Price, x.IsActive,
                x.Items.OrderBy(i => i.Product.Name).Select(i => new PackageItemResponse(i.ProductId, i.Product.Name, i.ApplicationCount)).ToList()))
            .FirstAsync(ct);
}

public sealed class PatientApplicationService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    // Coalesce writes within the process. Balance concurrency tokens protect writes across API instances.
    private static readonly SemaphoreSlim ApplicationGate = new(1, 1);

    public async Task<IReadOnlyList<PatientApplicationBalanceResponse>> GrantBalanceAsync(
        Guid patientId, GrantApplicationBalanceRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        await RequirePatient(clinicId, patientId, ct);
        var source = ParseSource(request.Source);
        if (request.TreatmentClass is not null && request.TreatmentClass != (source == ApplicationBalanceSource.Package ? "Protocolo" : "Injetavel"))
            throw new InvalidOperationException("Classificação incompatível com a origem da venda.");

        await ApplicationGate.WaitAsync(ct);
        try
        {
            await StageGrantAsync(clinicId, patientId, source, request, ct);
            await dbContext.SaveChangesAsync(ct);
        }
        finally
        {
            ApplicationGate.Release();
        }

        return await ListBalancesAsync(patientId, clinicId, ct);
    }

    private async Task StageGrantAsync(Guid clinicId, Guid patientId, ApplicationBalanceSource source,
        GrantApplicationBalanceRequest request, CancellationToken ct)
    {
        if (source == ApplicationBalanceSource.Package && request.PackageId.HasValue)
        {
            var package = await dbContext.Packages
                .Include(x => x.Items)
                .FirstOrDefaultAsync(x => x.Id == request.PackageId && x.ClinicId == clinicId && x.IsActive, ct)
                ?? throw new KeyNotFoundException("Pacote nao encontrado.");
            await ReportSourcesService.RecordSaleAsync(dbContext, tenantProvider, clinicId, patientId, request.TreatmentClass ?? "Pacote",
                package.Name, package.Items.Sum(x => x.ApplicationCount), package.Price, ct);
            foreach (var item in package.Items)
                await GrantUnits(clinicId, patientId, item.ProductId, source, package.Id, item.ApplicationCount, ct);
        }
        else if (source == ApplicationBalanceSource.Individual && request.ProductId.HasValue)
        {
            var product = await RequireActiveProduct(clinicId, request.ProductId.Value, ct);
            await StageIndividualGrantAsync(clinicId, patientId, product, request.TreatmentClass ?? "Individual", ct);
        }
        else
        {
            throw new InvalidOperationException("Informe packageId para pacote ou productId para venda individual.");
        }
    }

    public async Task<ReceivableResponse> SellInjectableAsync(Guid patientId, SellInjectableRequest request, CancellationToken ct)
    {
        if (request.ProductId == Guid.Empty || request.SaleId == Guid.Empty || request.DueDate is not { Year: >= 1900 and <= 9998 } dueDate)
            throw new InvalidOperationException("Informe o identificador da venda, o produto e uma data de vencimento válida.");

        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var receivableId = StableId($"injectable-sale:{clinicId:D}:{request.SaleId:D}");
        var terms = FormattableString.Invariant(
            $"{receivableId:D}:{patientId:D}:{request.ProductId:D}:{dueDate:yyyy-MM-dd}:{request.ExpectedPrice:G29}:{request.ExpectedApplicationCount}");
        // Preserve the original fingerprint for single-unit sales made before quantity existed.
        if (request.Quantity != 1)
            terms += FormattableString.Invariant($":{request.Quantity}");
        var reference = "injectable-sale:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(terms)));

        await ApplicationGate.WaitAsync(ct);
        try
        {
            var replay = await FindInjectableSaleAsync(clinicId, patientId, receivableId, reference, ct);
            if (replay is not null)
                return replay;

            var patient = await dbContext.Patients.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == patientId && x.ClinicId == clinicId, ct)
                ?? throw new KeyNotFoundException("Paciente não encontrado.");
            var product = await RequireActiveProduct(clinicId, request.ProductId, ct);
            if (product.Price != request.ExpectedPrice || product.ApplicationCount != request.ExpectedApplicationCount)
                throw new DbUpdateConcurrencyException("O preço ou a quantidade de aplicações mudou. Confira o catálogo antes de confirmar a venda.");
            if (request.Quantity < 1 || (long)product.ApplicationCount * request.Quantity > int.MaxValue ||
                product.Price > decimal.MaxValue / request.Quantity)
                throw new InvalidOperationException("Quantidade inválida para esta venda.");
            var timezone = await dbContext.Clinics.Where(x => x.Id == clinicId).Select(x => x.Timezone).FirstAsync(ct);
            var receivable = new Receivable
            {
                Id = receivableId,
                ClinicId = clinicId,
                PatientId = patientId,
                OriginalAmount = product.Price * request.Quantity,
                DueDate = ReportDates.Utc(dueDate, TimeOnly.MinValue, AppHelpers.ResolveTimeZone(timezone)),
                Description = request.Quantity == 1 ? $"Injetável: {product.Name}" : $"Injetável: {request.Quantity} × {product.Name}"
            };

            await StageIndividualGrantAsync(clinicId, patientId, product, "Injetavel", ct, receivableId, reference, request.Quantity);
            dbContext.Receivables.Add(receivable);
            try
            {
                await dbContext.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A different API instance may have committed this sale first.
                var committed = await FindInjectableSaleAsync(clinicId, patientId, receivableId, reference, ct);
                if (committed is null)
                    throw;
                return committed;
            }

            return ToInjectableSaleResponse(receivable, patient.Name);
        }
        finally
        {
            ApplicationGate.Release();
        }
    }

    private async Task<ReceivableResponse?> FindInjectableSaleAsync(Guid clinicId, Guid patientId, Guid id, string reference, CancellationToken ct)
    {
        // The report record shares the receivable ID. Its immutable reference identifies the agreed sale terms.
        var savedReference = await dbContext.ReportSourceRecords.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.Id == id && x.Source == "vendas")
            .Select(x => x.Reference).FirstOrDefaultAsync(ct);
        if (savedReference is null)
            return null;

        var receivable = await dbContext.Receivables.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ClinicId == clinicId && x.Id == id, ct);
        if (savedReference != reference || receivable is null || receivable.PatientId != patientId)
            throw new DbUpdateConcurrencyException("O identificador já pertence a uma venda de injetável.");

        var name = await dbContext.Patients.Where(x => x.ClinicId == clinicId && x.Id == patientId).Select(x => x.Name).FirstOrDefaultAsync(ct);
        return ToInjectableSaleResponse(receivable, name);
    }

    private static ReceivableResponse ToInjectableSaleResponse(Receivable receivable, string? patientName) =>
        new(receivable.Id, receivable.AppointmentId, receivable.OriginalAmount, receivable.ReceivedAmount,
            receivable.OriginalAmount - receivable.ReceivedAmount, receivable.Status,
            receivable.DueDate, receivable.PatientId, patientName, receivable.Description);

    private static Guid StableId(string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));

    private async Task<Product> RequireActiveProduct(Guid clinicId, Guid productId, CancellationToken ct) =>
        await dbContext.Products.FirstOrDefaultAsync(x => x.Id == productId && x.ClinicId == clinicId && x.IsActive, ct)
        ?? throw new KeyNotFoundException("Produto não encontrado.");

    private async Task StageIndividualGrantAsync(Guid clinicId, Guid patientId, Product product, string treatmentClass,
        CancellationToken ct, Guid? saleRecordId = null, string? saleReference = null, int quantity = 1)
    {
        var units = product.ApplicationCount * quantity;
        await ReportSourcesService.RecordSaleAsync(dbContext, tenantProvider, clinicId, patientId, treatmentClass,
            product.Name, units, product.Price * quantity, ct, saleRecordId, saleReference);
        await GrantUnits(clinicId, patientId, product.Id, ApplicationBalanceSource.Individual, null, units, ct);
    }

    public async Task<IReadOnlyList<PatientApplicationBalanceResponse>> ListBalancesAsync(Guid patientId, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        return await ListBalancesAsync(patientId, clinicId, ct);
    }

    public async Task<PatientApplicationResponse> RecordApplicationAsync(Guid patientId, PatientApplicationRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        await RequirePatient(clinicId, patientId, ct);
        var product = await dbContext.Products.FirstOrDefaultAsync(x => x.Id == request.ProductId && x.ClinicId == clinicId, ct)
            ?? throw new KeyNotFoundException("Produto nao encontrado.");

        if (request.DoctorId.HasValue && !await dbContext.Doctors.AnyAsync(x => x.Id == request.DoctorId && x.ClinicId == clinicId, ct))
            throw new KeyNotFoundException("Medico nao encontrado.");

        await ApplicationGate.WaitAsync(ct);
        try
        {
            var balances = await dbContext.PatientProductBalances
                .Where(x => x.PatientId == patientId && x.ClinicId == clinicId && x.ProductId == request.ProductId)
                .ToListAsync(ct);
            if (request.BalanceId.HasValue)
            {
                balances = balances.Where(x => x.Id == request.BalanceId.Value).ToList();
                if (balances.Count == 0)
                    throw new InvalidOperationException("Saldo informado nao encontrado para este produto.");
            }

            var pool = balances.Where(x => x.UsedUnits < x.PurchasedUnits).OrderBy(x => x.CreatedAt).ToList();
            var available = pool.Sum(x => x.PurchasedUnits - x.UsedUnits);
            if (available < request.Quantity)
                throw new InvalidOperationException($"Saldo insuficiente de {product.Name}. Restam {available} aplicacao(oes).");

            var toConsume = request.Quantity;
            foreach (var line in pool)
            {
                var free = line.PurchasedUnits - line.UsedUnits;
                if (free <= 0) continue;
                var take = Math.Min(free, toConsume);
                line.UsedUnits += take;
                toConsume -= take;
                if (toConsume == 0) break;
            }

            var application = new PatientApplication
            {
                ClinicId = clinicId,
                PatientId = patientId,
                ProductId = request.ProductId,
                Quantity = request.Quantity,
                AppliedAt = request.AppliedAt ?? DateTimeOffset.UtcNow,
                DoctorId = request.DoctorId,
                Notes = request.Notes
            };
            dbContext.PatientApplications.Add(application);
            await dbContext.SaveChangesAsync(ct);

            return new PatientApplicationResponse(application.Id, application.ProductId, product.Name, application.Quantity,
                application.AppliedAt, application.DoctorId, null, application.Notes);
        }
        finally
        {
            ApplicationGate.Release();
        }
    }

    public async Task<IReadOnlyList<PatientApplicationResponse>> ListApplicationsAsync(Guid patientId, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        await RequirePatient(clinicId, patientId, ct);
        return await dbContext.PatientApplications.AsNoTracking()
            .Where(x => x.PatientId == patientId && x.ClinicId == clinicId)
            .OrderByDescending(x => x.AppliedAt)
            .Select(x => new PatientApplicationResponse(x.Id, x.ProductId, x.Product!.Name, x.Quantity, x.AppliedAt,
                x.DoctorId, x.Doctor != null ? x.Doctor.Name : null, x.Notes))
            .ToListAsync(ct);
    }

    private static ApplicationBalanceSource ParseSource(string source) =>
        source.ToLowerInvariant() switch
        {
            "package" => ApplicationBalanceSource.Package,
            "individual" => ApplicationBalanceSource.Individual,
            _ => throw new InvalidOperationException("Source deve ser package ou individual.")
        };

    private async Task<List<PatientApplicationBalanceResponse>> ListBalancesAsync(Guid patientId, Guid clinicId, CancellationToken ct)
    {
        await RequirePatient(clinicId, patientId, ct);
        return await dbContext.PatientProductBalances.AsNoTracking()
            .Where(x => x.PatientId == patientId && x.ClinicId == clinicId)
            .OrderBy(x => x.Product!.Name)
            .Select(x => new PatientApplicationBalanceResponse(x.Id, x.ProductId, x.Product!.Name, x.Source.ToString(),
                x.PackageId, x.Package != null ? x.Package.Name : null, x.PurchasedUnits, x.UsedUnits, x.PurchasedUnits - x.UsedUnits))
            .ToListAsync(ct);
    }

    private async Task GrantUnits(Guid clinicId, Guid patientId, Guid productId, ApplicationBalanceSource source, Guid? packageId, int units, CancellationToken ct)
    {
        var matchingBalances = dbContext.PatientProductBalances
            .Where(x => x.ClinicId == clinicId && x.PatientId == patientId && x.ProductId == productId
                && x.Source == source && x.PackageId == packageId);
        var balance = await matchingBalances.FirstOrDefaultAsync(ct);
        if (balance is null)
        {
            var retiredCount = await matchingBalances.IgnoreQueryFilters().CountAsync(x => x.DeletedAt != null, ct);
            dbContext.PatientProductBalances.Add(new PatientProductBalance
            {
                // Legacy balances keep their IDs. A stable ID prevents duplicate first grants across API instances.
                Id = StableId(FormattableString.Invariant(
                    $"application-balance:{clinicId:D}:{patientId:D}:{productId:D}:{(int)source}:{packageId:D}:{retiredCount}")),
                ClinicId = clinicId,
                PatientId = patientId,
                ProductId = productId,
                Source = source,
                PackageId = packageId,
                PurchasedUnits = units
            });
        }
        else
        {
            if (balance.PurchasedUnits > int.MaxValue - units)
                throw new InvalidOperationException("A quantidade excede o limite de aplicações do paciente.");
            balance.PurchasedUnits += units;
        }
    }

    private async Task RequirePatient(Guid clinicId, Guid patientId, CancellationToken ct)
    {
        if (!await dbContext.Patients.AnyAsync(x => x.ClinicId == clinicId && x.Id == patientId, ct))
            throw new KeyNotFoundException("Paciente nao encontrado.");
    }
}

public sealed class DashboardService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    public async Task<DashboardSummaryResponse> GetSummaryAsync(Guid? doctorId = null, CancellationToken cancellationToken = default)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var clinic = await dbContext.Clinics.FirstAsync(x => x.Id == clinicId, cancellationToken);
        var zone = AppHelpers.ResolveTimeZone(clinic.Timezone);
        var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var localDayStart = new DateTime(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, DateTimeKind.Unspecified);
        var dayStart = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localDayStart, zone));
        var dayEnd = dayStart.AddDays(1);
        var monthStartLocal = new DateTime(localNow.Year, localNow.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var monthStart = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(monthStartLocal, zone));
        var monthEnd = monthStart.AddMonths(1);

        var appointmentsToday = await dbContext.Appointments.CountAsync(x => x.ClinicId == clinicId && x.StartAt >= dayStart && x.StartAt < dayEnd && x.DeletedAt == null
            && (!doctorId.HasValue || x.DoctorId == doctorId.Value), cancellationToken);
        var confirmedToday = await dbContext.Appointments.CountAsync(x => x.ClinicId == clinicId && x.StartAt >= dayStart && x.StartAt < dayEnd && x.ConfirmationStatus == ConfirmationStatus.Confirmed && x.DeletedAt == null
            && (!doctorId.HasValue || x.DoctorId == doctorId.Value), cancellationToken);
        var cancelledToday = await dbContext.Appointments.CountAsync(x => x.ClinicId == clinicId && x.StartAt >= dayStart && x.StartAt < dayEnd && x.Status == AppointmentStatus.Cancelled && x.DeletedAt == null
            && (!doctorId.HasValue || x.DoctorId == doctorId.Value), cancellationToken);
        var noShowCount = await dbContext.Appointments.CountAsync(x => x.ClinicId == clinicId && x.StartAt >= monthStart && x.StartAt < monthEnd && x.Status == AppointmentStatus.NoShow && x.DeletedAt == null
            && (!doctorId.HasValue || x.DoctorId == doctorId.Value), cancellationToken);
        var monthlyAppointments = await dbContext.Appointments.CountAsync(x => x.ClinicId == clinicId && x.StartAt >= monthStart && x.StartAt < monthEnd && x.DeletedAt == null
            && (!doctorId.HasValue || x.DoctorId == doctorId.Value), cancellationToken);
        var monthlyRevenue = await dbContext.VisiblePayments(tenantProvider).Where(x => x.PaidAt >= monthStart && x.PaidAt < monthEnd)
            .SumAsync(x => (decimal?)x.Amount, cancellationToken) ?? 0m;
        var monthlyExpenses = tenantProvider.Role == UserRole.Doctor ? 0m : await dbContext.Expenses.Where(x => x.ClinicId == clinicId && x.PaidAt >= monthStart && x.PaidAt < monthEnd && x.DeletedAt == null && x.Status == ExpenseStatus.Paid)
            .SumAsync(x => (decimal?)x.Amount, cancellationToken) ?? 0m;

        var confirmationRate = appointmentsToday == 0 ? 0d : confirmedToday / (double)appointmentsToday;
        var noShowRate = monthlyAppointments == 0 ? 0d : noShowCount / (double)monthlyAppointments;

        return new DashboardSummaryResponse(appointmentsToday, confirmedToday, cancelledToday, monthlyRevenue, noShowRate, confirmationRate, monthlyExpenses, monthlyRevenue - monthlyExpenses);
    }

}

public sealed class PatientPortalService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider,
    IJwtTokenService jwtTokenService)
{
    public async Task<PatientPortalAuthResponse> LoginAsync(PatientPortalLoginRequest request, CancellationToken cancellationToken)
    {
        var normalizedCpf = AppHelpers.NormalizeDigits(request.Cpf);
        if (normalizedCpf.Length == 0 || !Guid.TryParse(request.AccessToken, out var tokenGuid))
        {
            throw new UnauthorizedAccessException("Credenciais invalidas.");
        }

        var patient = await dbContext.Patients
            .AsNoTracking()
            .Include(x => x.HealthInsuranceRef)
            .FirstOrDefaultAsync(x => x.Cpf == normalizedCpf && x.PatientAccessToken == tokenGuid && x.DeletedAt == null, cancellationToken)
            ?? throw new UnauthorizedAccessException("CPF ou token invalido.");

        var accessToken = jwtTokenService.GeneratePatientToken(patient);
        var expiresAt = DateTimeOffset.UtcNow.AddDays(7);
        var profile = ToProfile(patient);
        return new PatientPortalAuthResponse(accessToken, expiresAt, profile);
    }

    public async Task<PatientPortalProfileResponse> GetProfileAsync(CancellationToken cancellationToken)
    {
        var patientId = RequirePatientId();
        var patient = await dbContext.Patients
            .AsNoTracking()
            .Include(x => x.HealthInsuranceRef)
            .FirstOrDefaultAsync(x => x.Id == patientId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Paciente nao encontrado.");
        return ToProfile(patient);
    }

    public async Task<IReadOnlyList<PatientPortalAppointmentResponse>> GetAppointmentsAsync(CancellationToken cancellationToken)
    {
        var patientId = RequirePatientId();
        return await dbContext.Appointments
            .AsNoTracking()
            .Include(x => x.AppointmentType)
            .Include(x => x.Doctor).ThenInclude(x => x.DoctorSpecialties).ThenInclude(x => x.Specialty)
            .Where(x => x.PatientId == patientId && x.DeletedAt == null)
            .OrderByDescending(x => x.StartAt)
            .Select(x => new PatientPortalAppointmentResponse(
                x.Id,
                x.Doctor != null ? x.Doctor.Name : "Medico",
                x.Doctor != null && x.Doctor.DoctorSpecialties.Any()
                    ? x.Doctor.DoctorSpecialties.First().Specialty.Name
                    : "",
                x.StartAt,
                x.EndAt,
                x.Status,
                x.AppointmentType.Name,
                x.Notes,
                x.Amount))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PatientPortalReceivableResponse>> GetReceivablesAsync(CancellationToken cancellationToken)
    {
        var patientId = RequirePatientId();
        return await dbContext.Receivables
            .AsNoTracking()
            .Where(x => x.DeletedAt == null && (x.PatientId == patientId || (x.Appointment != null && x.Appointment.PatientId == patientId)))
            .Select(r => new PatientPortalReceivableResponse(
                    r.Id,
                    r.OriginalAmount,
                    r.ReceivedAmount,
                    r.OriginalAmount - r.ReceivedAmount,
                    r.Status,
                    r.DueDate))
            .OrderByDescending(x => x.DueDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PatientDocumentResponse>> GetDocumentsAsync(CancellationToken cancellationToken)
    {
        var patientId = RequirePatientId();
        return await dbContext.PatientDocuments
            .AsNoTracking()
            .Where(x => x.PatientId == patientId && x.DeletedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new PatientDocumentResponse(x.Id, x.FileName, x.ContentType, x.SizeInBytes, x.StoragePath))
            .ToListAsync(cancellationToken);
    }

    public async Task<Guid> RegenerateAccessTokenAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var patient = await dbContext.Patients
            .FirstOrDefaultAsync(x => x.Id == patientId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Paciente nao encontrado.");
        patient.PatientAccessToken = Guid.NewGuid();
        patient.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return patient.PatientAccessToken;
    }

    private Guid RequirePatientId() =>
        tenantProvider.UserId ?? throw new UnauthorizedAccessException("Sessao de paciente invalida.");

    private static PatientPortalProfileResponse ToProfile(Patient patient) =>
        new(patient.Id, patient.Name, patient.Cpf, patient.BirthDate, patient.Phone, patient.Email, patient.HealthInsuranceRef?.Name ?? patient.HealthInsurance);
}

// ── HealthInsurance ──

public sealed class HealthInsuranceService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    public async Task<PagedResult<HealthInsuranceResponse>> ListAsync(HealthInsuranceQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var queryable = dbContext.HealthInsurances.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        var search = query.Search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(search))
            queryable = queryable.Where(x => x.Name.ToLower().Contains(search));

        var total = await queryable.CountAsync(cancellationToken);
        var items = await queryable
            .OrderBy(x => x.Name)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => new HealthInsuranceResponse(x.Id, x.Name, x.Phone, x.ContactName))
            .ToListAsync(cancellationToken);

        return new PagedResult<HealthInsuranceResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<HealthInsuranceResponse> CreateAsync(CreateHealthInsuranceRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var exists = await dbContext.HealthInsurances.AnyAsync(
            x => x.ClinicId == clinicId && x.Name == request.Name && x.DeletedAt == null, cancellationToken);
        if (exists) throw new InvalidOperationException("Convenio ja cadastrado.");

        var hi = new HealthInsurance
        {
            ClinicId = clinicId,
            Name = request.Name,
            Phone = request.Phone,
            ContactName = request.ContactName
        };
        dbContext.HealthInsurances.Add(hi);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new HealthInsuranceResponse(hi.Id, hi.Name, hi.Phone, hi.ContactName);
    }

    public async Task<HealthInsuranceResponse> UpdateAsync(Guid id, UpdateHealthInsuranceRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var hi = await dbContext.HealthInsurances
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Convenio nao encontrado.");

        hi.Name = request.Name;
        hi.Phone = request.Phone;
        hi.ContactName = request.ContactName;
        hi.UpdatedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        return new HealthInsuranceResponse(hi.Id, hi.Name, hi.Phone, hi.ContactName);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var hi = await dbContext.HealthInsurances
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Convenio nao encontrado.");

        hi.DeletedAt = DateTimeOffset.UtcNow;
        hi.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

// ── Specialty ──

public sealed class SpecialtyService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    public async Task<PagedResult<SpecialtyResponse>> ListAsync(SpecialtyQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var queryable = dbContext.Specialties.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        var search = query.Search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(search))
            queryable = queryable.Where(x => x.Name.ToLower().Contains(search));

        var total = await queryable.CountAsync(cancellationToken);
        var items = await queryable
            .OrderBy(x => x.Name)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(s => new SpecialtyResponse(
                s.Id, s.Name,
                s.DoctorSpecialties
                    .Where(ds => ds.Doctor != null)
                    .Select(ds => new SpecialtyDoctorItem(ds.Doctor.Id, ds.Doctor.Name, ds.Doctor.Crm))
                    .ToList()))
            .ToListAsync(cancellationToken);

        return new PagedResult<SpecialtyResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<SpecialtyResponse> CreateAsync(CreateSpecialtyRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var exists = await dbContext.Specialties.AnyAsync(
            x => x.ClinicId == clinicId && x.Name == request.Name && x.DeletedAt == null, cancellationToken);
        if (exists) throw new InvalidOperationException("Especialidade ja cadastrada.");

        var specialty = new Specialty { ClinicId = clinicId, Name = request.Name };
        dbContext.Specialties.Add(specialty);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new SpecialtyResponse(specialty.Id, specialty.Name, []);
    }

    public async Task<SpecialtyResponse> UpdateAsync(Guid id, UpdateSpecialtyRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var specialty = await dbContext.Specialties
            .Include(x => x.DoctorSpecialties).ThenInclude(x => x.Doctor)
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Especialidade nao encontrada.");

        specialty.Name = request.Name;
        specialty.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        var doctors = specialty.DoctorSpecialties?
            .Where(ds => ds.Doctor != null)
            .Select(ds => new SpecialtyDoctorItem(ds.Doctor.Id, ds.Doctor.Name, ds.Doctor.Crm))
            .ToList() ?? [];

        return new SpecialtyResponse(specialty.Id, specialty.Name, doctors);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var specialty = await dbContext.Specialties
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Especialidade nao encontrada.");

        specialty.DeletedAt = DateTimeOffset.UtcNow;
        specialty.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

// ── DoctorAvailability ──

public sealed class DoctorAvailabilityService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    public async Task<PagedResult<DoctorAvailabilityResponse>> ListAsync(AvailabilityQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var queryable = dbContext.DoctorAvailabilities.AsNoTracking()
            .Include(x => x.Doctor)
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        if (query.DoctorId.HasValue)
            queryable = queryable.Where(x => x.DoctorId == query.DoctorId.Value);

        var total = await queryable.CountAsync(cancellationToken);
        var items = await queryable
            .OrderBy(x => x.Doctor.Name).ThenBy(x => x.DayOfWeek).ThenBy(x => x.StartTime)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => new DoctorAvailabilityResponse(
                x.Id, x.DoctorId, x.Doctor.Name,
                (int)x.DayOfWeek,
                x.StartTime.ToString(@"hh\:mm"),
                x.EndTime.ToString(@"hh\:mm"),
                x.IsAvailable))
            .ToListAsync(cancellationToken);

        return new PagedResult<DoctorAvailabilityResponse>(items, query.Page, query.PageSize, total);
    }

    public async Task<DoctorAvailabilityResponse> CreateAsync(CreateAvailabilityRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var doctor = await dbContext.Doctors
            .FirstOrDefaultAsync(x => x.Id == request.DoctorId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Medico nao encontrado.");

        var start = TimeSpan.Parse(request.StartTime);
        var end = TimeSpan.Parse(request.EndTime);

        var overlap = await dbContext.DoctorAvailabilities.AnyAsync(
            x => x.DoctorId == request.DoctorId && x.DayOfWeek == (DayOfWeek)request.DayOfWeek
              && x.DeletedAt == null && x.StartTime < end && x.EndTime > start, cancellationToken);
        if (overlap)
            throw new InvalidOperationException("Horario conflitante com outro periodo ja cadastrado.");

        var av = new DoctorAvailability
        {
            ClinicId = clinicId,
            DoctorId = request.DoctorId,
            DayOfWeek = (DayOfWeek)request.DayOfWeek,
            StartTime = start,
            EndTime = end,
            IsAvailable = request.IsAvailable
        };

        dbContext.DoctorAvailabilities.Add(av);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new DoctorAvailabilityResponse(av.Id, av.DoctorId, doctor.Name, request.DayOfWeek, request.StartTime, request.EndTime, av.IsAvailable);
    }

    public async Task<DoctorAvailabilityResponse> UpdateAsync(Guid id, UpdateAvailabilityRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var av = await dbContext.DoctorAvailabilities
            .Include(x => x.Doctor)
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Disponibilidade nao encontrada.");

        var start = TimeSpan.Parse(request.StartTime);
        var end = TimeSpan.Parse(request.EndTime);

        av.DayOfWeek = (DayOfWeek)request.DayOfWeek;
        av.StartTime = start;
        av.EndTime = end;
        av.IsAvailable = request.IsAvailable;
        av.UpdatedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        return new DoctorAvailabilityResponse(av.Id, av.DoctorId, av.Doctor.Name, request.DayOfWeek, request.StartTime, request.EndTime, av.IsAvailable);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var av = await dbContext.DoctorAvailabilities
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Disponibilidade nao encontrada.");

        av.DeletedAt = DateTimeOffset.UtcNow;
        av.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

// ── DoctorScheduleBlock ──

public sealed class DoctorScheduleBlockService(
    IApplicationDbContext dbContext,
    ITenantProvider tenantProvider)
{
    private static readonly TimeSpan MaxDuration = TimeSpan.FromDays(92);

    public async Task<PagedResult<DoctorScheduleBlockResponse>> ListAsync(ScheduleBlockQuery query, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 500);
        var queryable = dbContext.DoctorScheduleBlocks.AsNoTracking()
            .Include(x => x.Doctor)
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

        if (query.DoctorId.HasValue)
            queryable = queryable.Where(x => x.DoctorId == query.DoctorId.Value);

        if (query.From.HasValue || query.To.HasValue)
        {
            var clinic = await dbContext.Clinics.AsNoTracking().FirstAsync(x => x.Id == clinicId, cancellationToken);
            var zone = AppHelpers.ResolveTimeZone(clinic.Timezone);
            if (query.From.HasValue)
            {
                var fromUtc = ClinicDayStartUtc(query.From.Value, zone);
                queryable = queryable.Where(x => x.EndAt > fromUtc);
            }
            if (query.To.HasValue)
            {
                var toUtc = ClinicDayStartUtc(query.To.Value.AddDays(1), zone);
                queryable = queryable.Where(x => x.StartAt < toUtc);
            }
        }

        var total = await queryable.CountAsync(cancellationToken);
        var items = await queryable
            .OrderBy(x => x.StartAt).ThenBy(x => x.Doctor.Name)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new DoctorScheduleBlockResponse(x.Id, x.DoctorId, x.Doctor.Name, x.StartAt, x.EndAt, x.Reason, null))
            .ToListAsync(cancellationToken);

        return new PagedResult<DoctorScheduleBlockResponse>(items, page, pageSize, total);
    }

    public async Task<DoctorScheduleBlockResponse> CreateAsync(CreateScheduleBlockRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);

        var doctor = await dbContext.Doctors
            .FirstOrDefaultAsync(x => x.Id == request.DoctorId && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Medico nao encontrado.");

        if (tenantProvider.Role == UserRole.Doctor)
            await EnsureOwnDoctorAsync(clinicId, doctor.Id, cancellationToken);

        var start = request.StartAt.ToUniversalTime();
        var end = request.EndAt.ToUniversalTime();
        if (end <= start)
            throw new InvalidOperationException("O fim do compromisso deve ser posterior ao inicio.");
        if (end - start > MaxDuration)
            throw new InvalidOperationException("O compromisso nao pode ultrapassar 92 dias.");
        if (end <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("O compromisso deve terminar no futuro.");

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > 200 })
            throw new InvalidOperationException("Motivo deve ter no maximo 200 caracteres.");

        var duplicate = await dbContext.DoctorScheduleBlocks.AnyAsync(x =>
            x.ClinicId == clinicId && x.DoctorId == doctor.Id && x.DeletedAt == null &&
            x.StartAt == start && x.EndAt == end, cancellationToken);
        if (duplicate)
            throw new InvalidOperationException("Ja existe um compromisso identico para este medico.");

        var block = new DoctorScheduleBlock
        {
            ClinicId = clinicId,
            DoctorId = doctor.Id,
            StartAt = start,
            EndAt = end,
            Reason = reason
        };
        dbContext.DoctorScheduleBlocks.Add(block);
        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId,
            UserId = tenantProvider.UserId,
            Action = "doctor_schedule_block.created",
            EntityName = nameof(DoctorScheduleBlock),
            EntityId = block.Id,
            PayloadJson = JsonSerializer.Serialize(new { doctorId = doctor.Id, startAt = start, endAt = end })
        });
        await dbContext.SaveChangesAsync(cancellationToken);

        var conflicting = await dbContext.Appointments.AsNoTracking().CountAsync(x =>
            x.ClinicId == clinicId && x.DoctorId == doctor.Id && x.DeletedAt == null &&
            (x.Status == AppointmentStatus.Scheduled || x.Status == AppointmentStatus.Confirmed) &&
            x.StartAt < end && x.EndAt > start, cancellationToken);

        return new DoctorScheduleBlockResponse(block.Id, block.DoctorId, doctor.Name, block.StartAt, block.EndAt, block.Reason, conflicting);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var block = await dbContext.DoctorScheduleBlocks
            .FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId && x.DeletedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("Compromisso nao encontrado.");

        if (tenantProvider.Role == UserRole.Doctor)
            await EnsureOwnDoctorAsync(clinicId, block.DoctorId, cancellationToken);

        block.DeletedAt = DateTimeOffset.UtcNow;
        block.UpdatedAt = DateTimeOffset.UtcNow;
        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = clinicId,
            UserId = tenantProvider.UserId,
            Action = "doctor_schedule_block.deleted",
            EntityName = nameof(DoctorScheduleBlock),
            EntityId = block.Id,
            PayloadJson = JsonSerializer.Serialize(new { doctorId = block.DoctorId })
        });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureOwnDoctorAsync(Guid clinicId, Guid doctorId, CancellationToken cancellationToken)
    {
        var userId = tenantProvider.UserId ?? throw new UnauthorizedAccessException();
        var email = await dbContext.Users.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.Id == userId && x.IsActive)
            .Select(x => x.Email)
            .FirstOrDefaultAsync(cancellationToken) ?? throw new UnauthorizedAccessException();
        var ownDoctorId = await dbContext.Doctors.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.Email == email && x.IsActive)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (ownDoctorId != doctorId)
            throw new ForbiddenAccessException("Medicos so podem gerenciar os compromissos da propria agenda.");
    }

    private static DateTimeOffset ClinicDayStartUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = new DateTime(date.Year, date.Month, date.Day, 0, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
    }
}

public sealed class TenantIntegrationService(IApplicationDbContext dbContext, ITenantProvider tenantProvider)
{
    public async Task<TenantIntegrationResponse> GetAllAsync(CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var defaultMinutes = await dbContext.Clinics.AsNoTracking()
            .Where(x => x.Id == clinicId)
            .Select(x => x.DefaultAppointmentMinutes)
            .SingleOrDefaultAsync(cancellationToken);

        var whatsapp = await dbContext.ClinicWhatsAppConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        var payment = await dbContext.ClinicPaymentGatewayConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        var notification = await dbContext.ClinicNotificationConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        var branding = await dbContext.ClinicBrandings.AsNoTracking().SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);

        return new TenantIntegrationResponse(
            whatsapp is null ? null : new WhatsAppConfigResponse(whatsapp.Id, whatsapp.PhoneNumberOfId, whatsapp.WABAId, whatsapp.IsEnabled),
            payment is null ? null : new PaymentGatewayConfigResponse(payment.Id, payment.Provider, payment.Environment, payment.IsEnabled),
            notification is null ? null : new NotificationConfigResponse(notification.Id, notification.ReminderHoursBefore, notification.ChannelsJson, notification.QuietHoursStart, notification.QuietHoursEnd, notification.EnableAutoReminders),
            branding is null ? null : new BrandingResponse(branding.Id, branding.LogoUrl, branding.PrimaryColor, branding.SecondaryColor, branding.CustomClinicName),
            defaultMinutes);
    }

    public async Task<WhatsAppConfigResponse> UpsertWhatsAppAsync(UpdateWhatsAppConfigRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var existing = await dbContext.ClinicWhatsAppConfigs.SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        if (existing is null) { existing = new ClinicWhatsAppConfig { ClinicId = clinicId }; dbContext.ClinicWhatsAppConfigs.Add(existing); }
        existing.PhoneNumberOfId = request.PhoneNumberOfId.Trim();
        existing.AccessToken = request.AccessToken;
        existing.WABAId = request.WABAId?.Trim();
        existing.IsEnabled = request.IsEnabled;
        existing.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new WhatsAppConfigResponse(existing.Id, existing.PhoneNumberOfId, existing.WABAId, existing.IsEnabled);
    }

    public async Task<PaymentGatewayConfigResponse> UpsertPaymentGatewayAsync(UpdatePaymentGatewayConfigRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var existing = await dbContext.ClinicPaymentGatewayConfigs.SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        if (existing is null) { existing = new ClinicPaymentGatewayConfig { ClinicId = clinicId }; dbContext.ClinicPaymentGatewayConfigs.Add(existing); }
        existing.Provider = request.Provider;
        existing.ApiKey = request.ApiKey;
        existing.Secret = request.Secret;
        existing.Environment = request.Environment;
        existing.WebhookSecret = request.WebhookSecret;
        existing.IsEnabled = request.IsEnabled;
        existing.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new PaymentGatewayConfigResponse(existing.Id, existing.Provider, existing.Environment, existing.IsEnabled);
    }

    public async Task<NotificationConfigResponse> UpsertNotificationAsync(UpdateNotificationConfigRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var existing = await dbContext.ClinicNotificationConfigs.SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        if (existing is null) { existing = new ClinicNotificationConfig { ClinicId = clinicId }; dbContext.ClinicNotificationConfigs.Add(existing); }
        existing.ReminderHoursBefore = request.ReminderHoursBefore;
        existing.ChannelsJson = request.ChannelsJson;
        existing.QuietHoursStart = request.QuietHoursStart?.Trim();
        existing.QuietHoursEnd = request.QuietHoursEnd?.Trim();
        existing.EnableAutoReminders = request.EnableAutoReminders;
        existing.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new NotificationConfigResponse(existing.Id, existing.ReminderHoursBefore, existing.ChannelsJson, existing.QuietHoursStart, existing.QuietHoursEnd, existing.EnableAutoReminders);
    }

    public async Task<BrandingResponse> UpsertBrandingAsync(UpdateBrandingRequest request, CancellationToken cancellationToken)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        var existing = await dbContext.ClinicBrandings.SingleOrDefaultAsync(x => x.ClinicId == clinicId, cancellationToken);
        if (existing is null) { existing = new ClinicBranding { ClinicId = clinicId }; dbContext.ClinicBrandings.Add(existing); }
        existing.LogoUrl = request.LogoUrl?.Trim();
        existing.PrimaryColor = request.PrimaryColor?.Trim();
        existing.SecondaryColor = request.SecondaryColor?.Trim();
        existing.CustomClinicName = request.CustomClinicName?.Trim();
        existing.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new BrandingResponse(existing.Id, existing.LogoUrl, existing.PrimaryColor, existing.SecondaryColor, existing.CustomClinicName);
    }
}

internal static class AppHelpers
{
    internal static string NormalizeDigits(string value) => new(value.Where(char.IsDigit).ToArray());
    internal static string NormalizePhone(string phone)
    {
        var digits = new string(phone.Where(char.IsAsciiDigit).ToArray());
        return digits.Length is 10 or 11 ? "55" + digits : digits;
    }

    internal static bool ValidateCpf(string cpf)
    {
        var digits = NormalizeDigits(cpf);
        if (digits.Length != 11) return false;
        if (digits.All(c => c == digits[0])) return false;

        var sum1 = 0;
        for (var i = 0; i < 9; i++)
            sum1 += (digits[i] - '0') * (10 - i);
        var rest1 = sum1 % 11;
        var dig1 = rest1 < 2 ? 0 : 11 - rest1;
        if (digits[9] - '0' != dig1) return false;

        var sum2 = 0;
        for (var i = 0; i < 10; i++)
            sum2 += (digits[i] - '0') * (11 - i);
        var rest2 = sum2 % 11;
        var dig2 = rest2 < 2 ? 0 : 11 - rest2;
        return digits[10] - '0' == dig2;
    }

    internal static TimeZoneInfo ResolveTimeZone(string timezone)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time");
        }
    }

    internal static IOrderedQueryable<T> OrderByKey<T, TKey>(IQueryable<T> query, bool desc, Expression<Func<T, TKey>> keySelector)
        => desc ? query.OrderByDescending(keySelector) : query.OrderBy(keySelector);
}

internal static class TenantGuard
{
    internal static Guid RequireClinicId(ITenantProvider tenantProvider) =>
        tenantProvider.ClinicId ?? throw new InvalidOperationException("Contexto de clinica nao informado.");
}

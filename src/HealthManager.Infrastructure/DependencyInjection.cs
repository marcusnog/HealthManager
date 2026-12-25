using Amazon.S3;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure.Integrations;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.Security.Claims;

namespace HealthManager.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var jwtSecret = configuration["JWT_SECRET"];
        if (environment.IsProduction() && string.IsNullOrWhiteSpace(jwtSecret))
            throw new InvalidOperationException("JWT_SECRET must be set in production.");
        if (environment.IsStaging() && (string.IsNullOrWhiteSpace(jwtSecret) ||
            string.IsNullOrWhiteSpace(configuration["DATABASE_URL"]) ||
            bool.TryParse(configuration["USE_INMEMORY_DATABASE"], out var inMemory) && inMemory))
            throw new InvalidOperationException("Staging requires a dedicated JWT_SECRET and persistent DATABASE_URL.");

        services.Configure<JwtOptions>(options =>
        {
            options.Issuer = configuration["JWT_ISSUER"] ?? "healthmanager";
            options.Audience = configuration["JWT_AUDIENCE"] ?? "healthmanager-web";
            options.Secret = jwtSecret ?? "change-me-super-secret-key-32-bytes";
            options.AccessTokenMinutes = int.TryParse(configuration["JWT_ACCESS_TOKEN_MINUTES"], out var accessMinutes) ? accessMinutes : 30;
            options.RefreshTokenDays = int.TryParse(configuration["JWT_REFRESH_TOKEN_DAYS"], out var refreshDays) ? refreshDays : 30;
        });

        services.AddStripeSubscriptions(configuration, environment);
        services.AddSubscriptionInvitationSender(configuration, environment);
        var invitationProtection = services.AddDataProtection().SetApplicationName("HealthManager");
        if (environment.IsEnvironment("Testing"))
            invitationProtection.UseEphemeralDataProtectionProvider();
        // Live invitation tokens must survive restarts. Outside live nothing changes.
        if (StripeSubscriptionOptions.FromConfiguration(configuration, environment).Mode == SubscriptionMode.Live)
            invitationProtection.PersistKeysToFileSystem(new DirectoryInfo(configuration["SUBSCRIPTION_KEY_DIRECTORY"]!));
        if (environment.IsStaging())
        {
            var keyPath = configuration["SUBSCRIPTION_KEY_DIRECTORY"];
            if (string.IsNullOrWhiteSpace(keyPath) || !Path.IsPathFullyQualified(keyPath))
                throw new InvalidOperationException("Staging requires a persistent SUBSCRIPTION_KEY_DIRECTORY.");
            invitationProtection.SetApplicationName("HealthManager.Staging")
                .PersistKeysToFileSystem(new DirectoryInfo(keyPath));
        }
        services.AddSingleton<ISubscriptionInvitationTokens, SubscriptionInvitationTokens>();
        services.AddHttpContextAccessor();
        services.AddScoped<ITenantProvider, RequestTenantProvider>();
        services.AddScoped<IPasswordHasher, PasswordHasher>();
        if (!string.IsNullOrWhiteSpace(configuration["AWS_S3_BUCKET"]))
            services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client());
        services.AddScoped<IStorageService, StorageService>();
        services.AddScoped<IOutboxService, OutboxService>();
        services.AddScoped<IJwtTokenService, JwtTokenService>();
        services.AddScoped<OutboxProcessor>();

        services.AddDbContext<AppDbContext>((serviceProvider, options) =>
        {
            var useInMemoryDatabase = bool.TryParse(configuration["USE_INMEMORY_DATABASE"], out var parsed) && parsed;

            if (useInMemoryDatabase)
            {
                var databaseName = configuration["INMEMORY_DATABASE_NAME"] ?? $"healthmanager-{Guid.NewGuid()}";
                options.UseInMemoryDatabase(databaseName);
                return;
            }

            var connectionString = configuration["DATABASE_URL"]
                                   ?? configuration.GetConnectionString("DefaultConnection")
                                   ?? "Host=localhost;Port=5432;Database=healthmanager;Username=postgres;Password=postgres";

            options.UseNpgsql(connectionString);
        });

        services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddHttpClient("MetaCloudApi");
        services.AddScoped<IMetaCloudApiClient, MetaCloudApiClient>();
        var anthropicKey = configuration["ANTHROPIC_API_KEY"];
        services.AddSingleton<IReportAssistantModel>(new AnthropicReportAssistantModel(
            string.IsNullOrWhiteSpace(anthropicKey) ? null : new Anthropic.AnthropicClient { ApiKey = anthropicKey },
            string.IsNullOrWhiteSpace(configuration["ASSISTANT_MODEL"]) ? AnthropicReportAssistantModel.DefaultModel : configuration["ASSISTANT_MODEL"]!));
        services.AddHttpClient<IEvolutionAtendimentoClient, EvolutionAtendimentoClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var principal = context.Principal!;
                        if (principal.IsInRole(UserRole.Patient.ToString())) return;
                        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
                        {
                            context.Fail("Usuario invalido.");
                            return;
                        }
                        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                        var user = await db.Users.IgnoreQueryFilters().AsNoTracking()
                            .FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null && x.IsActive, context.HttpContext.RequestAborted);
                        if (user is null || principal.FindFirstValue("clinic_id") != user.ClinicId?.ToString())
                        {
                            context.Fail("Sessao invalida.");
                            return;
                        }
                        var identity = (ClaimsIdentity)principal.Identity!;
                        foreach (var claim in identity.FindAll(Permissions.ClaimType).Concat(identity.FindAll(identity.RoleClaimType)).ToArray())
                            identity.RemoveClaim(claim);
                        identity.AddClaim(new Claim(identity.RoleClaimType, user.Role.ToString()));
                        identity.AddClaims(Permissions.ForUser(user).Select(value => new Claim(Permissions.ClaimType, value)));
                    }
                };
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = configuration["JWT_ISSUER"] ?? "healthmanager",
                    ValidAudience = configuration["JWT_AUDIENCE"] ?? "healthmanager-web",
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret ?? "change-me-super-secret-key-32-bytes"))
                };
            });

services.AddAuthorization(options =>
        {
            options.AddPolicy("PlatformAdminOnly", policy => policy.RequireRole(UserRole.PlatformAdmin.ToString()));
            options.AddPolicy("ClinicAdminOrSecretary", policy => policy.RequireRole(UserRole.Admin.ToString(), UserRole.Secretary.ToString()));
            options.AddPolicy("ClinicAdmin", policy => policy.RequireRole(UserRole.Admin.ToString()));
            options.AddPolicy("ClinicStaff", policy => policy.RequireRole(UserRole.Admin.ToString(), UserRole.Secretary.ToString(), UserRole.Doctor.ToString()));
            options.AddPolicy("ClinicAdminOrDoctor", policy => policy.RequireRole(UserRole.Admin.ToString(), UserRole.Doctor.ToString()));
            options.AddPolicy("DoctorOnly", policy => policy.RequireRole(UserRole.Doctor.ToString()));
            options.AddPolicy("PatientPortal", policy => policy.RequireRole(UserRole.Patient.ToString()));

            options.AddPolicy("FinanceCategoriesView", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinanceCategoriesView, Permissions.FinanceCategoriesManage));
            options.AddPolicy("FinanceCategoriesManage", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinanceCategoriesManage));
            options.AddPolicy("FinanceReceivablesView", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinanceReceivablesView, Permissions.FinanceReceivablesManage));
            options.AddPolicy("FinanceReceivablesManage", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinanceReceivablesManage));
            options.AddPolicy("FinancePayablesView", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinancePayablesView, Permissions.FinancePayablesManage));
            options.AddPolicy("FinancePayablesManage", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinancePayablesManage));
            options.AddPolicy("FinanceSummaryView", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinanceSummaryView));
            options.AddPolicy("FinanceSettlements", policy => policy.RequireClaim(Permissions.ClaimType, Permissions.FinanceSettlements));
        });

        return services;
    }
}

using System.Text.Json.Serialization;
using HealthManager.Api;
using HealthManager.Api.Hubs;
using HealthManager.Application;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Integrations;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

if (!string.IsNullOrWhiteSpace(builder.Configuration["SENTRY_DSN"]))
{
    builder.WebHost.UseSentry();
}

builder.Services.AddProblemDetails();
builder.Services
    .AddControllers(options => options.Filters.Add<HealthManager.Api.ScreenAccessFilter>())
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddHealthChecks();
var sandbox = builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing") ||
    (builder.Environment.IsStaging() && builder.Configuration["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] == "true");
var billing = StripeSubscriptionOptions.FromConfiguration(builder.Configuration, builder.Environment);
var subscriptionFeatures = sandbox || billing.Mode == SubscriptionMode.Live;
if (subscriptionFeatures)
{
    builder.Services.AddHostedService<SubscriptionSignupCleanup>();
    builder.Services.AddHostedService<SubscriptionInvitationDelivery>();
}
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
        await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails { Status = 429, Detail = "Muitas tentativas. Aguarde antes de tentar novamente." }, cancellationToken);
    options.AddPolicy("receivable-delete", context => RateLimitPartition.GetFixedWindowLimiter(
        context.RequestServices.GetRequiredService<ITenantProvider>().ClinicId?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(15), QueueLimit = 0 }));
    options.AddPolicy("subscription-signup", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(15), QueueLimit = 0 }));
    options.AddPolicy("subscription-complete", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(15), QueueLimit = 0 }));
    options.AddPolicy("subscription-resend", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(15), QueueLimit = 0 }));
    options.AddPolicy("subscription-sync", context => RateLimitPartition.GetFixedWindowLimiter(
        Guid.TryParse(context.User.FindFirst("clinic_id")?.Value, out var clinicId) ? clinicId.ToString("D") : "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("subscription-checkout", context => RateLimitPartition.GetFixedWindowLimiter(
        Guid.TryParse(context.User.FindFirst("clinic_id")?.Value, out var clinicId) ? clinicId.ToString("D") : "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("subscription-portal", context => RateLimitPartition.GetFixedWindowLimiter(
        Guid.TryParse(context.User.FindFirst("clinic_id")?.Value, out var clinicId) ? clinicId.ToString("D") : "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("report-assistant", context => RateLimitPartition.GetFixedWindowLimiter(
        context.RequestServices.GetRequiredService<ITenantProvider>().ClinicId?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
});
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient();
builder.Services.AddSignalR().AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);

var allowedOrigins = (builder.Configuration["CORS_ORIGINS"] ?? "http://localhost:3000")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials()));

// Only X-Forwarded-For from the listed networks is honored. Empty keeps the connection address.
var (trustedProxies, ignoredProxies) = TrustedProxies.Parse(builder.Configuration["FORWARDED_HEADERS_KNOWN_NETWORKS"]);

var app = builder.Build();

app.Logger.LogInformation("Subscription billing mode: {Mode}; new contracts accepted: {Sales}.", billing.Mode, billing.AcceptsNewContracts);
if (billing.PendingVariables.Count > 0)
    app.Logger.LogError("Subscription billing is off. Check these variables: {Variables}.", string.Join(", ", billing.PendingVariables));
if (ignoredProxies > 0)
    app.Logger.LogError("FORWARDED_HEADERS_KNOWN_NETWORKS has {Count} invalid or unrestricted entries, which were ignored.", ignoredProxies);
if (trustedProxies.Count > 0)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = null };
    forwarded.KnownProxies.Clear();
    forwarded.KnownIPNetworks.Clear();
    foreach (var network in trustedProxies) forwarded.KnownIPNetworks.Add(network);
    app.UseForwardedHeaders(forwarded);
}

await app.Services.InitializeDatabaseAsync();

app.UseExceptionHandler(exceptionHandlerApp =>
    exceptionHandlerApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var statusCode = exception switch
        {
            InvalidOperationException => StatusCodes.Status400BadRequest,
            AssistantUnavailableException => StatusCodes.Status503ServiceUnavailable,
            AssistantProviderException => StatusCodes.Status502BadGateway,
            ForbiddenAccessException => StatusCodes.Status403Forbidden,
            UnauthorizedAccessException => StatusCodes.Status401Unauthorized,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            DbUpdateConcurrencyException => StatusCodes.Status409Conflict,
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } => StatusCodes.Status409Conflict,
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } } => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status500InternalServerError
        };
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = statusCode,
            Title = "Request failed",
            Detail = exception is DbUpdateException
                ? "Nao foi possivel persistir os dados solicitados."
                : exception?.Message
        });
    }));

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<HealthManager.Api.ClinicAccessMiddleware>();
if (subscriptionFeatures)
    app.UseMiddleware<SubscriptionAccessMiddleware>();
app.UseRateLimiter();
app.MapControllers();
app.MapHub<PaymentHub>("/hubs/payments");
app.MapHealthChecks("/health");

app.Run();

public partial class Program;
